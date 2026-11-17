// Disk Usage — показує, що займає місце на дисках Windows.
// Збірка: build.cmd (потрібен лише .NET Framework 4.x, який є в кожній Windows 10/11).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualBasic.FileIO;

[assembly: System.Reflection.AssemblyTitle("Disk Usage")]
[assembly: System.Reflection.AssemblyProduct("Disk Usage")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace DiskUsage
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ReportError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportError(e.ExceptionObject as Exception);
            Application.Run(new MainForm(args.Length > 0 ? args[0] : null));
        }

        static void ReportError(Exception ex)
        {
            string log = Path.Combine(Path.GetTempPath(), "DiskUsage-error.log");
            try { File.AppendAllText(log, DateTime.Now + "\r\n" + ex + "\r\n\r\n"); } catch { }
            MessageBox.Show("Неочікувана помилка:\n" + (ex != null ? ex.Message : "?") + "\n\nДеталі: " + log,
                            "Disk Usage", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ───────────────────────────── Модель ─────────────────────────────

    sealed class Node
    {
        public string Name;
        public Node Parent;
        public bool IsDir;
        public bool IsGroup;      // агреговані дрібні файли
        public bool Denied;       // немає доступу
        public long Size;
        public long Files;
        public long Dirs;
        public DateTime Modified;
        public Node[] Children;   // відсортовані за розміром (спадання)

        public string FullPath
        {
            get
            {
                if (Parent == null) return Name;
                string p = Parent.FullPath;
                if (IsGroup) return p;
                return p.EndsWith("\\") ? p + Name : p + "\\" + Name;
            }
        }

        public bool IsUnder(Node ancestor)
        {
            for (Node a = this; a != null; a = a.Parent) if (a == ancestor) return true;
            return false;
        }

        public static int BySizeDesc(Node a, Node b) { return b.Size.CompareTo(a.Size); }
    }

    sealed class ExtStat { public long Size; public long Count; }

    sealed class ExtRow { public string Ext; public long Size; public long Count; public double Frac; }

    // ───────────────────────────── WinAPI ─────────────────────────────

    static class Native
    {
        public const int FindExInfoBasic = 1;
        public const int FIND_FIRST_EX_LARGE_FETCH = 2;
        public static readonly IntPtr INVALID = new IntPtr(-1);

        public const uint ATTR_DIRECTORY = 0x10;
        public const uint ATTR_REPARSE = 0x400;
        public const uint ATTR_OFFLINE = 0x1000;
        public const uint ATTR_RECALL_ON_OPEN = 0x40000;
        public const uint ATTR_RECALL_ON_DATA_ACCESS = 0x400000;
        public const uint TAG_MOUNT_POINT = 0xA0000003;
        public const uint TAG_SYMLINK = 0xA000000C;

        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME { public uint Low; public uint High; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATA lpFindFileData,
                                                     int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATA lpFindFileData);

        [DllImport("kernel32.dll")]
        public static extern bool FindClose(IntPtr hFindFile);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        public const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon GetIcon(string path, uint attr, uint flags)
        {
            var sfi = new SHFILEINFO();
            SHGetFileInfo(path, attr, ref sfi, (uint)Marshal.SizeOf(sfi), SHGFI_ICON | flags);
            if (sfi.hIcon == IntPtr.Zero) return null;
            var ico = (Icon)Icon.FromHandle(sfi.hIcon).Clone();
            DestroyIcon(sfi.hIcon);
            return ico;
        }

        public static string LongPath(string p)
        {
            if (p.StartsWith(@"\\?\")) return p;
            if (p.StartsWith(@"\\")) return @"\\?\UNC\" + p.Substring(2);
            return @"\\?\" + p;
        }
    }

    // ───────────────────────────── Сканер ─────────────────────────────

    sealed class Scanner
    {
        public const long BigThreshold = 1024 * 1024; // файли ≥ 1 МБ зберігаються поштучно

        public volatile bool Cancel;
        public volatile string Current = "";
        public long FileCount, DirCount, Bytes, DeniedCount, CloudCount;
        public readonly ConcurrentDictionary<string, ExtStat> Ext =
            new ConcurrentDictionary<string, ExtStat>(StringComparer.OrdinalIgnoreCase);
        public readonly List<Node> BigFiles = new List<Node>();

        public static string ExtOf(string name)
        {
            int dot = name.LastIndexOf('.');
            if (dot <= 0 || dot == name.Length - 1) return "";
            return name.Substring(dot).ToLowerInvariant();
        }

        public Node Scan(string root)
        {
            var node = new Node { Name = root, IsDir = true };
            string path = root.EndsWith("\\") ? root : root + "\\";
            ScanDir(node, path, 0);
            return node;
        }

        void ScanDir(Node dir, string path, int depth)
        {
            Interlocked.Increment(ref DirCount);
            Current = path;

            var subdirs = new List<Node>();
            var kids = new List<Node>();
            long filesSize = 0, fileCount = 0, smallSize = 0, smallCount = 0;

            Native.WIN32_FIND_DATA fd;
            IntPtr h = Native.FindFirstFileExW(Native.LongPath(path) + "*", Native.FindExInfoBasic, out fd, 0,
                                               IntPtr.Zero, Native.FIND_FIRST_EX_LARGE_FETCH);
            if (h == Native.INVALID)
            {
                dir.Denied = true;
                Interlocked.Increment(ref DeniedCount);
                dir.Children = new Node[0];
                return;
            }
            try
            {
                do
                {
                    if (Cancel) break;
                    string name = fd.cFileName;
                    if (name == "." || name == "..") continue;
                    uint attr = fd.dwFileAttributes;

                    if ((attr & Native.ATTR_DIRECTORY) != 0)
                    {
                        // Junction / symlink не обходимо, щоб не рахувати двічі і не зациклитися
                        if ((attr & Native.ATTR_REPARSE) != 0 &&
                            (fd.dwReserved0 == Native.TAG_MOUNT_POINT || fd.dwReserved0 == Native.TAG_SYMLINK))
                            continue;
                        subdirs.Add(new Node { Name = name, Parent = dir, IsDir = true });
                        continue;
                    }

                    long size = ((long)fd.nFileSizeHigh << 32) | fd.nFileSizeLow;
                    // Хмарні файли (OneDrive «лише в мережі») фізично місця не займають
                    if ((attr & (Native.ATTR_OFFLINE | Native.ATTR_RECALL_ON_DATA_ACCESS | Native.ATTR_RECALL_ON_OPEN)) != 0)
                    {
                        Interlocked.Increment(ref CloudCount);
                        size = 0;
                    }

                    fileCount++;
                    filesSize += size;
                    Interlocked.Increment(ref FileCount);
                    Interlocked.Add(ref Bytes, size);

                    var st = Ext.GetOrAdd(ExtOf(name), k => new ExtStat());
                    Interlocked.Add(ref st.Size, size);
                    Interlocked.Increment(ref st.Count);

                    if (size >= BigThreshold)
                    {
                        long ft = ((long)fd.ftLastWriteTime.High << 32) | fd.ftLastWriteTime.Low;
                        DateTime mod;
                        try { mod = DateTime.FromFileTime(ft); } catch { mod = DateTime.MinValue; }
                        var f = new Node { Name = name, Parent = dir, Size = size, Files = 1, Modified = mod };
                        kids.Add(f);
                        lock (BigFiles) BigFiles.Add(f);
                    }
                    else
                    {
                        smallSize += size;
                        smallCount++;
                    }
                } while (Native.FindNextFileW(h, out fd));
            }
            finally
            {
                Native.FindClose(h);
            }

            if (!Cancel)
            {
                if (depth < 3 && subdirs.Count > 1)
                {
                    Parallel.ForEach(subdirs, new ParallelOptions { MaxDegreeOfParallelism = 8 },
                                     d => ScanDir(d, path + d.Name + "\\", depth + 1));
                }
                else
                {
                    foreach (var d in subdirs)
                    {
                        if (Cancel) break;
                        ScanDir(d, path + d.Name + "\\", depth + 1);
                    }
                }
            }

            long total = filesSize, files = fileCount, dirs = subdirs.Count;
            foreach (var d in subdirs)
            {
                if (d.Children == null) d.Children = new Node[0]; // не просканована через Cancel
                total += d.Size; files += d.Files; dirs += d.Dirs;
            }
            dir.Size = total; dir.Files = files; dir.Dirs = dirs;

            kids.AddRange(subdirs);
            if (smallCount > 0)
                kids.Add(new Node
                {
                    Name = "[" + smallCount.ToString("#,0") + " дрібних файлів < 1 МБ]",
                    Parent = dir, IsGroup = true, Size = smallSize, Files = smallCount
                });
            kids.Sort(Node.BySizeDesc);
            dir.Children = kids.ToArray();
        }
    }

    // ───────────────────────────── Форматування ─────────────────────────────

    static class Fmt
    {
        static readonly string[] Units = { "Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ" };

        public static string Size(long b)
        {
            if (b < 1024) return b + " Б";
            double v = b; int i = 0;
            while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
            return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00") + " " + Units[i];
        }

        public static string Num(long n) { return n.ToString("#,0"); }

        public static string Pct(double f)
        {
            if (double.IsNaN(f) || double.IsInfinity(f)) f = 0;
            return (f * 100).ToString("0.0") + "%";
        }
    }

    sealed class BufferedListView : ListView
    {
        public BufferedListView()
        {
            DoubleBuffered = true;
            View = View.Details;
            FullRowSelect = true;
            HideSelection = false;
            Dock = DockStyle.Fill;
            BorderStyle = BorderStyle.None;
        }
    }

    // ───────────────────────────── Treemap ─────────────────────────────

    sealed class Treemap : Control
    {
        struct Cell { public RectangleF R; public Node N; }

        static readonly Color[] Pal =
        {
            Color.FromArgb(66, 133, 244), Color.FromArgb(219, 68, 55), Color.FromArgb(244, 180, 0),
            Color.FromArgb(15, 157, 88), Color.FromArgb(171, 71, 188), Color.FromArgb(0, 172, 193),
            Color.FromArgb(255, 112, 67), Color.FromArgb(158, 157, 36), Color.FromArgb(92, 107, 192),
            Color.FromArgb(240, 98, 146), Color.FromArgb(0, 137, 123), Color.FromArgb(141, 110, 99)
        };

        readonly List<Cell> cells = new List<Cell>();
        Bitmap cache;
        Node root, selected, hot;

        public event Action<Node> NodeClicked, NodeDoubleClicked, NodeHover;

        public Treemap()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(36, 36, 40);
        }

        public Node Root { get { return root; } set { root = value; selected = null; hot = null; Rebuild(); } }
        public Node Selected { get { return selected; } set { selected = value; Invalidate(); } }

        public void Rebuild()
        {
            if (cache != null) { cache.Dispose(); cache = null; }
            Invalidate();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Rebuild(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing && cache != null) cache.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            if (cache == null) Build();
            e.Graphics.DrawImageUnscaled(cache, 0, 0);
            if (selected != null)
            {
                foreach (var c in cells)
                {
                    if (c.N != selected) continue;
                    var r = Rectangle.Round(c.R);
                    r.Width = Math.Max(1, r.Width - 1); r.Height = Math.Max(1, r.Height - 1);
                    using (var p = new Pen(Color.White, 3)) e.Graphics.DrawRectangle(p, r);
                    e.Graphics.DrawRectangle(Pens.Black, r);
                    break;
                }
            }
        }

        void Build()
        {
            cells.Clear();
            cache = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
            using (var g = Graphics.FromImage(cache))
            {
                g.Clear(BackColor);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                if (root == null || root.Size <= 0 || root.Children == null || root.Children.Length == 0)
                {
                    TextRenderer.DrawText(g, root == null ? "Оберіть диск або папку для сканування" : "Тут порожньо",
                        Font, new Rectangle(0, 0, Width, Height), Color.Silver,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                    return;
                }
                DrawLevel(g, root, new RectangleF(0, 0, Width, Height), 0, Color.Empty);
            }
        }

        void DrawLevel(Graphics g, Node parent, RectangleF area, int level, Color inherited)
        {
            var items = new List<Node>();
            foreach (var c in parent.Children) if (c.Size > 0) items.Add(c);
            if (items.Count == 0) return;
            items.Sort(Node.BySizeDesc);
            var placed = Squarify(items, area);
            int fh = Font.Height;

            for (int i = 0; i < placed.Count; i++)
            {
                Node n = placed[i].Key;
                RectangleF r = placed[i].Value;
                if (r.Width < 1f || r.Height < 1f) continue;
                Color baseC = level == 0 ? Pal[i % Pal.Length] : inherited;
                cells.Add(new Cell { R = r, N = n });

                bool nest = n.IsDir && n.Children != null && n.Children.Length > 0 && level < 3 &&
                            r.Width > 24 && r.Height > fh + 16;
                if (nest)
                {
                    using (var b = new SolidBrush(Shade(baseC, -0.45 + level * 0.08))) g.FillRectangle(b, r);
                    float hh = (r.Height > fh * 3 && r.Width > 40) ? fh + 1 : 2;
                    if (hh > 2)
                        DrawLabel(g, n.Name + "   " + Fmt.Size(n.Size), new RectangleF(r.X + 3, r.Y + 1, r.Width - 6, hh), Color.White);
                    var inner = new RectangleF(r.X + 2, r.Y + hh, r.Width - 4, r.Height - hh - 2);
                    if (inner.Width >= 2 && inner.Height >= 2) DrawLevel(g, n, inner, level + 1, baseC);
                }
                else
                {
                    Color c = n.IsGroup ? Blend(baseC, Color.Gray, 0.65) : n.IsDir ? baseC : Shade(baseC, 0.18);
                    FillCushion(g, r, c);
                    if (r.Width > 46 && r.Height > fh * 2 + 2)
                        DrawLabel(g, n.Name + "\n" + Fmt.Size(n.Size), RectangleF.Inflate(r, -3, -2),
                                  Luma(c) > 150 ? Color.Black : Color.White);
                }
            }
        }

        static List<KeyValuePair<Node, RectangleF>> Squarify(List<Node> items, RectangleF rect)
        {
            var res = new List<KeyValuePair<Node, RectangleF>>();
            double total = 0;
            foreach (var n in items) total += n.Size;
            if (total <= 0) return res;
            double scale = (double)rect.Width * rect.Height / total;
            int i = 0, cnt = items.Count;
            RectangleF r = rect;

            while (i < cnt)
            {
                if (r.Width < 0.5f || r.Height < 0.5f) break;
                double side = Math.Min(r.Width, r.Height);
                int j = i;
                double sum = 0, worst = double.MaxValue;
                double maxA = items[i].Size * scale;
                while (j < cnt)
                {
                    double s2 = sum + items[j].Size * scale;
                    double minA = items[j].Size * scale;
                    double w = Math.Max(side * side * maxA / (s2 * s2), (s2 * s2) / (side * side * minA));
                    if (j > i && w > worst) break;
                    worst = w; sum = s2; j++;
                }
                double thick = sum / side;
                if (r.Width >= r.Height)
                {
                    double y = r.Y;
                    for (int k = i; k < j; k++)
                    {
                        double hh = items[k].Size * scale / thick;
                        res.Add(new KeyValuePair<Node, RectangleF>(items[k], new RectangleF(r.X, (float)y, (float)thick, (float)hh)));
                        y += hh;
                    }
                    r = new RectangleF(r.X + (float)thick, r.Y, r.Width - (float)thick, r.Height);
                }
                else
                {
                    double x = r.X;
                    for (int k = i; k < j; k++)
                    {
                        double ww = items[k].Size * scale / thick;
                        res.Add(new KeyValuePair<Node, RectangleF>(items[k], new RectangleF((float)x, r.Y, (float)ww, (float)thick)));
                        x += ww;
                    }
                    r = new RectangleF(r.X, r.Y + (float)thick, r.Width, r.Height - (float)thick);
                }
                i = j;
            }
            return res;
        }

        static void FillCushion(Graphics g, RectangleF r, Color c)
        {
            if (r.Width < 2 || r.Height < 2)
            {
                using (var b = new SolidBrush(c)) g.FillRectangle(b, r);
                return;
            }
            using (var br = new LinearGradientBrush(r, Shade(c, 0.35), Shade(c, -0.25), LinearGradientMode.ForwardDiagonal))
                g.FillRectangle(br, r);
            using (var p = new Pen(Shade(c, -0.55))) g.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
        }

        void DrawLabel(Graphics g, string text, RectangleF r, Color color)
        {
            using (var sf = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.LineLimit))
            using (var b = new SolidBrush(color))
            {
                sf.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(text, Font, b, r, sf);
            }
        }

        static Color Shade(Color c, double amt)
        {
            if (amt >= 0) return Blend(c, Color.White, amt);
            return Blend(c, Color.Black, -amt);
        }

        static Color Blend(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        static double Luma(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; }

        Node HitTest(Point p)
        {
            for (int i = cells.Count - 1; i >= 0; i--)
                if (cells[i].R.Contains(p.X, p.Y)) return cells[i].N;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var n = HitTest(e.Location);
            if (n != hot) { hot = n; if (NodeHover != null) NodeHover(n); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hot = null;
            if (NodeHover != null) NodeHover(null);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            var n = HitTest(e.Location);
            if (n != null && NodeClicked != null) NodeClicked(n);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            var n = HitTest(e.Location);
            if (n != null && e.Button == MouseButtons.Left && NodeDoubleClicked != null) NodeDoubleClicked(n);
        }
    }

    // ───────────────────────────── Головне вікно ─────────────────────────────

    sealed class MainForm : Form
    {
        readonly string startPath;
        readonly float scale;

        ToolStripDropDownButton btnDrive;
        ToolStripButton btnFolder, btnStop, btnRescan, btnUp, btnAdmin;
        Label pathLabel;
        TabControl tabs;
        TabPage tabDrives, tabFolders, tabFiles, tabExt;
        BufferedListView drivesList, folderList, filesList, extList;
        SplitContainer split;
        Treemap treemap;
        ToolStripStatusLabel statusLabel;
        ToolStripProgressBar progress;
        ContextMenuStrip ctx;
        ToolStripMenuItem miOpen, miExplorer, miCopy, miDelete, miGo;
        ImageList icons;
        readonly Dictionary<string, int> iconIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        System.Windows.Forms.Timer timer;
        Stopwatch stopwatch;

        Scanner scanner;
        bool scanning;
        Node rootNode, current, ctxNode;
        Node[] curItems = new Node[0];
        Node[] topFiles = new Node[0];
        int folderSortCol = 1; bool folderSortAsc;
        int filesSortCol = 1; bool filesSortAsc;
        long driveUsed = -1;
        bool suppressSelect;

        public MainForm(string startPath)
        {
            this.startPath = startPath;
            Text = "Disk Usage — що займає місце на дисках";
            Font = new Font("Segoe UI", 9f);
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            Size = new Size(S(1280), S(800));
            MinimumSize = new Size(S(700), S(450));
            StartPosition = FormStartPosition.CenterScreen;

            try { Icon = Native.GetIcon(Path.GetPathRoot(Environment.SystemDirectory), 0, Native.SHGFI_LARGEICON); } catch { }

            BuildIcons();
            BuildUi();
            LoadDrives();

            timer = new System.Windows.Forms.Timer { Interval = 250 };
            timer.Tick += (s, e) => UpdateProgress();

            Load += (s, e) => { split.SplitterDistance = (int)(split.Width * 0.46); };
            Shown += (s, e) => { if (!string.IsNullOrEmpty(this.startPath)) StartScan(this.startPath); };
            FormClosing += (s, e) => { if (scanner != null) scanner.Cancel = true; };
        }

        int S(int px) { return (int)Math.Round(px * scale); }

        // ─── UI ───

        void BuildIcons()
        {
            icons = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(S(16), S(16)) };
            AddIcon("<dir>", Native.GetIcon("folder", Native.ATTR_DIRECTORY, Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES));
            AddIcon("<file>", Native.GetIcon("file", 0x80, Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES));
        }

        int AddIcon(string key, Icon ico)
        {
            if (ico == null) return iconIndex.ContainsKey("<file>") ? iconIndex["<file>"] : -1;
            // ImageList звертається до джерела ліниво, тому додаємо незалежну копію-bitmap
            icons.Images.Add(key, ico.ToBitmap());
            int idx = icons.Images.Count - 1;
            iconIndex[key] = idx;
            ico.Dispose();
            return idx;
        }

        int IconFor(Node n)
        {
            if (n.IsDir) return iconIndex["<dir>"];
            if (n.IsGroup) return iconIndex["<file>"];
            return IconForExt(Scanner.ExtOf(n.Name));
        }

        int IconForExt(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return iconIndex["<file>"];
            int idx;
            if (iconIndex.TryGetValue(ext, out idx)) return idx;
            Icon ico = null;
            try { ico = Native.GetIcon("x" + ext, 0x80, Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES); } catch { }
            idx = AddIcon(ext, ico);
            iconIndex[ext] = idx;
            return idx;
        }

        void BuildUi()
        {
            // Панель інструментів
            var ts = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(S(6), S(3), S(6), S(3)) };
            btnDrive = new ToolStripDropDownButton("💽 Сканувати диск");
            btnDrive.DropDownOpening += (s, e) => FillDriveMenu();
            btnFolder = new ToolStripButton("📁 Сканувати папку…");
            btnFolder.Click += (s, e) => ChooseFolder();
            btnRescan = new ToolStripButton("⟳ Пересканувати") { Enabled = false };
            btnRescan.Click += (s, e) => { if (rootNode != null) StartScan(rootNode.Name); };
            btnStop = new ToolStripButton("■ Стоп") { Enabled = false };
            btnStop.Click += (s, e) => { if (scanner != null) scanner.Cancel = true; };
            btnUp = new ToolStripButton("▲ Вгору") { Enabled = false };
            btnUp.Click += (s, e) => GoUp();
            btnAdmin = new ToolStripButton("🛡 Перезапустити як адміністратор") { Alignment = ToolStripItemAlignment.Right };
            btnAdmin.ToolTipText = "Без прав адміністратора частина системних папок недоступна і не буде врахована";
            btnAdmin.Click += (s, e) => RestartAsAdmin();
            btnAdmin.Visible = !IsAdmin();
            ts.Items.AddRange(new ToolStripItem[]
            {
                btnDrive, btnFolder, btnRescan, btnStop, new ToolStripSeparator(), btnUp, btnAdmin
            });

            pathLabel = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = S(28), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(S(8), 0, S(8), 0), BackColor = Color.FromArgb(240, 243, 248),
                Font = new Font("Segoe UI Semibold", 9.5f), AutoEllipsis = true,
                Text = "Оберіть диск (вкладка «Диски» — подвійний клік) або папку для аналізу"
            };

            // Статус
            var ss = new StatusStrip();
            statusLabel = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft, Text = "Готово" };
            progress = new ToolStripProgressBar { Style = ProgressBarStyle.Marquee, Visible = false, Size = new Size(S(150), S(16)) };
            ss.Items.Add(statusLabel);
            ss.Items.Add(progress);

            // Контекстне меню
            ctx = new ContextMenuStrip();
            miGo = new ToolStripMenuItem("Перейти до папки", null, (s, e) => GoToNode(ctxNode));
            miOpen = new ToolStripMenuItem("Відкрити", null, (s, e) => OpenNode(ctxNode));
            miExplorer = new ToolStripMenuItem("Показати в Провіднику", null, (s, e) => ShowInExplorer(ctxNode));
            miCopy = new ToolStripMenuItem("Копіювати шлях", null, (s, e) => { if (ctxNode != null) Clipboard.SetText(ctxNode.FullPath); });
            miDelete = new ToolStripMenuItem("Видалити в кошик…", null, (s, e) => DeleteNode(ctxNode));
            ctx.Items.AddRange(new ToolStripItem[] { miGo, miOpen, miExplorer, miCopy, new ToolStripSeparator(), miDelete });
            ctx.Opening += OnCtxOpening;

            // Вкладки
            tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(S(12), S(4)) };
            tabDrives = new TabPage("Диски");
            tabFolders = new TabPage("Папки і карта");
            tabFiles = new TabPage("Найбільші файли");
            tabExt = new TabPage("Типи файлів");
            tabs.TabPages.AddRange(new[] { tabDrives, tabFolders, tabFiles, tabExt });

            // Диски
            drivesList = new BufferedListView { SmallImageList = icons };
            drivesList.Columns.Add("Диск", S(110));
            drivesList.Columns.Add("Мітка", S(160));
            drivesList.Columns.Add("Тип / ФС", S(130));
            drivesList.Columns.Add("Обсяг", S(90), HorizontalAlignment.Right);
            drivesList.Columns.Add("Зайнято", S(90), HorizontalAlignment.Right);
            drivesList.Columns.Add("Вільно", S(90), HorizontalAlignment.Right);
            drivesList.Columns.Add("Заповнення", S(260));
            SetupBar(drivesList, 6, it =>
            {
                var d = it.Tag as DriveInfo;
                if (d == null) return 0;
                try { return d.TotalSize > 0 ? (double)(d.TotalSize - d.TotalFreeSpace) / d.TotalSize : 0; } catch { return 0; }
            }, f => f >= 0.9 ? Color.FromArgb(218, 59, 1) : f >= 0.75 ? Color.FromArgb(234, 157, 0) : Color.FromArgb(38, 120, 220));
            drivesList.DoubleClick += (s, e) =>
            {
                if (drivesList.SelectedItems.Count == 0) return;
                var d = drivesList.SelectedItems[0].Tag as DriveInfo;
                if (d != null) StartScan(d.RootDirectory.FullName);
            };
            drivesList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && drivesList.SelectedItems.Count > 0)
                {
                    var d = drivesList.SelectedItems[0].Tag as DriveInfo;
                    if (d != null) StartScan(d.RootDirectory.FullName);
                }
                if (e.KeyCode == Keys.F5) LoadDrives();
            };
            var drivesHint = new Label
            {
                Dock = DockStyle.Bottom, Height = S(26), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray,
                Padding = new Padding(S(8), 0, 0, 0),
                Text = "Подвійний клік по диску — почати сканування.  F5 — оновити список."
            };
            tabDrives.Controls.Add(drivesList);
            tabDrives.Controls.Add(drivesHint);

            // Папки + treemap
            folderList = new BufferedListView { VirtualMode = true, SmallImageList = icons, ContextMenuStrip = ctx };
            folderList.Columns.Add("Назва", S(250));
            folderList.Columns.Add("Розмір", S(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Частка", S(150));
            folderList.Columns.Add("Файлів", S(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Папок", S(65), HorizontalAlignment.Right);
            folderList.RetrieveVirtualItem += (s, e) => e.Item = MakeFolderItem(curItems[e.ItemIndex]);
            SetupBar(folderList, 2, it =>
            {
                var n = it.Tag as Node;
                return (n == null || current == null || current.Size <= 0) ? 0 : (double)n.Size / current.Size;
            }, f => Color.FromArgb(38, 120, 220));
            folderList.ColumnClick += (s, e) =>
            {
                if (folderSortCol == e.Column) folderSortAsc = !folderSortAsc;
                else { folderSortCol = e.Column; folderSortAsc = e.Column == 0; }
                if (current != null) ShowNode(current, SelectedFolderNode());
            };
            folderList.SelectedIndexChanged += (s, e) =>
            {
                if (suppressSelect) return;
                var n = SelectedFolderNode();
                treemap.Selected = n;
                if (n != null) ShowNodeStatus(n);
            };
            folderList.DoubleClick += (s, e) => ActivateFolderItem(SelectedFolderNode());
            folderList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) ActivateFolderItem(SelectedFolderNode());
                else if (e.KeyCode == Keys.Back) GoUp();
                else if (e.KeyCode == Keys.Delete) DeleteNode(SelectedFolderNode());
            };

            treemap = new Treemap { Dock = DockStyle.Fill, ContextMenuStrip = ctx };
            treemap.NodeHover += n => { if (n != null) ShowNodeStatus(n); };
            treemap.NodeClicked += OnTreemapClick;
            treemap.NodeDoubleClicked += n => { if (n.IsDir) ShowNode(n); else if (n.Parent != null) ShowNode(n.Parent, n); };

            split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = S(5) };
            split.Panel1.Controls.Add(folderList);
            split.Panel2.Controls.Add(treemap);
            tabFolders.Controls.Add(split);

            // Найбільші файли
            filesList = new BufferedListView { VirtualMode = true, SmallImageList = icons, ContextMenuStrip = ctx };
            filesList.Columns.Add("Файл", S(300));
            filesList.Columns.Add("Розмір", S(90), HorizontalAlignment.Right);
            filesList.Columns.Add("Змінено", S(130));
            filesList.Columns.Add("Розташування", S(600));
            filesList.RetrieveVirtualItem += (s, e) =>
            {
                var n = topFiles[e.ItemIndex];
                var it = new ListViewItem(n.Name, IconFor(n)) { Tag = n };
                it.SubItems.Add(Fmt.Size(n.Size));
                it.SubItems.Add(n.Modified == DateTime.MinValue ? "" : n.Modified.ToString("yyyy-MM-dd HH:mm"));
                it.SubItems.Add(n.Parent != null ? n.Parent.FullPath : "");
                e.Item = it;
            };
            filesList.ColumnClick += (s, e) =>
            {
                if (filesSortCol == e.Column) filesSortAsc = !filesSortAsc;
                else { filesSortCol = e.Column; filesSortAsc = e.Column == 0 || e.Column == 3; }
                SortTopFiles();
            };
            filesList.DoubleClick += (s, e) => GoToNode(SelectedFileNode());
            filesList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) GoToNode(SelectedFileNode());
                else if (e.KeyCode == Keys.Delete) DeleteNode(SelectedFileNode());
            };
            tabFiles.Controls.Add(filesList);
            tabFiles.Controls.Add(new Label
            {
                Dock = DockStyle.Bottom, Height = S(26), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray,
                Padding = new Padding(S(8), 0, 0, 0),
                Text = "До 5000 найбільших файлів (≥ 1 МБ). Подвійний клік — перейти до файлу в дереві, Delete — у кошик."
            });

            // Типи файлів
            extList = new BufferedListView { SmallImageList = icons };
            extList.Columns.Add("Розширення", S(180));
            extList.Columns.Add("Розмір", S(90), HorizontalAlignment.Right);
            extList.Columns.Add("Частка", S(200));
            extList.Columns.Add("Файлів", S(100), HorizontalAlignment.Right);
            extList.Columns.Add("Середній розмір", S(110), HorizontalAlignment.Right);
            SetupBar(extList, 2, it => { var r = it.Tag as ExtRow; return r == null ? 0 : r.Frac; },
                     f => Color.FromArgb(15, 157, 88));
            tabExt.Controls.Add(extList);

            Controls.Add(tabs);
            Controls.Add(pathLabel);
            Controls.Add(ts);
            Controls.Add(ss);
        }

        void SetupBar(BufferedListView lv, int barCol, Func<ListViewItem, double> frac, Func<double, Color> color)
        {
            lv.OwnerDraw = true;
            lv.DrawColumnHeader += (s, e) => { e.DrawDefault = true; };
            lv.DrawItem += (s, e) => { };
            lv.DrawSubItem += (s, e) =>
            {
                if (e.ColumnIndex != barCol) { e.DrawDefault = true; return; }
                double f = frac(e.Item);
                bool sel = e.Item.Selected;
                var b = e.Bounds;
                using (var bg = new SolidBrush(sel ? SystemColors.Highlight : SystemColors.Window)) e.Graphics.FillRectangle(bg, b);
                int tw = S(48);
                var track = new Rectangle(b.X + S(4), b.Y + S(4), Math.Max(0, b.Width - tw - S(8)), Math.Max(2, b.Height - S(8)));
                if (track.Width > 4)
                {
                    using (var tb = new SolidBrush(Color.FromArgb(232, 234, 238))) e.Graphics.FillRectangle(tb, track);
                    int fw = (int)Math.Round(track.Width * Math.Max(0, Math.Min(1, f)));
                    if (fw > 0) using (var fb = new SolidBrush(color(f))) e.Graphics.FillRectangle(fb, track.X, track.Y, fw, track.Height);
                }
                var tr = new Rectangle(b.Right - tw - S(4), b.Y, tw, b.Height);
                TextRenderer.DrawText(e.Graphics, Fmt.Pct(f), lv.Font, tr, sel ? SystemColors.HighlightText : SystemColors.WindowText,
                                      TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
        }

        ListViewItem MakeFolderItem(Node n)
        {
            var it = new ListViewItem(n.Name, IconFor(n)) { Tag = n };
            if (n.Denied) it.ForeColor = Color.Firebrick;
            else if (n.IsGroup) it.ForeColor = Color.DimGray;
            it.SubItems.Add(Fmt.Size(n.Size));
            it.SubItems.Add("");
            it.SubItems.Add(n.IsDir || n.IsGroup ? Fmt.Num(n.Files) : "");
            it.SubItems.Add(n.IsDir ? Fmt.Num(n.Dirs) : "");
            if (n.Denied) it.ToolTipText = "Немає доступу";
            return it;
        }

        // ─── Диски ───

        void LoadDrives()
        {
            drivesList.BeginUpdate();
            drivesList.Items.Clear();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string root = d.RootDirectory.FullName;
                    int ic = iconIndex.ContainsKey(root) ? iconIndex[root]
                           : AddIcon(root, Native.GetIcon(root, 0, Native.SHGFI_SMALLICON));
                    var it = new ListViewItem(root, ic) { Tag = d };
                    it.SubItems.Add(d.VolumeLabel);
                    it.SubItems.Add(DriveTypeName(d.DriveType) + " / " + d.DriveFormat);
                    it.SubItems.Add(Fmt.Size(d.TotalSize));
                    it.SubItems.Add(Fmt.Size(d.TotalSize - d.TotalFreeSpace));
                    it.SubItems.Add(Fmt.Size(d.TotalFreeSpace));
                    it.SubItems.Add("");
                    drivesList.Items.Add(it);
                }
                catch { }
            }
            drivesList.EndUpdate();
            FillDriveMenu();
        }

        void FillDriveMenu()
        {
            btnDrive.DropDownItems.Clear();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string root = d.RootDirectory.FullName;
                    string text = root + "  " + (string.IsNullOrEmpty(d.VolumeLabel) ? "" : d.VolumeLabel + "  ") +
                                  "— вільно " + Fmt.Size(d.TotalFreeSpace) + " з " + Fmt.Size(d.TotalSize);
                    var mi = new ToolStripMenuItem(text);
                    mi.Click += (s, e) => StartScan(root);
                    btnDrive.DropDownItems.Add(mi);
                }
                catch { }
            }
            if (btnDrive.DropDownItems.Count == 0) btnDrive.DropDownItems.Add(new ToolStripMenuItem("(дисків не знайдено)") { Enabled = false });
        }

        static string DriveTypeName(DriveType t)
        {
            switch (t)
            {
                case DriveType.Fixed: return "Локальний";
                case DriveType.Removable: return "Знімний";
                case DriveType.Network: return "Мережевий";
                case DriveType.CDRom: return "CD/DVD";
                case DriveType.Ram: return "RAM";
                default: return t.ToString();
            }
        }

        void ChooseFolder()
        {
            using (var dlg = new FolderBrowserDialog { Description = "Оберіть папку для аналізу", ShowNewFolderButton = false })
            {
                if (current != null) dlg.SelectedPath = current.FullPath;
                if (dlg.ShowDialog(this) == DialogResult.OK) StartScan(dlg.SelectedPath);
            }
        }

        // ─── Сканування ───

        void StartScan(string path)
        {
            if (scanning) return;
            try { path = Path.GetFullPath(path); } catch { }
            if (path.Length > 3 && path.EndsWith("\\")) path = path.TrimEnd('\\');
            if (!Directory.Exists(path))
            {
                MessageBox.Show(this, "Папку не знайдено:\n" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            scanning = true;
            scanner = new Scanner();
            var sc = scanner;
            SetScanningUi(true);
            pathLabel.Text = "Сканування: " + path;
            stopwatch = Stopwatch.StartNew();
            timer.Start();

            var t = new Thread(() =>
            {
                Node root = null; Exception err = null;
                try { root = sc.Scan(path); } catch (Exception ex) { err = ex; }
                try { BeginInvoke((MethodInvoker)delegate { ScanDone(sc, root, err); }); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void SetScanningUi(bool on)
        {
            btnDrive.Enabled = btnFolder.Enabled = !on;
            btnRescan.Enabled = !on && rootNode != null;
            btnStop.Enabled = on;
            progress.Visible = on;
        }

        void UpdateProgress()
        {
            var sc = scanner;
            if (sc == null) return;
            string cur = sc.Current ?? "";
            if (cur.Length > 90) cur = "…" + cur.Substring(cur.Length - 89);
            statusLabel.Text = string.Format("Сканування… {0:0}с   файлів: {1}   папок: {2}   обсяг: {3}   {4}",
                stopwatch.Elapsed.TotalSeconds, Fmt.Num(Interlocked.Read(ref sc.FileCount)),
                Fmt.Num(Interlocked.Read(ref sc.DirCount)), Fmt.Size(Interlocked.Read(ref sc.Bytes)), cur);
        }

        void ScanDone(Scanner sc, Node root, Exception err)
        {
            timer.Stop();
            scanning = false;
            if (err != null || root == null)
            {
                SetScanningUi(false);
                MessageBox.Show(this, "Помилка сканування:\n" + (err != null ? err.Message : "невідома"), Text,
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                statusLabel.Text = "Помилка";
                return;
            }

            rootNode = root;
            SetScanningUi(false);

            // Для кореня диска рахуємо, скільки зайнятого місця не вдалося побачити
            driveUsed = -1;
            try
            {
                if (root.Name.Length <= 3)
                {
                    var d = new DriveInfo(root.Name);
                    driveUsed = d.TotalSize - d.TotalFreeSpace;
                }
            }
            catch { }

            List<Node> big;
            lock (sc.BigFiles) big = new List<Node>(sc.BigFiles);
            big.Sort(Node.BySizeDesc);
            if (big.Count > 5000) big.RemoveRange(5000, big.Count - 5000);
            topFiles = big.ToArray();
            filesSortCol = 1; filesSortAsc = false;
            filesList.SelectedIndices.Clear();
            filesList.VirtualListSize = topFiles.Length;
            filesList.Invalidate();

            FillExtList(sc);
            folderSortCol = 1; folderSortAsc = false;
            tabs.SelectedTab = tabFolders;
            ShowNode(root);

            string s = string.Format("{0}: {1} у {2} файлах, {3} папках за {4:0.0} с",
                sc.Cancel ? "Перервано (частковий результат)" : "Готово",
                Fmt.Size(root.Size), Fmt.Num(root.Files), Fmt.Num(root.Dirs), stopwatch.Elapsed.TotalSeconds);
            if (sc.DeniedCount > 0) s += "   •   без доступу: " + Fmt.Num(sc.DeniedCount) + " папок";
            if (sc.CloudCount > 0) s += "   •   хмарних файлів (не займають місця): " + Fmt.Num(sc.CloudCount);
            statusLabel.Text = s;
            LoadDrives();
        }

        void FillExtList(Scanner sc)
        {
            var rows = sc.Ext.Select(kv => new ExtRow { Ext = kv.Key, Size = kv.Value.Size, Count = kv.Value.Count }).ToList();
            long total = rows.Sum(r => r.Size);
            foreach (var r in rows) r.Frac = total > 0 ? (double)r.Size / total : 0;
            rows.Sort((a, b) => b.Size.CompareTo(a.Size));
            extList.BeginUpdate();
            extList.Items.Clear();
            foreach (var r in rows.Take(1000))
            {
                var it = new ListViewItem(r.Ext == "" ? "(без розширення)" : r.Ext, IconForExt(r.Ext)) { Tag = r };
                it.SubItems.Add(Fmt.Size(r.Size));
                it.SubItems.Add("");
                it.SubItems.Add(Fmt.Num(r.Count));
                it.SubItems.Add(r.Count > 0 ? Fmt.Size(r.Size / r.Count) : "");
                extList.Items.Add(it);
            }
            extList.EndUpdate();
        }

        // ─── Навігація ───

        void ShowNode(Node n, Node select = null)
        {
            if (n == null) return;
            current = n;
            var items = (n.Children ?? new Node[0]).ToArray();
            Comparison<Node> cmp;
            switch (folderSortCol)
            {
                case 0: cmp = (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); break;
                case 3: cmp = (a, b) => a.Files.CompareTo(b.Files); break;
                case 4: cmp = (a, b) => a.Dirs.CompareTo(b.Dirs); break;
                default: cmp = (a, b) => a.Size.CompareTo(b.Size); break;
            }
            bool asc = folderSortAsc;
            Array.Sort(items, (a, b) => asc ? cmp(a, b) : cmp(b, a));
            curItems = items;

            suppressSelect = true;
            folderList.SelectedIndices.Clear();
            folderList.VirtualListSize = curItems.Length;
            folderList.Invalidate();
            suppressSelect = false;

            treemap.Root = n;
            if (select != null)
            {
                int idx = Array.IndexOf(curItems, select);
                if (idx >= 0)
                {
                    folderList.SelectedIndices.Add(idx);
                    folderList.EnsureVisible(idx);
                    folderList.FocusedItem = folderList.Items[idx];
                }
            }
            else if (curItems.Length > 0)
            {
                folderList.EnsureVisible(0);
            }
            btnUp.Enabled = n.Parent != null;
            UpdatePathLabel();
        }

        void UpdatePathLabel()
        {
            if (current == null) return;
            string t = current.FullPath + "     " + Fmt.Size(current.Size) +
                       "   •   файлів: " + Fmt.Num(current.Files) + "   •   папок: " + Fmt.Num(current.Dirs);
            if (current == rootNode && driveUsed > 0)
            {
                long hidden = driveUsed - rootNode.Size;
                t += "   •   зайнято на диску: " + Fmt.Size(driveUsed);
                if (hidden > 0) t += " (не видно " + Fmt.Size(hidden) + ": системні/недоступні файли, тіньові копії)";
            }
            pathLabel.Text = t;
        }

        void ShowNodeStatus(Node n)
        {
            if (scanning || n == null) return;
            string pct = current != null && current.Size > 0 ? "  (" + Fmt.Pct((double)n.Size / current.Size) + ")" : "";
            statusLabel.Text = n.FullPath + (n.IsGroup ? "  " + n.Name : "") + "   —   " + Fmt.Size(n.Size) + pct +
                               (n.IsDir ? "   •   файлів: " + Fmt.Num(n.Files) : "") + (n.Denied ? "   •   НЕМАЄ ДОСТУПУ" : "");
        }

        void GoUp()
        {
            if (current != null && current.Parent != null) ShowNode(current.Parent, current);
        }

        void ActivateFolderItem(Node n)
        {
            if (n == null) return;
            if (n.IsDir) ShowNode(n);
            else if (!n.IsGroup) ShowInExplorer(n);
        }

        void GoToNode(Node n)
        {
            if (n == null) return;
            tabs.SelectedTab = tabFolders;
            if (n.IsDir || n.Parent == null) ShowNode(n);
            else ShowNode(n.Parent, n);
        }

        void OnTreemapClick(Node n)
        {
            Node c = n;
            while (c != null && c.Parent != current) c = c.Parent;
            suppressSelect = true;
            folderList.SelectedIndices.Clear();
            if (c != null)
            {
                int idx = Array.IndexOf(curItems, c);
                if (idx >= 0) { folderList.SelectedIndices.Add(idx); folderList.EnsureVisible(idx); }
            }
            suppressSelect = false;
            treemap.Selected = n;
            ShowNodeStatus(n);
        }

        Node SelectedFolderNode()
        {
            if (folderList.SelectedIndices.Count == 0) return null;
            int i = folderList.SelectedIndices[0];
            return i < curItems.Length ? curItems[i] : null;
        }

        Node SelectedFileNode()
        {
            if (filesList.SelectedIndices.Count == 0) return null;
            int i = filesList.SelectedIndices[0];
            return i < topFiles.Length ? topFiles[i] : null;
        }

        void SortTopFiles()
        {
            Comparison<Node> cmp;
            switch (filesSortCol)
            {
                case 0: cmp = (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); break;
                case 2: cmp = (a, b) => a.Modified.CompareTo(b.Modified); break;
                case 3: cmp = (a, b) => string.Compare(a.Parent.FullPath, b.Parent.FullPath, StringComparison.CurrentCultureIgnoreCase); break;
                default: cmp = (a, b) => a.Size.CompareTo(b.Size); break;
            }
            bool asc = filesSortAsc;
            Array.Sort(topFiles, (a, b) => asc ? cmp(a, b) : cmp(b, a));
            filesList.SelectedIndices.Clear();
            filesList.Invalidate();
        }

        // ─── Дії ───

        void OnCtxOpening(object sender, CancelEventArgs e)
        {
            var src = ctx.SourceControl;
            ctxNode = src == folderList ? SelectedFolderNode()
                    : src == filesList ? SelectedFileNode()
                    : src == treemap ? treemap.Selected : null;
            if (ctxNode == null) { e.Cancel = true; return; }
            bool real = !ctxNode.IsGroup;
            miGo.Visible = src != folderList;
            miGo.Text = ctxNode.IsDir ? "Перейти в цю папку" : "Перейти до файлу в дереві";
            miOpen.Enabled = real;
            miExplorer.Enabled = true;
            miDelete.Enabled = real && ctxNode.Parent != null && !scanning;
        }

        void OpenNode(Node n)
        {
            if (n == null) return;
            if (n.IsDir && ReferenceEquals(ctx.SourceControl, treemap)) { ShowNode(n); return; }
            try { Process.Start(new ProcessStartInfo(n.IsGroup ? n.Parent.FullPath : n.FullPath) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void ShowInExplorer(Node n)
        {
            if (n == null) return;
            try
            {
                if (n.IsGroup) Process.Start("explorer.exe", "\"" + n.Parent.FullPath + "\"");
                else Process.Start("explorer.exe", "/select,\"" + n.FullPath + "\"");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void DeleteNode(Node n)
        {
            if (n == null || n.IsGroup || n.Parent == null || scanning) return;
            string path = n.FullPath;
            var r = MessageBox.Show(this,
                "Перемістити в кошик?\n\n" + path + "\n\nРозмір: " + Fmt.Size(n.Size) +
                (n.IsDir ? "\nФайлів: " + Fmt.Num(n.Files) : ""),
                "Видалення", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;

            try
            {
                if (n.IsDir) FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Не вдалося видалити:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // Оновлюємо дерево без повторного сканування
            Node p = n.Parent;
            p.Children = p.Children.Where(c => c != n).ToArray();
            for (Node a = p; a != null; a = a.Parent)
            {
                a.Size -= n.Size;
                a.Files -= n.Files;
                if (n.IsDir) a.Dirs -= n.Dirs + 1;
                if (a.Children != null) Array.Sort(a.Children, Node.BySizeDesc);
            }
            topFiles = topFiles.Where(f => !f.IsUnder(n)).ToArray();
            filesList.SelectedIndices.Clear();
            filesList.VirtualListSize = topFiles.Length;
            filesList.Invalidate();

            Node show = current != null && current.IsUnder(n) ? p : current;
            ShowNode(show);
            statusLabel.Text = "У кошик: " + path + " (" + Fmt.Size(n.Size) + "). Статистика за типами оновиться після пересканування.";
        }

        static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        void RestartAsAdmin()
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" };
            if (rootNode != null) psi.Arguments = "\"" + rootNode.Name.TrimEnd('\\') + (rootNode.Name.Length <= 3 ? "\\\\" : "") + "\"";
            try
            {
                Process.Start(psi);
                if (scanner != null) scanner.Cancel = true;
                Close();
            }
            catch (Win32Exception) { /* користувач відхилив UAC */ }
        }
    }
}
