// Disk Usage — показує, що займає місце на дисках Windows.
// Збірка: build.cmd (потрібен лише .NET Framework 4.x, який є в кожній Windows 10/11; мова — C# 5).
// Опис можливостей, правил підрахунку й обмежень — у README.md.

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
using Microsoft.Win32.SafeHandles;

[assembly: System.Reflection.AssemblyTitle("Disk Usage")]
[assembly: System.Reflection.AssemblyProduct("Disk Usage")]
[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]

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

    enum NodeKind { File, Dir, SmallFilesGroup }

    sealed class Node
    {
        /// <summary>Не код Win32: папку не читали, бо перевищено MaxDepth.</summary>
        public const int ErrTooDeep = -1;
        public static readonly Node[] None = new Node[0];

        public string Name;
        public Node Parent;
        public NodeKind Kind;
        public int Error;          // код Win32 при читанні папки (0 — гаразд)
        public bool Incomplete;    // скан перервано («Стоп» або надто глибоко) тут або всередині
        public long UnreadDirs;    // скільки папок тут і всередині не вдалося прочитати
        public long Size;          // місце на диску (AllocationSize)
        public long Logical;       // логічний розмір (EndOfFile)
        public long Files;
        public long Dirs;
        public DateTime Modified;
        public Node[] Children;    // відсортовані за Size (спадання)

        public bool IsDir { get { return Kind == NodeKind.Dir; } }
        public bool IsGroup { get { return Kind == NodeKind.SmallFilesGroup; } }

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

        /// <summary>Шлях, з яким працюють дії оболонки: група дрібних файлів — це її папка.</summary>
        public string ShellPath { get { return IsGroup ? Parent.FullPath : FullPath; } }

        /// <summary>Пояснення, чому цифри для вузла можуть бути неповними, або null.</summary>
        public string Problem
        {
            get
            {
                if (Error == Native.ERROR_ACCESS_DENIED) return "немає доступу";
                if (Error == ErrTooDeep) return "надто глибока вкладеність";
                if (Error != 0) return "помилка читання, код " + Error;
                if (Incomplete) return "не доскановано";
                if (UnreadDirs > 0) return "не прочитано папок усередині: " + UnreadDirs.ToString("#,0");
                return null;
            }
        }

        /// <summary>Неповнота виникла в самому вузлі (а не лише десь у вкладених папках).</summary>
        public bool HasOwnProblem { get { return Error != 0 || Incomplete; } }

        public bool IsUnder(Node ancestor)
        {
            for (Node a = this; a != null; a = a.Parent) if (a == ancestor) return true;
            return false;
        }

        /// <summary>Вилучає вузол з дерева і віднімає його розміри від усіх предків.</summary>
        public void Detach()
        {
            Parent.Children = Parent.Children.Where(c => c != this).ToArray();
            for (Node a = Parent; a != null; a = a.Parent)
            {
                a.Size -= Size;
                a.Logical -= Logical;
                a.Files -= Files;
                a.UnreadDirs -= UnreadDirs;
                if (IsDir) a.Dirs -= Dirs + 1;
                Array.Sort(a.Children, BySizeDesc);
            }
        }

        public static int BySizeDesc(Node a, Node b) { return b.Size.CompareTo(a.Size); }

        public static int ByName(Node a, Node b)
        {
            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        }
    }

    sealed class ExtCounter { public long Size; public long Count; }

    sealed class ExtRow { public string Ext; public long Size; public long Count; public double Share; }

    sealed class SortState
    {
        public int Column;
        public bool Ascending;

        readonly int defaultColumn;
        readonly bool defaultAscending;

        public SortState(int column, bool ascending)
        {
            defaultColumn = column; defaultAscending = ascending;
            Reset();
        }

        public void Reset() { Column = defaultColumn; Ascending = defaultAscending; }

        public void Click(int column, bool ascendingByDefault)
        {
            if (column == Column) Ascending = !Ascending;
            else { Column = column; Ascending = ascendingByDefault; }
        }

        public void Apply(Node[] items, Func<int, Comparison<Node>> comparerForColumn)
        {
            var cmp = comparerForColumn(Column);
            bool asc = Ascending;
            Array.Sort(items, (a, b) => asc ? cmp(a, b) : cmp(b, a));
        }
    }

    // ───────────────────────────── WinAPI ─────────────────────────────

    struct DirEntry
    {
        public string Name;
        public uint Attributes;
        public uint ReparseTag;
        public long Logical;
        public long Allocated;
        public long LastWrite;
        public long FileId;
    }

    static class Native
    {
        public const uint ATTR_DIRECTORY = 0x10;
        public const uint ATTR_NORMAL = 0x80;
        public const uint ATTR_REPARSE = 0x400;
        public const uint ATTR_OFFLINE = 0x1000;
        public const uint ATTR_RECALL_ON_OPEN = 0x40000;
        public const uint ATTR_RECALL_ON_DATA_ACCESS = 0x400000;
        public const uint ATTR_CLOUD_ONLY = ATTR_OFFLINE | ATTR_RECALL_ON_OPEN | ATTR_RECALL_ON_DATA_ACCESS;
        public const uint TAG_MOUNT_POINT = 0xA0000003;
        public const uint TAG_SYMLINK = 0xA000000C;

        public const long FILE_INVALID_FILE_ID = -1;
        public const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ACCESS_DENIED = 5, ERROR_NO_MORE_FILES = 18;
        // Коди, якими ФС кажуть «цей клас інформації не підтримую»
        const int ERROR_INVALID_FUNCTION = 1, ERROR_NOT_SUPPORTED = 50, ERROR_INVALID_PARAMETER = 87, ERROR_INVALID_LEVEL = 124;
        static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        // ── Читання папки через GetFileInformationByHandleEx: дає і AllocationSize, і FileId за один прохід ──

        const uint FILE_LIST_DIRECTORY = 0x1, FILE_SHARE_ALL = 0x7, OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        const int FileIdBothDirectoryInfo = 10;
        const int DirBufferSize = 64 * 1024;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
                                                 uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, IntPtr buffer, uint size);

        /// <summary>Читає вміст папки (шлях закінчується на «\»). Повертає 0 або код помилки Win32;
        /// записи, прочитані до помилки, лишаються в списку.</summary>
        public static int ReadDirectory(string dirPath, List<DirEntry> entries)
        {
            using (var h = CreateFileW(LongPath(dirPath), FILE_LIST_DIRECTORY, FILE_SHARE_ALL, IntPtr.Zero,
                                       OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero))
            {
                if (h.IsInvalid) return Marshal.GetLastWin32Error();
                IntPtr buf = Marshal.AllocHGlobal(DirBufferSize);
                try
                {
                    bool first = true;
                    while (true)
                    {
                        if (!GetFileInformationByHandleEx(h, FileIdBothDirectoryInfo, buf, DirBufferSize))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == ERROR_NO_MORE_FILES) return 0;
                            // Файлова система не підтримує цей клас — читаємо по-старому
                            if (first && (err == ERROR_INVALID_FUNCTION || err == ERROR_NOT_SUPPORTED ||
                                          err == ERROR_INVALID_PARAMETER || err == ERROR_INVALID_LEVEL)) return ReadDirectoryLegacy(dirPath, entries);
                            return err;
                        }
                        first = false;
                        ParseIdBothDirInfo(buf, entries);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }

        // Розмітка FILE_ID_BOTH_DIR_INFO (x86/x64 однакова)
        static void ParseIdBothDirInfo(IntPtr buf, List<DirEntry> entries)
        {
            int offset = 0;
            while (true)
            {
                IntPtr p = buf + offset;
                int next = Marshal.ReadInt32(p, 0);
                int nameBytes = Marshal.ReadInt32(p, 60);
                string name = Marshal.PtrToStringUni(p + 104, nameBytes / 2);
                if (name != "." && name != "..")
                {
                    entries.Add(new DirEntry
                    {
                        Name = name,
                        LastWrite = Marshal.ReadInt64(p, 24),
                        Logical = Marshal.ReadInt64(p, 40),
                        Allocated = Marshal.ReadInt64(p, 48),
                        Attributes = (uint)Marshal.ReadInt32(p, 56),
                        ReparseTag = (uint)Marshal.ReadInt32(p, 64), // EaSize = тег для reparse point
                        FileId = Marshal.ReadInt64(p, 96)
                    });
                }
                if (next == 0) return;
                offset += next;
            }
        }

        // ── Запасний шлях: FindFirstFileEx (без AllocationSize і FileId) ──

        [StructLayout(LayoutKind.Sequential)]
        struct FILETIME { public uint Low; public uint High; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATA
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

        const int FindExInfoBasic = 1, FIND_FIRST_EX_LARGE_FETCH = 2;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATA lpFindFileData,
                                              int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATA lpFindFileData);

        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr hFindFile);

        static int ReadDirectoryLegacy(string dirPath, List<DirEntry> entries)
        {
            WIN32_FIND_DATA fd;
            IntPtr h = FindFirstFileExW(LongPath(dirPath) + "*", FindExInfoBasic, out fd, 0, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
            if (h == INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                return err == ERROR_FILE_NOT_FOUND ? 0 : err;
            }
            try
            {
                do
                {
                    if (fd.cFileName == "." || fd.cFileName == "..") continue;
                    long size = ((long)fd.nFileSizeHigh << 32) | fd.nFileSizeLow;
                    entries.Add(new DirEntry
                    {
                        Name = fd.cFileName,
                        Attributes = fd.dwFileAttributes,
                        ReparseTag = fd.dwReserved0,
                        Logical = size,
                        Allocated = size,
                        LastWrite = ((long)fd.ftLastWriteTime.High << 32) | fd.ftLastWriteTime.Low
                    });
                } while (FindNextFileW(h, out fd));
                int last = Marshal.GetLastWin32Error();
                return last == ERROR_NO_MORE_FILES ? 0 : last;
            }
            finally
            {
                FindClose(h);
            }
        }

        public static string LongPath(string p)
        {
            if (p.StartsWith(@"\\?\")) return p;
            if (p.StartsWith(@"\\")) return @"\\?\UNC\" + p.Substring(2);
            return @"\\?\" + p;
        }

        // ── Іконки оболонки ──

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        public const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon GetIcon(string path, uint attr, uint flags)
        {
            var sfi = new SHFILEINFO();
            SHGetFileInfo(path, attr, ref sfi, (uint)Marshal.SizeOf(sfi), SHGFI_ICON | flags);
            if (sfi.hIcon == IntPtr.Zero) return null;
            var ico = (Icon)Icon.FromHandle(sfi.hIcon).Clone();
            DestroyIcon(sfi.hIcon);
            return ico;
        }

        // ── Видалення в кошик ──

        // shellapi.h пакує SHFILEOPSTRUCT по 1 байту на x86 і по 8 на x64, тому дві версії структури
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        /// <summary>Те саме, що SHFILEOPSTRUCT, але з упаковкою x86. Поля мають збігатися з SHFILEOPSTRUCT.</summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        struct SHFILEOPSTRUCT32
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 op);

        // Власні коди SHFileOperation (DE_*). За документацією вони мають пріоритет над однаковими кодами Win32.
        // 0x77, 0x7B, 0x7F у цей діапазон не входять — це звичайні коди Win32 (напр. 0x7B = ERROR_INVALID_NAME).
        const int DE_ERRORONDEST = 0x10000;
        static readonly Dictionary<int, string> ShellErrors = new Dictionary<int, string>
        {
            { 0x71, "джерело і призначення — той самий файл" },
            { 0x72, "кілька джерел, одне призначення" },
            { 0x73, "різні папки" },
            { 0x74, "не можна обробити корінь диска" },
            { 0x75, "операцію скасовано" },
            { 0x76, "призначення всередині джерела" },
            { 0x78, "немає доступу" },
            { 0x79, "шлях задовгий" },
            { 0x7A, "забагато призначень" },
            { 0x7C, "неправильний шлях або файл не знайдено" },
            { 0x7D, "джерело і призначення мають ту саму батьківську папку" },
            { 0x7E, "призначення — файл, а не папка" },
            { 0x80, "призначення — папка, а не файл" },
            { 0x81, "ім'я задовге" },
            { 0x82, "призначення — CD-ROM" },
            { 0x83, "призначення — DVD" },
            { 0x84, "призначення — записуваний CD" },
            { 0x85, "файл завеликий для призначення" },
            { 0x86, "джерело — CD-ROM" },
            { 0x87, "джерело — DVD" },
            { 0x88, "джерело — записуваний CD" },
            { 0xB7, "під час операції перевищено MAX_PATH (шлях задовгий)" },
            { 0x402, "невідома помилка шляху" },
        };

        /// <summary>Пояснює ненульовий код SHFileOperation людською мовою: спершу як DE_*, інакше як код Win32.</summary>
        public static string DescribeShellError(int rc)
        {
            string hex = " (0x" + rc.ToString("X") + ")";
            if (rc == DE_ERRORONDEST) return "невідома помилка на стороні призначення" + hex;
            int code = rc & ~DE_ERRORONDEST;
            string text;
            if (ShellErrors.TryGetValue(code, out text))
                return ((rc & DE_ERRORONDEST) != 0 ? "помилка на стороні призначення: " : "") + text + hex;
            return new Win32Exception(rc).Message + hex;
        }

        // ── Томи і кошик ──

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathNameW(string fileName, System.Text.StringBuilder volumePath, int length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetDriveTypeW(string rootPath);

        const uint DRIVE_FIXED = 3;

        /// <summary>Корінь тому, на якому лежить path («C:\», або «C:\Mount\», якщо там змонтовано інший том); null — невідомо.</summary>
        public static string VolumeRoot(string path)
        {
            var sb = new System.Text.StringBuilder(1024);
            return GetVolumePathNameW(path, sb, sb.Capacity) ? sb.ToString() : null;
        }

        /// <summary>Чи лежить path на локальному нерухомому томі (лише там є кошик).</summary>
        public static bool IsOnFixedVolume(string path)
        {
            string root = VolumeRoot(path);
            return root != null && GetDriveTypeW(root) == DRIVE_FIXED;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        static extern int SHQueryRecycleBin(string rootPath, IntPtr info);

        /// <summary>Скільки об'єктів у кошику тому, на якому лежить path; null — не вдалося дізнатися.</summary>
        public static long? RecycleBinItemCount(string path)
        {
            // SHQUERYRBINFO { DWORD cbSize; __int64 i64Size; __int64 i64NumItems; } пакується, як і SHFILEOPSTRUCT,
            // по 1 байту на x86 і по 8 на x64. Нам потрібне одне поле, тож простіше прочитати його за зміщенням.
            int sizeOffset = IntPtr.Size == 8 ? 8 : 4;
            int numItemsOffset = sizeOffset + 8;
            int structSize = numItemsOffset + 8;
            string root = VolumeRoot(path);
            if (root == null) return null;
            IntPtr buf = Marshal.AllocHGlobal(structSize);
            try
            {
                for (int i = 0; i < structSize; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.WriteInt32(buf, 0, structSize);
                if (SHQueryRecycleBin(root, buf) != 0) return null;
                return Marshal.ReadInt64(buf, numItemsOffset);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        const uint FO_DELETE = 3;
        const ushort FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_WANTNUKEWARNING = 0x4000;

        /// <summary>Видаляє в кошик. Якщо об'єкт не може потрапити в кошик, оболонка спершу
        /// попередить про безповоротне видалення (FOF_WANTNUKEWARNING).</summary>
        public static int MoveToRecycleBin(IntPtr owner, string path, out bool aborted)
        {
            string from = path + "\0";   // список має закінчуватися двома нулями
            const ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING;
            int rc;
            if (IntPtr.Size == 8)
            {
                var op = new SHFILEOPSTRUCT { hwnd = owner, wFunc = FO_DELETE, pFrom = from, fFlags = flags };
                rc = SHFileOperation(ref op);
                aborted = op.fAnyOperationsAborted;
            }
            else
            {
                var op = new SHFILEOPSTRUCT32 { hwnd = owner, wFunc = FO_DELETE, pFrom = from, fFlags = flags };
                rc = SHFileOperation32(ref op);
                aborted = op.fAnyOperationsAborted;
            }
            return rc;
        }
    }

    // ───────────────────────────── Сканер ─────────────────────────────

    sealed class Scanner
    {
        public const long BigFileThreshold = 1024 * 1024; // файли від 1 МБ зберігаються поштучно
        const int MaxDepth = 1000;                        // захист від переповнення стеку
        const int ParallelDepth = 3;

        public volatile bool Cancel;
        public volatile string Current = "";
        public long FileCount, DirCount, Bytes, ErrorDirs, CloudFiles, HardlinkDuplicates, HardlinkBytes;
        public readonly ConcurrentDictionary<string, ExtCounter> Ext =
            new ConcurrentDictionary<string, ExtCounter>(StringComparer.OrdinalIgnoreCase);
        public readonly List<Node> BigFiles = new List<Node>();

        // FileId уже врахованих файлів: жорсткі посилання рахуються один раз
        // Набір поділено на частини з окремими lock, щоб паралельні потоки не чекали один одного
        const int SeenIdShards = 64; // степінь двійки: індекс частини = fileId & (SeenIdShards - 1)
        readonly HashSet<long>[] seenIds = Enumerable.Range(0, SeenIdShards).Select(i => new HashSet<long>()).ToArray();

        public static string ExtOf(string name)
        {
            int dot = name.LastIndexOf('.');
            if (dot <= 0 || dot == name.Length - 1) return "";
            return name.Substring(dot).ToLowerInvariant();
        }

        public Node Scan(string root)
        {
            var node = new Node { Name = root, Kind = NodeKind.Dir };
            ScanDir(node, root.EndsWith("\\") ? root : root + "\\", 0);
            return node;
        }

        bool FirstSighting(long fileId)
        {
            // 0 — ФС не дає FileId; FILE_INVALID_FILE_ID — 128-бітний ID ReFS/Dev Drive не вміщується в 64 біти.
            // В обох випадках дедуплікувати нема за чим, інакше всі файли злилися б в один.
            if (fileId == 0 || fileId == Native.FILE_INVALID_FILE_ID) return true;
            var set = seenIds[(int)(fileId & (SeenIdShards - 1))];
            lock (set) return set.Add(fileId);
        }

        void ScanDir(Node dir, string path, int depth)
        {
            Interlocked.Increment(ref DirCount);
            Current = path;
            dir.Children = Node.None;

            if (depth > MaxDepth)
            {
                dir.Error = Node.ErrTooDeep;
                dir.Incomplete = true;
                dir.UnreadDirs = 1;
                Interlocked.Increment(ref ErrorDirs);
                return;
            }

            var entries = new List<DirEntry>();
            int err = Native.ReadDirectory(path, entries);
            if (err == Native.ERROR_FILE_NOT_FOUND || err == Native.ERROR_PATH_NOT_FOUND) err = 0; // папку видалили під час сканування — вважаємо порожньою
            if (err != 0)
            {
                dir.Error = err;
                Interlocked.Increment(ref ErrorDirs);
            }

            var subdirs = new List<Node>();
            var kids = new List<Node>();
            long filesSize = 0, filesLogical = 0, fileCount = 0, smallSize = 0, smallLogical = 0, smallCount = 0;
            bool incomplete = false;
            long unread = err != 0 ? 1 : 0;

            foreach (var e in entries)
            {
                if (Cancel) { incomplete = true; break; }

                if ((e.Attributes & Native.ATTR_DIRECTORY) != 0)
                {
                    // Junction / symlink / точку монтування не обходимо: інакше подвійний облік і цикли
                    if ((e.Attributes & Native.ATTR_REPARSE) != 0 &&
                        (e.ReparseTag == Native.TAG_MOUNT_POINT || e.ReparseTag == Native.TAG_SYMLINK))
                        continue;
                    subdirs.Add(new Node { Name = e.Name, Parent = dir, Kind = NodeKind.Dir });
                    continue;
                }

                long size = e.Allocated, logical = e.Logical;
                if ((e.Attributes & Native.ATTR_CLOUD_ONLY) != 0) Interlocked.Increment(ref CloudFiles);
                if (!FirstSighting(e.FileId))
                {
                    Interlocked.Increment(ref HardlinkDuplicates);
                    Interlocked.Add(ref HardlinkBytes, size);
                    size = 0; logical = 0;
                }

                fileCount++;
                filesSize += size;
                filesLogical += logical;
                Interlocked.Increment(ref FileCount);
                Interlocked.Add(ref Bytes, size);

                var st = Ext.GetOrAdd(ExtOf(e.Name), k => new ExtCounter());
                Interlocked.Add(ref st.Size, size);
                Interlocked.Increment(ref st.Count);

                if (size >= BigFileThreshold)
                {
                    DateTime mod;
                    try { mod = DateTime.FromFileTime(e.LastWrite); } catch { mod = DateTime.MinValue; }
                    var f = new Node { Name = e.Name, Parent = dir, Kind = NodeKind.File, Size = size, Logical = logical, Files = 1, Modified = mod };
                    kids.Add(f);
                    lock (BigFiles) BigFiles.Add(f);
                }
                else
                {
                    smallSize += size;
                    smallLogical += logical;
                    smallCount++;
                }
            }

            if (!Cancel)
            {
                if (depth < ParallelDepth && subdirs.Count > 1)
                {
                    Parallel.ForEach(subdirs, new ParallelOptions { MaxDegreeOfParallelism = 8 },
                                     d => { if (!Cancel) ScanDir(d, path + d.Name + "\\", depth + 1); });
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

            long total = filesSize, logicalTotal = filesLogical, files = fileCount, dirs = subdirs.Count;
            foreach (var d in subdirs)
            {
                if (d.Children == null) { d.Children = Node.None; d.Incomplete = true; } // не дійшли через «Стоп»
                if (d.Incomplete) incomplete = true;
                unread += d.UnreadDirs;
                total += d.Size; logicalTotal += d.Logical; files += d.Files; dirs += d.Dirs;
            }
            dir.Size = total; dir.Logical = logicalTotal; dir.Files = files; dir.Dirs = dirs;
            dir.Incomplete = incomplete;
            dir.UnreadDirs = unread;

            kids.AddRange(subdirs);
            if (smallCount > 0)
                kids.Add(new Node
                {
                    Name = "[" + Display.Num(smallCount) + " дрібних файлів < " + Display.Size(BigFileThreshold) + "]",
                    Parent = dir, Kind = NodeKind.SmallFilesGroup, Size = smallSize, Logical = smallLogical, Files = smallCount
                });
            kids.Sort(Node.BySizeDesc);
            dir.Children = kids.ToArray();
        }
    }

    // ───────────────────────────── Форматування ─────────────────────────────

    static class Display
    {
        static readonly string[] Units = { "Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ" };

        public static string Size(long b)
        {
            if (b < 0) return "−" + Size(-b);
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

        /// <summary>Скидає виділення і змінює кількість рядків віртуального списку.</summary>
        public void ResetVirtual(int count)
        {
            SelectedIndices.Clear();
            VirtualListSize = count;
            Invalidate();
        }
    }

    // ───────────────────────────── Treemap ─────────────────────────────

    sealed class Treemap : Control
    {
        struct Tile { public RectangleF Rect; public Node Node; }

        static readonly Color[] Palette =
        {
            Color.FromArgb(66, 133, 244), Color.FromArgb(219, 68, 55), Color.FromArgb(244, 180, 0),
            Color.FromArgb(15, 157, 88), Color.FromArgb(171, 71, 188), Color.FromArgb(0, 172, 193),
            Color.FromArgb(255, 112, 67), Color.FromArgb(158, 157, 36), Color.FromArgb(92, 107, 192),
            Color.FromArgb(240, 98, 146), Color.FromArgb(0, 137, 123), Color.FromArgb(141, 110, 99)
        };

        const int MaxNestLevel = 3;

        readonly List<Tile> tiles = new List<Tile>();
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
            if (selected == null) return;
            foreach (var t in tiles)
            {
                if (t.Node != selected) continue;
                var r = Rectangle.Round(t.Rect);
                r.Width = Math.Max(1, r.Width - 1); r.Height = Math.Max(1, r.Height - 1);
                using (var p = new Pen(Color.White, 3)) e.Graphics.DrawRectangle(p, r);
                e.Graphics.DrawRectangle(Pens.Black, r);
                break;
            }
        }

        void Build()
        {
            tiles.Clear();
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
            var items = parent.Children.Where(c => c.Size > 0).ToList();
            if (items.Count == 0) return;
            items.Sort(Node.BySizeDesc);
            var placed = Squarify(items, area);
            int lineHeight = Font.Height;

            for (int i = 0; i < placed.Count; i++)
            {
                Node n = placed[i].Key;
                RectangleF r = placed[i].Value;
                if (r.Width < 1f || r.Height < 1f) continue;
                Color baseColor = level == 0 ? Palette[i % Palette.Length] : inherited;
                tiles.Add(new Tile { Rect = r, Node = n });

                bool nest = n.IsDir && n.Children != null && n.Children.Length > 0 && level < MaxNestLevel &&
                            r.Width > 24 && r.Height > lineHeight + 16;
                if (nest)
                {
                    using (var b = new SolidBrush(Shade(baseColor, -0.45 + level * 0.08))) g.FillRectangle(b, r);
                    float header = (r.Height > lineHeight * 3 && r.Width > 40) ? lineHeight + 1 : 2;
                    if (header > 2)
                        DrawLabel(g, n.Name + "   " + Display.Size(n.Size), new RectangleF(r.X + 3, r.Y + 1, r.Width - 6, header), Color.White);
                    var inner = new RectangleF(r.X + 2, r.Y + header, r.Width - 4, r.Height - header - 2);
                    if (inner.Width >= 2 && inner.Height >= 2) DrawLevel(g, n, inner, level + 1, baseColor);
                }
                else
                {
                    Color c = n.IsGroup ? Blend(baseColor, Color.Gray, 0.65) : n.IsDir ? baseColor : Shade(baseColor, 0.18);
                    FillCushion(g, r, c);
                    if (r.Width > 46 && r.Height > lineHeight * 2 + 2)
                        DrawLabel(g, n.Name + "\n" + Display.Size(n.Size), RectangleF.Inflate(r, -3, -2),
                                  Luma(c) > 150 ? Color.Black : Color.White);
                }
            }
        }

        // Squarified treemap (Bruls, Huizing, van Wijk); items мають бути відсортовані за спаданням
        static List<KeyValuePair<Node, RectangleF>> Squarify(List<Node> items, RectangleF rect)
        {
            var res = new List<KeyValuePair<Node, RectangleF>>();
            double total = items.Sum(n => (double)n.Size);
            if (total <= 0) return res;
            double scale = (double)rect.Width * rect.Height / total;
            int i = 0, count = items.Count;
            RectangleF r = rect;

            while (i < count)
            {
                if (r.Width < 0.5f || r.Height < 0.5f) break;
                double side = Math.Min(r.Width, r.Height);
                int j = i;
                double rowArea = 0, worst = double.MaxValue;
                double maxArea = items[i].Size * scale;
                while (j < count)
                {
                    double withNext = rowArea + items[j].Size * scale;
                    double minArea = items[j].Size * scale;
                    double ratio = Math.Max(side * side * maxArea / (withNext * withNext), (withNext * withNext) / (side * side * minArea));
                    if (j > i && ratio > worst) break;
                    worst = ratio; rowArea = withNext; j++;
                }
                double thick = rowArea / side;
                bool column = r.Width >= r.Height;
                double pos = column ? r.Y : r.X;
                for (int k = i; k < j; k++)
                {
                    double len = items[k].Size * scale / thick;
                    var cell = column ? new RectangleF(r.X, (float)pos, (float)thick, (float)len)
                                      : new RectangleF((float)pos, r.Y, (float)len, (float)thick);
                    res.Add(new KeyValuePair<Node, RectangleF>(items[k], cell));
                    pos += len;
                }
                r = column ? new RectangleF(r.X + (float)thick, r.Y, r.Width - (float)thick, r.Height)
                           : new RectangleF(r.X, r.Y + (float)thick, r.Width, r.Height - (float)thick);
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

        static Color Shade(Color c, double amount)
        {
            return amount >= 0 ? Blend(c, Color.White, amount) : Blend(c, Color.Black, -amount);
        }

        static Color Blend(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        static double Luma(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; }

        Node HitTest(Point p)
        {
            for (int i = tiles.Count - 1; i >= 0; i--)
                if (tiles[i].Rect.Contains(p.X, p.Y)) return tiles[i].Node;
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

    // ───────────────────────────── Диски ─────────────────────────────

    static class Drives
    {
        public static IEnumerable<DriveInfo> Ready()
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                bool ready;
                try { ready = d.IsReady; } catch { ready = false; }
                if (ready) yield return d;
            }
        }

        public static long Used(DriveInfo d) { return d.TotalSize - d.TotalFreeSpace; }

        public static string TypeName(DriveType t)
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

        /// <summary>Кошик є лише на локальних нерухомих томах; на мережевих і знімних видалення безповоротне.
        /// Том визначається за самим шляхом, тож диск, змонтований у папку, теж розпізнається правильно.</summary>
        public static bool HasRecycleBin(string path)
        {
            if (path.StartsWith(@"\\")) return false;
            return Native.IsOnFixedVolume(path);
        }
    }

    // ───────────────────────────── Головне вікно ─────────────────────────────

    sealed class MainForm : Form
    {
        const int TopFilesLimit = 5000;
        const int ShellMaxPath = 259;
        const string IconKeyDir = "<dir>", IconKeyFile = "<file>";

        // Колонки списку папок
        const int ColName = 0, ColSize = 1, ColShare = 2, ColLogical = 3, ColFiles = 4, ColDirs = 5;
        // Колонки списку найбільших файлів
        const int FColName = 0, FColSize = 1, FColModified = 2, FColLocation = 3;

        readonly string startPath;
        readonly float dpiScale;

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
        Node[] curItems = Node.None;
        Node[] topFiles = Node.None;
        readonly SortState folderSort = new SortState(ColSize, false);
        readonly SortState filesSort = new SortState(FColSize, false);
        long driveUsed = -1;      // зайнято на диску кореня сканування (якщо скануємо цілий диск)
        long recycledBytes;       // скільки переміщено в кошик цього сеансу (це місце досі зайняте)
        bool suppressSelect;

        public MainForm(string startPath)
        {
            this.startPath = startPath;
            Text = "Disk Usage — що займає місце на дисках";
            Font = new Font("Segoe UI", 9f);
            using (var g = CreateGraphics()) dpiScale = g.DpiX / 96f;
            Size = new Size(Dpi(1280), Dpi(800));
            MinimumSize = new Size(Dpi(700), Dpi(450));
            StartPosition = FormStartPosition.CenterScreen;

            Icon = LoadAppIcon();

            BuildIcons();
            BuildUi();
            LoadDrives();

            timer = new System.Windows.Forms.Timer { Interval = 250 };
            timer.Tick += (s, e) => UpdateProgress();

            Load += (s, e) => { split.SplitterDistance = (int)(split.Width * 0.5); };
            Shown += (s, e) => { if (!string.IsNullOrEmpty(this.startPath)) StartScan(this.startPath); };
            FormClosing += (s, e) => { if (scanner != null) scanner.Cancel = true; };
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && scanning && scanner != null)
            {
                scanner.Cancel = true;
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Перераховує пікселі з 96 DPI у поточний масштаб екрана.</summary>
        int Dpi(int px) { return (int)Math.Round(px * dpiScale); }

        // ─── Іконки ───

        void BuildIcons()
        {
            icons = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(Dpi(16), Dpi(16)) };
            const uint small = Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES;
            AddIcon(IconKeyDir, Native.GetIcon("folder", Native.ATTR_DIRECTORY, small));
            AddIcon(IconKeyFile, Native.GetIcon("file", Native.ATTR_NORMAL, small));
        }

        /// <summary>Значок програми з вбудованого ресурсу (усі розміри, щоб і заголовок, і Alt+Tab були чіткими).
        /// Якщо збірка без ресурсу — значок, вшитий у сам exe.</summary>
        static Icon LoadAppIcon()
        {
            try
            {
                using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("DiskUsage.ico"))
                    if (s != null) return new Icon(s);
            }
            catch { }
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { return null; }
        }

        int AddIcon(string key, Icon ico)
        {
            if (ico == null) return iconIndex.ContainsKey(IconKeyFile) ? iconIndex[IconKeyFile] : -1;
            // ImageList звертається до джерела ліниво, тому додаємо незалежну копію-bitmap
            icons.Images.Add(key, ico.ToBitmap());
            int idx = icons.Images.Count - 1;
            iconIndex[key] = idx;
            ico.Dispose();
            return idx;
        }

        int IconFor(Node n)
        {
            if (n.IsDir) return iconIndex[IconKeyDir];
            if (n.IsGroup) return iconIndex[IconKeyFile];
            return IconForExt(Scanner.ExtOf(n.Name));
        }

        int IconForExt(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return iconIndex[IconKeyFile];
            int idx;
            if (iconIndex.TryGetValue(ext, out idx)) return idx;
            Icon ico = null;
            try { ico = Native.GetIcon("x" + ext, Native.ATTR_NORMAL, Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES); } catch { }
            idx = AddIcon(ext, ico);
            iconIndex[ext] = idx;
            return idx;
        }

        // ─── UI ───

        Label MakeHint(string text)
        {
            return new Label
            {
                Dock = DockStyle.Bottom, Height = Dpi(26), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray,
                Padding = new Padding(Dpi(8), 0, 0, 0), Text = text
            };
        }

        void BuildUi()
        {
            // Панель інструментів
            var ts = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(Dpi(6), Dpi(3), Dpi(6), Dpi(3)) };
            btnDrive = new ToolStripDropDownButton("💽 Сканувати диск");
            btnDrive.DropDownOpening += (s, e) => FillDriveMenu();
            btnFolder = new ToolStripButton("📁 Сканувати папку…");
            btnFolder.Click += (s, e) => ChooseFolder();
            btnRescan = new ToolStripButton("⟳ Пересканувати") { Enabled = false };
            btnRescan.Click += (s, e) => { if (rootNode != null) StartScan(rootNode.Name); };
            btnStop = new ToolStripButton("■ Стоп") { Enabled = false, ToolTipText = "Зупинити сканування (Esc)" };
            btnStop.Click += (s, e) => { if (scanner != null) scanner.Cancel = true; };
            btnUp = new ToolStripButton("▲ Вгору") { Enabled = false };
            btnUp.Click += (s, e) => GoUp();
            btnAdmin = new ToolStripButton("🛡 Перезапустити як адміністратор") { Alignment = ToolStripItemAlignment.Right };
            btnAdmin.ToolTipText = "Без прав адміністратора частина системних папок недоступна і не буде врахована";
            btnAdmin.Click += (s, e) => RestartAsAdmin();
            btnAdmin.Visible = !IsAdmin();
            ts.Items.AddRange(new ToolStripItem[] { btnDrive, btnFolder, btnRescan, btnStop, new ToolStripSeparator(), btnUp, btnAdmin });

            pathLabel = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = Dpi(28), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(Dpi(8), 0, Dpi(8), 0), BackColor = Color.FromArgb(240, 243, 248),
                Font = new Font("Segoe UI Semibold", 9.5f), AutoEllipsis = true,
                Text = "Оберіть диск (вкладка «Диски» — подвійний клік) або папку для аналізу"
            };

            // Статус
            var ss = new StatusStrip();
            statusLabel = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft, Text = "Готово" };
            progress = new ToolStripProgressBar { Style = ProgressBarStyle.Marquee, Visible = false, Size = new Size(Dpi(150), Dpi(16)) };
            ss.Items.Add(statusLabel);
            ss.Items.Add(progress);

            // Контекстне меню
            ctx = new ContextMenuStrip();
            miGo = new ToolStripMenuItem("Перейти", null, (s, e) => GoToNode(ctxNode));
            miOpen = new ToolStripMenuItem("Відкрити", null, (s, e) => OpenNode(ctxNode));
            miExplorer = new ToolStripMenuItem("Показати в Провіднику", null, (s, e) => ShowInExplorer(ctxNode));
            miCopy = new ToolStripMenuItem("Копіювати шлях", null, (s, e) => { if (ctxNode != null) Clipboard.SetText(ctxNode.ShellPath); });
            miDelete = new ToolStripMenuItem("Видалити в кошик…", null, (s, e) => DeleteNode(ctxNode));
            ctx.Items.AddRange(new ToolStripItem[] { miGo, miOpen, miExplorer, miCopy, new ToolStripSeparator(), miDelete });
            ctx.Opening += OnCtxOpening;

            // Вкладки
            tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(Dpi(12), Dpi(4)) };
            tabDrives = new TabPage("Диски");
            tabFolders = new TabPage("Папки і карта");
            tabFiles = new TabPage("Найбільші файли");
            tabExt = new TabPage("Типи файлів");
            tabs.TabPages.AddRange(new[] { tabDrives, tabFolders, tabFiles, tabExt });

            BuildDrivesTab();
            BuildFoldersTab();
            BuildFilesTab();
            BuildExtTab();

            Controls.Add(tabs);
            Controls.Add(pathLabel);
            Controls.Add(ts);
            Controls.Add(ss);
        }

        void BuildDrivesTab()
        {
            drivesList = new BufferedListView { SmallImageList = icons };
            drivesList.Columns.Add("Диск", Dpi(110));
            drivesList.Columns.Add("Мітка", Dpi(160));
            drivesList.Columns.Add("Тип / ФС", Dpi(130));
            drivesList.Columns.Add("Обсяг", Dpi(90), HorizontalAlignment.Right);
            drivesList.Columns.Add("Зайнято", Dpi(90), HorizontalAlignment.Right);
            drivesList.Columns.Add("Вільно", Dpi(90), HorizontalAlignment.Right);
            var fillColumn = drivesList.Columns.Add("Заповнення", Dpi(260));
            SetupShareBar(drivesList, fillColumn.Index, it =>
            {
                var d = it.Tag as DriveInfo;
                if (d == null) return 0;
                try { return d.TotalSize > 0 ? (double)Drives.Used(d) / d.TotalSize : 0; } catch { return 0; }
            }, f => f >= 0.9 ? Color.FromArgb(218, 59, 1) : f >= 0.75 ? Color.FromArgb(234, 157, 0) : Color.FromArgb(38, 120, 220));
            drivesList.DoubleClick += (s, e) => ScanSelectedDrive();
            drivesList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) ScanSelectedDrive();
                else if (e.KeyCode == Keys.F5) LoadDrives();
            };
            tabDrives.Controls.Add(drivesList);
            tabDrives.Controls.Add(MakeHint("Подвійний клік по диску — почати сканування.  F5 — оновити список."));
        }

        void BuildFoldersTab()
        {
            folderList = new BufferedListView { VirtualMode = true, SmallImageList = icons, ContextMenuStrip = ctx };
            folderList.Columns.Add("Назва", Dpi(250));
            folderList.Columns.Add("На диску", Dpi(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Частка", Dpi(150));
            folderList.Columns.Add("Логічний", Dpi(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Файлів", Dpi(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Папок", Dpi(65), HorizontalAlignment.Right);
            folderList.RetrieveVirtualItem += (s, e) => e.Item = MakeFolderItem(curItems[e.ItemIndex]);
            SetupShareBar(folderList, ColShare, it =>
            {
                var n = it.Tag as Node;
                return (n == null || current == null || current.Size <= 0) ? 0 : (double)n.Size / current.Size;
            }, f => Color.FromArgb(38, 120, 220));
            folderList.ColumnClick += (s, e) =>
            {
                folderSort.Click(e.Column, e.Column == ColName);
                if (current != null) ShowNode(current, SelectedNode(folderList, curItems));
            };
            folderList.SelectedIndexChanged += (s, e) =>
            {
                if (suppressSelect) return;
                var n = SelectedNode(folderList, curItems);
                treemap.Selected = n;
                if (n != null) ShowNodeStatus(n);
            };
            folderList.DoubleClick += (s, e) => ActivateFolderItem(SelectedNode(folderList, curItems));
            folderList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) ActivateFolderItem(SelectedNode(folderList, curItems));
                else if (e.KeyCode == Keys.Back) GoUp();
                else if (e.KeyCode == Keys.Delete) DeleteNode(SelectedNode(folderList, curItems));
            };

            treemap = new Treemap { Dock = DockStyle.Fill, ContextMenuStrip = ctx };
            treemap.NodeHover += n => { if (n != null) ShowNodeStatus(n); };
            treemap.NodeClicked += OnTreemapClick;
            treemap.NodeDoubleClicked += GoToNode;

            split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = Dpi(5) };
            split.Panel1.Controls.Add(folderList);
            split.Panel2.Controls.Add(treemap);
            tabFolders.Controls.Add(split);
        }

        void BuildFilesTab()
        {
            filesList = new BufferedListView { VirtualMode = true, SmallImageList = icons, ContextMenuStrip = ctx };
            filesList.Columns.Add("Файл", Dpi(300));
            filesList.Columns.Add("На диску", Dpi(90), HorizontalAlignment.Right);
            filesList.Columns.Add("Змінено", Dpi(130));
            filesList.Columns.Add("Розташування", Dpi(600));
            filesList.RetrieveVirtualItem += (s, e) =>
            {
                var n = topFiles[e.ItemIndex];
                var it = new ListViewItem(n.Name, IconFor(n)) { Tag = n };
                it.SubItems.Add(Display.Size(n.Size));
                it.SubItems.Add(n.Modified == DateTime.MinValue ? "" : n.Modified.ToString("yyyy-MM-dd HH:mm"));
                it.SubItems.Add(n.Parent != null ? n.Parent.FullPath : "");
                e.Item = it;
            };
            filesList.ColumnClick += (s, e) =>
            {
                filesSort.Click(e.Column, e.Column == FColName || e.Column == FColLocation);
                filesSort.Apply(topFiles, FilesComparer);
                filesList.ResetVirtual(topFiles.Length);
            };
            filesList.DoubleClick += (s, e) => GoToNode(SelectedNode(filesList, topFiles));
            filesList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) GoToNode(SelectedNode(filesList, topFiles));
                else if (e.KeyCode == Keys.Delete) DeleteNode(SelectedNode(filesList, topFiles));
            };
            tabFiles.Controls.Add(filesList);
            tabFiles.Controls.Add(MakeHint("До " + Display.Num(TopFilesLimit) + " найбільших файлів (від " +
                Display.Size(Scanner.BigFileThreshold) + "). Подвійний клік — перейти до файлу в дереві, Delete — у кошик."));
        }

        void BuildExtTab()
        {
            extList = new BufferedListView { SmallImageList = icons };
            extList.Columns.Add("Розширення", Dpi(180));
            extList.Columns.Add("На диску", Dpi(90), HorizontalAlignment.Right);
            var shareColumn = extList.Columns.Add("Частка", Dpi(200));
            extList.Columns.Add("Файлів", Dpi(100), HorizontalAlignment.Right);
            extList.Columns.Add("Середній розмір", Dpi(110), HorizontalAlignment.Right);
            SetupShareBar(extList, shareColumn.Index, it => { var r = it.Tag as ExtRow; return r == null ? 0 : r.Share; },
                          f => Color.FromArgb(15, 157, 88));
            tabExt.Controls.Add(extList);
            tabExt.Controls.Add(MakeHint("Статистика за весь останній скан; після видалень оновиться при пересканувані."));
        }

        static Comparison<Node> FolderComparer(int column)
        {
            switch (column)
            {
                case ColName: return Node.ByName;
                case ColLogical: return (a, b) => a.Logical.CompareTo(b.Logical);
                case ColFiles: return (a, b) => a.Files.CompareTo(b.Files);
                case ColDirs: return (a, b) => a.Dirs.CompareTo(b.Dirs);
                default: return (a, b) => a.Size.CompareTo(b.Size);
            }
        }

        static Comparison<Node> FilesComparer(int column)
        {
            switch (column)
            {
                case FColName: return Node.ByName;
                case FColModified: return (a, b) => a.Modified.CompareTo(b.Modified);
                case FColLocation:
                    return (a, b) => string.Compare(a.Parent.FullPath, b.Parent.FullPath, StringComparison.CurrentCultureIgnoreCase);
                default: return (a, b) => a.Size.CompareTo(b.Size);
            }
        }

        void SetupShareBar(BufferedListView lv, int barColumn, Func<ListViewItem, double> share, Func<double, Color> color)
        {
            lv.OwnerDraw = true;
            lv.DrawColumnHeader += (s, e) => { e.DrawDefault = true; };
            lv.DrawItem += (s, e) => { };
            lv.DrawSubItem += (s, e) =>
            {
                if (e.ColumnIndex != barColumn) { e.DrawDefault = true; return; }
                double f = share(e.Item);
                bool sel = e.Item.Selected;
                var b = e.Bounds;
                using (var bg = new SolidBrush(sel ? SystemColors.Highlight : SystemColors.Window)) e.Graphics.FillRectangle(bg, b);
                int textWidth = Dpi(48);
                var track = new Rectangle(b.X + Dpi(4), b.Y + Dpi(4), Math.Max(0, b.Width - textWidth - Dpi(8)), Math.Max(2, b.Height - Dpi(8)));
                if (track.Width > 4)
                {
                    using (var tb = new SolidBrush(Color.FromArgb(232, 234, 238))) e.Graphics.FillRectangle(tb, track);
                    int filled = (int)Math.Round(track.Width * Math.Max(0, Math.Min(1, f)));
                    if (filled > 0) using (var fb = new SolidBrush(color(f))) e.Graphics.FillRectangle(fb, track.X, track.Y, filled, track.Height);
                }
                var textRect = new Rectangle(b.Right - textWidth - Dpi(4), b.Y, textWidth, b.Height);
                TextRenderer.DrawText(e.Graphics, Display.Pct(f), lv.Font, textRect, sel ? SystemColors.HighlightText : SystemColors.WindowText,
                                      TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
        }

        ListViewItem MakeFolderItem(Node n)
        {
            // У назві показуємо лише власні проблеми вузла; «не прочитано всередині» — у рядку стану
            string problem = n.HasOwnProblem ? n.Problem : null;
            var it = new ListViewItem(problem == null ? n.Name : n.Name + "   (" + problem + ")", IconFor(n)) { Tag = n };
            if (n.Error != 0) it.ForeColor = Color.Firebrick;
            else if (n.Incomplete) it.ForeColor = Color.DarkOrange;
            else if (n.IsGroup) it.ForeColor = Color.DimGray;
            it.SubItems.Add(Display.Size(n.Size));
            it.SubItems.Add("");
            it.SubItems.Add(Display.Size(n.Logical));
            it.SubItems.Add(n.IsDir || n.IsGroup ? Display.Num(n.Files) : "");
            it.SubItems.Add(n.IsDir ? Display.Num(n.Dirs) : "");
            return it;
        }

        // ─── Диски ───

        void LoadDrives()
        {
            drivesList.BeginUpdate();
            drivesList.Items.Clear();
            foreach (var d in Drives.Ready())
            {
                try
                {
                    string root = d.RootDirectory.FullName;
                    int ic = iconIndex.ContainsKey(root) ? iconIndex[root] : AddIcon(root, Native.GetIcon(root, 0, Native.SHGFI_SMALLICON));
                    var it = new ListViewItem(root, ic) { Tag = d };
                    it.SubItems.Add(d.VolumeLabel);
                    it.SubItems.Add(Drives.TypeName(d.DriveType) + " / " + d.DriveFormat);
                    it.SubItems.Add(Display.Size(d.TotalSize));
                    it.SubItems.Add(Display.Size(Drives.Used(d)));
                    it.SubItems.Add(Display.Size(d.TotalFreeSpace));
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
            foreach (var d in Drives.Ready())
            {
                try
                {
                    string root = d.RootDirectory.FullName;
                    string text = root + "  " + (string.IsNullOrEmpty(d.VolumeLabel) ? "" : d.VolumeLabel + "  ") +
                                  "— вільно " + Display.Size(d.TotalFreeSpace) + " з " + Display.Size(d.TotalSize);
                    var mi = new ToolStripMenuItem(text);
                    mi.Click += (s, e) => StartScan(root);
                    btnDrive.DropDownItems.Add(mi);
                }
                catch { }
            }
            if (btnDrive.DropDownItems.Count == 0) btnDrive.DropDownItems.Add(new ToolStripMenuItem("(дисків не знайдено)") { Enabled = false });
        }

        void ScanSelectedDrive()
        {
            if (drivesList.SelectedItems.Count == 0) return;
            var d = drivesList.SelectedItems[0].Tag as DriveInfo;
            if (d != null) StartScan(d.RootDirectory.FullName);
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
            statusLabel.Text = string.Format("Сканування… {0:0}с   файлів: {1}   папок: {2}   на диску: {3}   {4}",
                stopwatch.Elapsed.TotalSeconds, Display.Num(Interlocked.Read(ref sc.FileCount)),
                Display.Num(Interlocked.Read(ref sc.DirCount)), Display.Size(Interlocked.Read(ref sc.Bytes)), cur);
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
            recycledBytes = 0;
            SetScanningUi(false);
            RefreshDriveUsed();

            List<Node> big;
            lock (sc.BigFiles) big = new List<Node>(sc.BigFiles);
            big.Sort(Node.BySizeDesc);
            if (big.Count > TopFilesLimit) big.RemoveRange(TopFilesLimit, big.Count - TopFilesLimit);
            topFiles = big.ToArray();
            filesSort.Reset();
            filesList.ResetVirtual(topFiles.Length);

            FillExtList(sc);
            folderSort.Reset();
            tabs.SelectedTab = tabFolders;
            ShowNode(root);

            var parts = new List<string>
            {
                string.Format("{0}: {1} на диску ({2} логічно) у {3} файлах, {4} папках за {5:0.0} с",
                    root.Incomplete && sc.Cancel ? "Перервано — результат НЕПОВНИЙ" : "Готово",
                    Display.Size(root.Size), Display.Size(root.Logical), Display.Num(root.Files), Display.Num(root.Dirs),
                    stopwatch.Elapsed.TotalSeconds)
            };
            if (sc.ErrorDirs > 0) parts.Add("не прочитано папок: " + Display.Num(sc.ErrorDirs));
            if (sc.HardlinkDuplicates > 0)
                parts.Add("жорсткі посилання враховано один раз (" + Display.Num(sc.HardlinkDuplicates) + " повторів, " + Display.Size(sc.HardlinkBytes) + ")");
            if (sc.CloudFiles > 0) parts.Add("хмарних файлів: " + Display.Num(sc.CloudFiles));
            statusLabel.Text = string.Join("   •   ", parts);
            LoadDrives();
        }

        void RefreshDriveUsed()
        {
            driveUsed = -1;
            if (rootNode == null || rootNode.Name.Length > 3) return; // лише коли скануємо цілий диск
            try { driveUsed = Drives.Used(new DriveInfo(rootNode.Name)); } catch { }
        }

        void FillExtList(Scanner sc)
        {
            var rows = sc.Ext.Select(kv => new ExtRow { Ext = kv.Key, Size = kv.Value.Size, Count = kv.Value.Count }).ToList();
            long total = rows.Sum(r => r.Size);
            foreach (var r in rows) r.Share = total > 0 ? (double)r.Size / total : 0;
            rows.Sort((a, b) => b.Size.CompareTo(a.Size));
            extList.BeginUpdate();
            extList.Items.Clear();
            foreach (var r in rows.Take(1000))
            {
                var it = new ListViewItem(r.Ext == "" ? "(без розширення)" : r.Ext, IconForExt(r.Ext)) { Tag = r };
                it.SubItems.Add(Display.Size(r.Size));
                it.SubItems.Add("");
                it.SubItems.Add(Display.Num(r.Count));
                it.SubItems.Add(r.Count > 0 ? Display.Size(r.Size / r.Count) : "");
                extList.Items.Add(it);
            }
            extList.EndUpdate();
        }

        // ─── Навігація ───

        void ShowNode(Node n, Node select = null)
        {
            if (n == null) return;
            current = n;
            curItems = (n.Children ?? Node.None).ToArray();
            folderSort.Apply(curItems, FolderComparer);

            suppressSelect = true;
            folderList.ResetVirtual(curItems.Length);
            suppressSelect = false;

            treemap.Root = n;
            int idx = select != null ? Array.IndexOf(curItems, select) : -1;
            if (idx >= 0)
            {
                folderList.SelectedIndices.Add(idx);
                folderList.EnsureVisible(idx);
                folderList.FocusedItem = folderList.Items[idx];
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
            var parts = new List<string>
            {
                current.FullPath + "     " + Display.Size(current.Size) + " на диску",
                "логічно: " + Display.Size(current.Logical),
                "файлів: " + Display.Num(current.Files),
                "папок: " + Display.Num(current.Dirs)
            };
            if (current.Problem != null) parts.Add("⚠ " + current.Problem + (current.HasOwnProblem ? " — цифри неповні" : ""));
            if (current == rootNode && !rootNode.Incomplete && driveUsed > 0)
            {
                // Не скановане місце: системні метадані, недоступні папки, тіньові копії, кошик з цього сеансу
                long outside = driveUsed - rootNode.Size - recycledBytes;
                parts.Add("зайнято на диску: " + Display.Size(driveUsed));
                if (recycledBytes > 0) parts.Add("у кошику з цього сеансу: " + Display.Size(recycledBytes));
                parts.Add(outside >= 0
                    ? "поза скануванням: " + Display.Size(outside) + " (системні/недоступні файли, тіньові копії)"
                    : "знайдено на " + Display.Size(-outside) + " більше, ніж зайнято (диск змінився під час сканування?)");
            }
            pathLabel.Text = string.Join("   •   ", parts);
        }

        void ShowNodeStatus(Node n)
        {
            if (scanning || n == null) return;
            string pct = current != null && current.Size > 0 ? "  (" + Display.Pct((double)n.Size / current.Size) + ")" : "";
            statusLabel.Text = n.FullPath + (n.IsGroup ? "  " + n.Name : "") + "   —   " + Display.Size(n.Size) + " на диску" + pct +
                               (n.IsDir ? "   •   файлів: " + Display.Num(n.Files) : "") +
                               (n.Problem != null ? "   •   ⚠ " + n.Problem : "");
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

        /// <summary>Папку відкриває в дереві, файл — показує виділеним у його папці.</summary>
        void GoToNode(Node n)
        {
            if (n == null) return;
            tabs.SelectedTab = tabFolders;
            if (n.IsDir || n.Parent == null) ShowNode(n);
            else ShowNode(n.Parent, n);
        }

        void OnTreemapClick(Node n)
        {
            Node child = n;
            while (child != null && child.Parent != current) child = child.Parent;
            suppressSelect = true;
            folderList.SelectedIndices.Clear();
            int idx = child != null ? Array.IndexOf(curItems, child) : -1;
            if (idx >= 0) { folderList.SelectedIndices.Add(idx); folderList.EnsureVisible(idx); }
            suppressSelect = false;
            treemap.Selected = n;
            ShowNodeStatus(n);
        }

        static Node SelectedNode(ListView lv, Node[] items)
        {
            if (lv.SelectedIndices.Count == 0) return null;
            int i = lv.SelectedIndices[0];
            return i < items.Length ? items[i] : null;
        }

        // ─── Дії ───

        void OnCtxOpening(object sender, CancelEventArgs e)
        {
            var src = ctx.SourceControl;
            ctxNode = src == folderList ? SelectedNode(folderList, curItems)
                    : src == filesList ? SelectedNode(filesList, topFiles)
                    : src == treemap ? treemap.Selected : null;
            if (ctxNode == null) { e.Cancel = true; return; }
            miGo.Visible = src != folderList;
            miGo.Text = ctxNode.IsDir ? "Перейти в цю папку" : "Перейти до файлу в дереві";
            miOpen.Enabled = !ctxNode.IsGroup;
            miDelete.Enabled = !ctxNode.IsGroup && ctxNode.Parent != null && !scanning;
        }

        /// <summary>Провідник і кошик не працюють зі шляхами довше MAX_PATH — попереджаємо замість тихої помилки.</summary>
        bool ShellCanHandle(string path)
        {
            if (path.Length <= ShellMaxPath) return true;
            try { Clipboard.SetText(path); } catch { }
            MessageBox.Show(this, "Шлях має " + path.Length + " символів, а Провідник і кошик Windows працюють лише зі шляхами до " +
                                  ShellMaxPath + " символів.\n" +
                                  "Шлях скопійовано в буфер обміну.\n\n" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        void ShellStart(string file, string args)
        {
            try { Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void OpenNode(Node n)
        {
            if (n == null || n.IsGroup || !ShellCanHandle(n.FullPath)) return;
            ShellStart(n.FullPath, null);
        }

        void ShowInExplorer(Node n)
        {
            if (n == null || !ShellCanHandle(n.ShellPath)) return;
            if (n.IsGroup) ShellStart("explorer.exe", "\"" + n.ShellPath + "\"");
            else ShellStart("explorer.exe", "/select,\"" + n.FullPath + "\"");
        }

        void DeleteNode(Node n)
        {
            if (n == null || n.IsGroup || n.Parent == null || scanning) return;
            string path = n.FullPath;
            if (!ShellCanHandle(path)) return;

            bool recyclable = Drives.HasRecycleBin(path);
            string what = path + "\n\nНа диску: " + Display.Size(n.Size) + (n.IsDir ? "\nФайлів: " + Display.Num(n.Files) : "");
            string question = recyclable
                ? "Перемістити в кошик?\n\n" + what
                : "⚠ На цьому диску немає кошика (мережевий або знімний диск).\nОб'єкт буде видалено НАЗАВЖДИ.\n\n" + what + "\n\nВидалити безповоротно?";
            if (MessageBox.Show(this, question, recyclable ? "Видалення в кошик" : "Безповоротне видалення",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            // Кошик питаємо за батьківською папкою: вона існує і до, і після видалення, а том за нею
            // визначається правильно навіть для диска, змонтованого в папку
            string parentDir = Path.GetDirectoryName(path) ?? path;
            long? binBefore = recyclable ? Native.RecycleBinItemCount(parentDir) : null;
            bool aborted;
            int rc = Native.MoveToRecycleBin(Handle, path, out aborted);
            bool stillExists = File.Exists(path) || Directory.Exists(path);
            if (stillExists)
            {
                if (aborted) { statusLabel.Text = "Видалення скасовано: " + path; return; }
                string reason = rc == 0 ? "Windows повідомила про успіх, але об'єкт лишився на місці" : Native.DescribeShellError(rc);
                MessageBox.Show(this, "Не вдалося видалити повністю: " + reason + "\n" + path +
                                      "\n\nЯкщо частину вмісту видалено, натисніть «Пересканувати», щоб оновити цифри.",
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // Чи справді об'єкт у кошику, видно з кількості об'єктів у кошику диска. Оболонка могла видалити
            // назавжди (кошик вимкнено, об'єкт завеликий) — тоді його місце звільнилось і в кошик не рахуємо.
            // Якщо кошик запитати не вдалося, лишається припущення за типом диска — і рядок стану про це каже.
            long? binAfter = binBefore.HasValue ? Native.RecycleBinItemCount(parentDir) : null;
            bool verified = binBefore.HasValue && binAfter.HasValue;
            bool inRecycleBin = verified ? binAfter.Value > binBefore.Value : recyclable;

            n.Detach();
            RefreshDriveUsed();
            if (inRecycleBin) recycledBytes += n.Size;
            topFiles = topFiles.Where(f => !f.IsUnder(n)).ToArray();
            filesList.ResetVirtual(topFiles.Length);
            ShowNode(current != null && current.IsUnder(n) ? n.Parent : current);
            string outcome = inRecycleBin ? (verified ? "У кошик: " : "Ймовірно, у кошик (не вдалося перевірити): ")
                                          : "Видалено назавжди: ";
            statusLabel.Text = outcome + path + " (" + Display.Size(n.Size) + ")";
        }

        static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        void RestartAsAdmin()
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" };
            // «C:\» треба передати як "C:\\", інакше \" екранує лапку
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
