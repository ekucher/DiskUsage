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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

[assembly: System.Reflection.AssemblyTitle("Disk Usage")]
[assembly: System.Reflection.AssemblyProduct("Disk Usage")]
[assembly: System.Reflection.AssemblyVersion("1.5.0.0")]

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
        public long SkippedLinks;  // мережевий шар: посилання, пропущені прямо в цій папці (не рахуються й не обходяться)
        public long Size;          // місце на диску (AllocationSize)
        public long Logical;       // логічний розмір (EndOfFile)
        public long Files;
        public long Dirs;
        public DateTime Modified;  // файл — дата зміни; папка й група — середня, зважена за розміром; MinValue — невідомо
        public Node[] Children;    // відсортовані за Size (спадання); у групи дрібних файлів — null, поки її не розгорнули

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
        public const uint ATTR_SPARSE = 0x200;
        public const uint ATTR_REPARSE = 0x400;
        public const uint ATTR_COMPRESSED = 0x800;
        public const uint ATTR_OFFLINE = 0x1000;
        public const uint ATTR_RECALL_ON_OPEN = 0x40000;
        public const uint ATTR_RECALL_ON_DATA_ACCESS = 0x400000;
        public const uint ATTR_CLOUD_ONLY = ATTR_OFFLINE | ATTR_RECALL_ON_OPEN | ATTR_RECALL_ON_DATA_ACCESS;
        public const uint TAG_MOUNT_POINT = 0xA0000003;
        public const uint TAG_SYMLINK = 0xA000000C;
        public const uint TAG_WOF = 0x80000017;      // файл стиснено через WOF (CompactOS, compact /exe)

        public const long FILE_INVALID_FILE_ID = -1;
        public const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ACCESS_DENIED = 5, ERROR_NO_MORE_FILES = 18;
        // Коди, якими ФС кажуть «цей клас інформації не підтримую»
        const int ERROR_INVALID_FUNCTION = 1, ERROR_NOT_SUPPORTED = 50, ERROR_INVALID_PARAMETER = 87, ERROR_INVALID_LEVEL = 124;
        static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        // ── Читання папки через GetFileInformationByHandleEx: дає і AllocationSize, і FileId за один прохід ──

        const uint FILE_LIST_DIRECTORY = 0x1;
        public const uint FILE_SHARE_ALL = 0x7, OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        const int FileIdBothDirectoryInfo = 10;
        const int DirBufferSize = 64 * 1024;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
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

        // ── Розмір на диску файлів, стиснених через WOF ──

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetCompressedFileSizeW(string path, out uint high);

        /// <summary>Скільки файл займає на диску за GetCompressedFileSizeW; -1 — не вдалося дізнатися.</summary>
        public static long CompressedFileSize(string fullPath)
        {
            uint high;
            uint low = GetCompressedFileSizeW(LongPath(fullPath), out high);
            if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) return -1;
            return ((long)high << 32) | low;
        }

        /// <summary>Розмір файлу на диску. Файли, стиснені через WOF (CompactOS, compact /exe:xpress|lzx), у переліку
        /// папки мають AllocationSize = 0: дані лежать в окремому потоці, а фільтр WOF ховає і reparse point, і його тег.
        /// Тому такий файл упізнаємо за тегом IO_REPARSE_TAG_WOF (якщо його видно) або за нульовим виділенням
        /// у файлу, який не вміщається в запис MFT і не є розрідженим, NTFS-стисненим чи хмарним, — і питаємо
        /// справжній розмір окремо. Решті файлів вистачає AllocationSize з переліку, без додаткових звернень.</summary>
        public static long OnDiskSize(string fullPath, DirEntry e)
        {
            if (IsRemotePath(fullPath))
            {
                // Мережевий шар: сервер (NAS) нерідко віддає AllocationSize = 0 для всіх файлів — тоді беремо логічний розмір.
                // Хмарні заглушки лишаються нульовими, як і на локальних дисках.
                if (e.Allocated == 0 && e.Logical > 0 && (e.Attributes & ATTR_CLOUD_ONLY) == 0) return e.Logical;
                return e.Allocated;
            }
            bool reparse = (e.Attributes & ATTR_REPARSE) != 0;
            bool wofTag = reparse && e.ReparseTag == TAG_WOF;
            if (!wofTag && (e.Allocated != 0 || e.Logical <= 1024 ||
                            (e.Attributes & (ATTR_SPARSE | ATTR_COMPRESSED | ATTR_CLOUD_ONLY)) != 0))
                return e.Allocated;
            // Тег відомий і не WOF (WCI, ProjFS, dedup тощо): це не стиснення WOF, зайве відкриття файла ні до чого
            if (!wofTag && reparse && e.ReparseTag != 0) return e.Allocated;
            // WOF існує лише на локальних томах; сервери SMB/NAS нерідко віддають AllocationSize = 0 для всіх файлів,
            // і додаткове відкриття кожного з них було б дуже повільним
            if (!wofTag && IsRemotePath(fullPath)) return e.Allocated;
            long size = CompressedFileSize(fullPath);
            return size >= 0 ? size : e.Allocated;
        }

        static readonly ConcurrentDictionary<string, bool> remoteDrives = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        const uint DRIVE_REMOTE = 4;

        /// <summary>Чи лежить шлях на мережевому ресурсі (UNC або відображений диск). Результат для диска кешується.</summary>
        public static bool IsRemotePath(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
            if (path.StartsWith(@"\\?\")) path = path.Substring(4);
            else if (path.StartsWith(@"\\")) return true;
            if (path.Length < 2 || path[1] != ':') return false;
            string root = path.Substring(0, 2) + "\\";
            bool remote;
            if (!remoteDrives.TryGetValue(root, out remote))
            {
                remote = GetDriveTypeW(root) == DRIVE_REMOTE;
                remoteDrives[root] = remote;
            }
            return remote;
        }

        /// <summary>Помилки Win32, після яких мережевий запит має сенс повторити (обрив, таймаут, сервер зайнятий).</summary>
        public static bool IsTransientNetworkError(int err)
        {
            switch (err)
            {
                case 53:    // ERROR_BAD_NETPATH
                case 54:    // ERROR_NETWORK_BUSY
                case 55:    // ERROR_DEV_NOT_EXIST
                case 59:    // ERROR_UNEXP_NET_ERR
                case 64:    // ERROR_NETNAME_DELETED
                case 121:   // ERROR_SEM_TIMEOUT
                case 1167:  // ERROR_DEVICE_NOT_CONNECTED
                case 1231:  // ERROR_NETWORK_UNREACHABLE
                case 1236:  // ERROR_CONNECTION_ABORTED
                    return true;
                default: return false;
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

        const uint FO_MOVE = 1, FO_DELETE = 3;
        const ushort FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200, FOF_WANTNUKEWARNING = 0x4000;

        /// <summary>Видаляє в кошик. Якщо об'єкт не може потрапити в кошик, оболонка спершу
        /// попередить про безповоротне видалення (FOF_WANTNUKEWARNING).</summary>
        public static int MoveToRecycleBin(IntPtr owner, string path, out bool aborted)
        {
            return ShellOperation(owner, FO_DELETE, path, null, FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING, out aborted);
        }

        /// <summary>Переміщує файл або папку в папку targetDir з вікном прогресу оболонки.
        /// Якщо там уже є об'єкт з таким ім'ям, оболонка сама спитає, що робити.</summary>
        public static int MoveToFolder(IntPtr owner, string path, string targetDir, out bool aborted)
        {
            return ShellOperation(owner, FO_MOVE, path, targetDir, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR, out aborted);
        }

        static int ShellOperation(IntPtr owner, uint func, string path, string target, ushort flags, out bool aborted)
        {
            string from = path + "\0";   // списки мають закінчуватися двома нулями
            string to = target == null ? null : target + "\0";
            int rc;
            if (IntPtr.Size == 8)
            {
                var op = new SHFILEOPSTRUCT { hwnd = owner, wFunc = func, pFrom = from, pTo = to, fFlags = flags };
                rc = SHFileOperation(ref op);
                aborted = op.fAnyOperationsAborted;
            }
            else
            {
                var op = new SHFILEOPSTRUCT32 { hwnd = owner, wFunc = func, pFrom = from, pTo = to, fFlags = flags };
                rc = SHFileOperation32(ref op);
                aborted = op.fAnyOperationsAborted;
            }
            return rc;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetDiskFreeSpaceExW(string directory, out long freeForCaller, out long total, out long totalFree);

        /// <summary>Скільки місця доступно поточному користувачеві на томі, де лежить папка (з урахуванням квот); null — невідомо.
        /// Працює і для дисків, змонтованих у папку, і для мережевих шляхів.</summary>
        public static long? FreeBytes(string directory)
        {
            long free, total, totalFree;
            string dir = directory.EndsWith("\\") ? directory : directory + "\\";
            return GetDiskFreeSpaceExW(dir, out free, out total, out totalFree) ? free : (long?)null;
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
        public long FileCount, DirCount, Bytes, ErrorDirs, CloudFiles, HardlinkDuplicates, HardlinkBytes, SkippedLinks, NetworkRetriesDone;
        const int NetworkRetries = 2;
        bool remote;   // сканується мережевий шлях (UNC або відображений диск)
        public bool IsRemote { get { return remote; } }
        public readonly ConcurrentDictionary<string, ExtCounter> Ext =
            new ConcurrentDictionary<string, ExtCounter>(StringComparer.OrdinalIgnoreCase);
        public readonly List<Node> BigFiles = new List<Node>();

        // FileId уже врахованих файлів: жорсткі посилання рахуються один раз
        // Набір поділено на частини з окремими lock, щоб паралельні потоки не чекали один одного
        const int SeenIdShards = 64; // степінь двійки: індекс частини = fileId & (SeenIdShards - 1)
        readonly HashSet<long>[] seenIds = Enumerable.Range(0, SeenIdShards).Select(i => new HashSet<long>()).ToArray();

        /// <summary>Як саме побудовано дерево, якщо не звичайним обходом (для рядка стану), інакше null.</summary>
        public volatile string Method;

        /// <summary>Скидає лічильники після невдалої спроби іншим способом, перед звичайним обходом.</summary>
        public void ResetCounters()
        {
            FileCount = DirCount = Bytes = ErrorDirs = CloudFiles = HardlinkDuplicates = HardlinkBytes = SkippedLinks = NetworkRetriesDone = 0;
            Ext.Clear();
            lock (BigFiles) BigFiles.Clear();
            foreach (var set in seenIds) lock (set) set.Clear();
        }

        public static string ExtOf(string name)
        {
            int dot = name.LastIndexOf('.');
            if (dot <= 0 || dot == name.Length - 1) return "";
            return name.Substring(dot).ToLowerInvariant();
        }

        public static string SmallFilesGroupName(long count)
        {
            return "[" + Display.Num(count) + " дрібних файлів < " + Display.Size(BigFileThreshold) + "]";
        }

        const long MaxFileTime = 2650467743999999999L;   // DateTime.MaxValue у форматі FILETIME

        /// <summary>FILETIME (UTC) → місцевий час; DateTime.MinValue — дата невідома або некоректна.</summary>
        public static DateTime FileTimeToLocal(long fileTime)
        {
            if (fileTime <= 0 || fileTime > MaxFileTime) return DateTime.MinValue;
            try { return DateTime.FromFileTime(fileTime); } catch { return DateTime.MinValue; }
        }

        /// <summary>Середня дата зміни, зважена за розміром (сума розмір×FILETIME / сума розмірів).</summary>
        static DateTime WeightedAge(double weightedSum, double weight)
        {
            return weight > 0 ? FileTimeToLocal((long)(weightedSum / weight)) : DateTime.MinValue;
        }

        public Node Scan(string root)
        {
            var node = new Node { Name = root, Kind = NodeKind.Dir };
            remote = Native.IsRemotePath(root);
            ScanDir(node, root.EndsWith("\\") ? root : root + "\\", 0);
            return node;
        }

        /// <summary>Спить задану кількість мс, перевіряючи Cancel кожні 50 мс. false — скасовано.</summary>
        bool SleepUnlessCancelled(int ms)
        {
            for (int waited = 0; waited < ms; waited += 50)
            {
                if (Cancel) return false;
                Thread.Sleep(Math.Min(50, ms - waited));
            }
            return !Cancel;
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
            // Мережа капризна (NAS «прокидається», обрив з'єднання): коротко повторюємо лише на мережевих шляхах (корінь не повторюємо: недоступний сервер відповів би втричі довше)
            for (int attempt = 0; remote && depth > 0 && attempt < NetworkRetries && Native.IsTransientNetworkError(err) && !Cancel; attempt++)
            {
                Interlocked.Increment(ref NetworkRetriesDone);
                if (!SleepUnlessCancelled(300 << (attempt * 2))) break;   // 300 мс, 1,2 с; Стоп перериває очікування
                entries.Clear();
                err = Native.ReadDirectory(path, entries);
            }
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
            long skippedHere = 0;   // посилання на шарі, пропущені в цій папці (для позначки у списку)
            // Вік папки й групи дрібних файлів — середня дата зміни, зважена за розміром (для карти «за віком»)
            double ageSum = 0, ageWeight = 0, smallAgeSum = 0, smallAgeWeight = 0;

            foreach (var e in entries)
            {
                if (Cancel) { incomplete = true; break; }

                if ((e.Attributes & Native.ATTR_DIRECTORY) != 0)
                {
                    // Junction / symlink / точку монтування не обходимо: інакше подвійний облік і цикли
                    // На мережевому шарі не заходимо в жоден reparse point (символічні посилання Linux тощо)
                    if ((e.Attributes & Native.ATTR_REPARSE) != 0 &&
                        (remote || e.ReparseTag == Native.TAG_MOUNT_POINT || e.ReparseTag == Native.TAG_SYMLINK))
                    {
                        Interlocked.Increment(ref SkippedLinks);
                        if (remote) skippedHere++;
                        continue;
                    }
                    subdirs.Add(new Node { Name = e.Name, Parent = dir, Kind = NodeKind.Dir });
                    continue;
                }

                long size, logical = e.Logical;
                if ((e.Attributes & Native.ATTR_CLOUD_ONLY) != 0) Interlocked.Increment(ref CloudFiles);
                if (remote && (e.Attributes & Native.ATTR_REPARSE) != 0 && e.ReparseTag == Native.TAG_SYMLINK)
                {
                    // Символічне посилання на шарі: саме посилання не займає місця, ціль пораховано окремо (або лежить поза шаром)
                    Interlocked.Increment(ref SkippedLinks);
                    skippedHere++;
                    size = 0; logical = 0;
                }
                else if (FirstSighting(e.FileId)) size = Native.OnDiskSize(path + e.Name, e);   // повтор жорсткого посилання файла не відкриваємо
                else
                {
                    size = e.Allocated;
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

                bool dated = size > 0 && e.LastWrite > 0 && e.LastWrite <= MaxFileTime;
                if (dated) { ageSum += (double)size * e.LastWrite; ageWeight += size; }

                if (size >= BigFileThreshold)
                {
                    var f = new Node { Name = e.Name, Parent = dir, Kind = NodeKind.File, Size = size, Logical = logical, Files = 1,
                                       Modified = FileTimeToLocal(e.LastWrite) };
                    kids.Add(f);
                    lock (BigFiles) BigFiles.Add(f);
                }
                else
                {
                    smallSize += size;
                    smallLogical += logical;
                    smallCount++;
                    if (dated) { smallAgeSum += (double)size * e.LastWrite; smallAgeWeight += size; }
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
                if (d.Modified != DateTime.MinValue && d.Size > 0) { ageSum += (double)d.Size * d.Modified.ToFileTime(); ageWeight += d.Size; }
            }
            dir.Size = total; dir.Logical = logicalTotal; dir.Files = files; dir.Dirs = dirs;
            dir.Incomplete = incomplete;
            dir.UnreadDirs = unread;
            dir.SkippedLinks = skippedHere;
            dir.Modified = WeightedAge(ageSum, ageWeight);

            kids.AddRange(subdirs);
            if (smallCount > 0)
                kids.Add(new Node
                {
                    Name = SmallFilesGroupName(smallCount),
                    Parent = dir, Kind = NodeKind.SmallFilesGroup, Size = smallSize, Logical = smallLogical, Files = smallCount,
                    Modified = WeightedAge(smallAgeSum, smallAgeWeight)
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
            // Власне малювання потрібне, щоб шапка колонок була в кольорах теми; рядки малюються системою, якщо їх не перехопили
            OwnerDraw = true;
            DrawColumnHeader += DrawHeader;
            DrawItem += (s, e) => { };
            DrawSubItem += (s, e) => { e.DrawDefault = true; };
        }

        int lastMin;
        bool filling;

        /// <summary>Остання колонка займає залишок ширини, щоб праворуч не лишалось порожньої смуги шапки.</summary>
        void FillLastColumn()
        {
            if (filling || Columns.Count == 0 || !IsHandleCreated) return;
            filling = true;
            try
            {
                var last = Columns[Columns.Count - 1];
                if (lastMin == 0) lastMin = Math.Min(last.Width, 80);
                int others = 0;
                for (int i = 0; i < Columns.Count - 1; i++) others += Columns[i].Width;
                int want = Math.Max(lastMin, ClientSize.Width - others);
                if (last.Width != want) last.Width = want;
            }
            finally { filling = false; }
        }

        bool fillQueued;
        void QueueFill()
        {
            if (fillQueued || !IsHandleCreated || IsDisposed) return;
            fillQueued = true;
            BeginInvoke((MethodInvoker)(() => { fillQueued = false; if (!IsDisposed) FillLastColumn(); }));
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); QueueFill(); }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) QueueFill(); }
        protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); QueueFill(); }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); QueueFill(); }
        protected override void OnColumnWidthChanged(ColumnWidthChangedEventArgs e) { base.OnColumnWidthChanged(e); QueueFill(); }

        void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            var p = Theme.P;
            using (var b = new SolidBrush(p.HeaderBack)) e.Graphics.FillRectangle(b, e.Bounds);
            if (e.ColumnIndex < 0 || e.Header == null)   // порожня смуга праворуч від останньої колонки
            {
                using (var pen = new Pen(p.Border)) e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                return;
            }
            using (var pen = new Pen(p.Border))
            {
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                if (e.ColumnIndex < Columns.Count - 1) e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
            }
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            var h = e.Header.TextAlign;
            flags |= h == HorizontalAlignment.Right ? TextFormatFlags.Right : h == HorizontalAlignment.Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;
            var r = Rectangle.Inflate(e.Bounds, -6, 0);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, Font, r, p.HeaderText, flags);
        }

        /// <summary>Скидає виділення і змінює кількість рядків віртуального списку.</summary>
        public void ResetVirtual(int count)
        {
            SelectedIndices.Clear();
            VirtualListSize = count;
            Invalidate();
        }

        /// <summary>Замінює дані віртуального списку без розсинхрону: спершу скидає виділення й розмір (поки старі рядки
        /// ще на місці — сповіщення про виділення читають саме їх), потім підставляє нові рядки і лише тоді задає розмір.</summary>
        public void ReplaceRows(Action assignRows, int count)
        {
            SelectedIndices.Clear();
            VirtualListSize = 0;
            assignRows();
            VirtualListSize = count;
            Invalidate();
        }

        /// <summary>Порожній рядок на випадок, коли список просить індекс поза даними (не має траплятися, але не падаємо).</summary>
        public ListViewItem BlankItem()
        {
            var it = new ListViewItem("");
            for (int i = 1; i < Columns.Count; i++) it.SubItems.Add("");
            return it;
        }
    }

    // ───────────────────────────── Treemap ─────────────────────────────

    enum TreemapColorMode { Folders, FileType, Age }

    /// <summary>Категорії файлів за розширенням для карти «за типом файлу».</summary>
    static class FileTypes
    {
        public const int Other = 8;
        public static readonly string[] Names =
            { "відео", "зображення", "аудіо", "архіви й образи", "документи", "програми й бібліотеки", "код", "системні", "інше" };
        public static readonly Color[] Colors =
        {
            Color.FromArgb(219, 68, 55), Color.FromArgb(244, 180, 0), Color.FromArgb(171, 71, 188),
            Color.FromArgb(141, 110, 99), Color.FromArgb(66, 133, 244), Color.FromArgb(15, 157, 88),
            Color.FromArgb(0, 172, 193), Color.FromArgb(92, 107, 192), Color.FromArgb(240, 98, 146)
        };

        static readonly string[] Extensions =
        {
            ".mp4 .mkv .avi .mov .wmv .flv .webm .m4v .mpg .mpeg .m2ts .mts .ts .3gp .vob .ogv",
            ".jpg .jpeg .png .gif .bmp .tif .tiff .webp .heic .heif .raw .cr2 .cr3 .nef .arw .dng .psd .svg .ico .xcf .avif",
            ".mp3 .wav .flac .aac .ogg .m4a .wma .opus .aiff .ape .mid",
            ".zip .rar .7z .tar .gz .tgz .bz2 .xz .zst .cab .iso .img .vhd .vhdx .vmdk .vdi .qcow2 .wim .esd .dmg",
            ".pdf .doc .docx .xls .xlsx .ppt .pptx .odt .ods .odp .rtf .txt .csv .epub .djvu .fb2 .one .pst .ost",
            ".exe .dll .msi .msp .msu .appx .msix .appxbundle .msixbundle .ocx .so .jar .apk .mui .efi .com .scr .cpl .node .pyd .lib .pdb .winmd",
            ".cs .c .cpp .h .hpp .py .js .java .go .rs .php .rb .html .htm .css .json .xml .yml .yaml .sql .sh .ps1 .psm1 .bat .cmd .obj .pch .ipch .ilk .class .map",
            ".sys .log .tmp .etl .evtx .dat .db .sqlite .ldf .mdf .bak .pf .cat .manifest .mum .regtrans-ms .blf .edb .chk .dmp .mdmp .vhdmp .bin .cache"
        };

        static readonly Dictionary<string, int> map = BuildMap();

        static Dictionary<string, int> BuildMap()
        {
            var m = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Extensions.Length; i++)
                foreach (var ext in Extensions[i].Split(' '))
                    if (!m.ContainsKey(ext)) m.Add(ext, i);
            return m;
        }

        public static int Of(string fileName)
        {
            int c;
            return map.TryGetValue(Scanner.ExtOf(fileName), out c) ? c : Other;
        }
    }

    /// <summary>Шкала кольорів за віком (від дати зміни до сьогодні): зелений — нове, далі жовтий, помаранчевий, червоний, фіолетовий — дуже старе.</summary>
    static class AgeScale
    {
        static readonly double[] Days = { 0, 30, 182, 365, 1095, 3650 };
        static readonly Color[] Stops =
        {
            Color.FromArgb(46, 160, 67), Color.FromArgb(139, 195, 74), Color.FromArgb(251, 192, 45),
            Color.FromArgb(245, 124, 0), Color.FromArgb(211, 47, 47), Color.FromArgb(106, 27, 154)
        };
        public static readonly string[] Labels = { "сьогодні", "1 міс.", "6 міс.", "1 рік", "3 роки", "10+ років" };

        public static Color StopColor(int i) { return Stops[i]; }

        public static Color For(DateTime modified, DateTime now)
        {
            double days = Math.Max(0, (now - modified).TotalDays);
            for (int i = 1; i < Days.Length; i++)
            {
                if (days > Days[i]) continue;
                double t = (days - Days[i - 1]) / (Days[i] - Days[i - 1]);
                var a = Stops[i - 1]; var b = Stops[i];
                return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
            }
            return Stops[Stops.Length - 1];
        }
    }

    /// <summary>Легенда карти: кольорові квадратики з підписами, переноситься на кілька рядків за шириною.</summary>
    sealed class ColorLegend : Control
    {
        List<KeyValuePair<string, Color>> items = new List<KeyValuePair<string, Color>>();
        string note = "";

        public ColorLegend()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        public void SetItems(IEnumerable<KeyValuePair<string, Color>> legendItems, string legendNote)
        {
            items = legendItems.ToList();
            note = legendNote ?? "";
            UpdateHeight();
            Invalidate();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateHeight(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); UpdateHeight(); Invalidate(); }

        int Pad { get { return Font.Height / 3; } }

        /// <summary>Розкладає елементи по рядках; draw = null — лише рахує висоту.</summary>
        int Arrange(Graphics draw)
        {
            int lineH = Font.Height + Pad, sw = Font.Height - Pad, x = Pad, y = Pad / 2, width = Math.Max(Width, 50);
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter;
            foreach (var it in items)
            {
                int w = sw + Pad + TextRenderer.MeasureText(it.Key, Font, Size.Empty, flags).Width + Pad * 2;
                if (x > Pad && x + w > width) { x = Pad; y += lineH; }
                if (draw != null)
                {
                    var box = new Rectangle(x, y + (lineH - sw) / 2, sw, sw);
                    using (var b = new SolidBrush(it.Value)) draw.FillRectangle(b, box);
                    using (var pen = new Pen(Theme.P.Muted)) draw.DrawRectangle(pen, box);
                    TextRenderer.DrawText(draw, it.Key, Font, new Rectangle(x + sw + Pad, y, w, lineH), ForeColor, flags);
                }
                x += w;
            }
            if (note.Length > 0)
            {
                int w = TextRenderer.MeasureText(note, Font, Size.Empty, flags).Width + Pad;
                if (x > Pad && x + w > width) { x = Pad; y += lineH; }
                if (draw != null)
                    TextRenderer.DrawText(draw, note, Font, new Rectangle(x, y, width - x, lineH), Theme.P.Muted, flags | TextFormatFlags.EndEllipsis);
            }
            return y + lineH + Pad / 2;
        }

        void UpdateHeight()
        {
            int h = Arrange(null);
            if (Height != h) Height = h;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            Arrange(e.Graphics);
        }
    }

    sealed class Treemap : Control
    {
        struct Tile { public RectangleF Rect; public Node Node; }

        /// <summary>Колір вузлів, для яких колір за типом чи віком невідомий (групи дрібних файлів, папки без дат).</summary>
        public static readonly Color Neutral = Color.FromArgb(128, 128, 134);

        static readonly Color[] Palette =
        {
            Color.FromArgb(66, 133, 244), Color.FromArgb(219, 68, 55), Color.FromArgb(244, 180, 0),
            Color.FromArgb(15, 157, 88), Color.FromArgb(171, 71, 188), Color.FromArgb(0, 172, 193),
            Color.FromArgb(255, 112, 67), Color.FromArgb(158, 157, 36), Color.FromArgb(92, 107, 192),
            Color.FromArgb(240, 98, 146), Color.FromArgb(0, 137, 123), Color.FromArgb(141, 110, 99)
        };

        const int MaxNestLevel = 3;

        readonly List<Tile> tiles = new List<Tile>();
        // Переважна категорія файлів у папці (-1 — невідомо); рахується обходом піддерева лише для намальованих папок
        readonly Dictionary<Node, int> dominantType = new Dictionary<Node, int>();
        Bitmap cache;
        Node root, selected, hot;
        TreemapColorMode colorMode;
        DateTime now = DateTime.Now;

        public event Action<Node> NodeClicked, NodeDoubleClicked, NodeHover;

        public Treemap()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.P.MapBack;
        }

        public Node Root { get { return root; } set { root = value; selected = null; hot = null; dominantType.Clear(); Rebuild(); } }
        public Node Selected { get { return selected; } set { selected = value; Invalidate(); } }

        public TreemapColorMode ColorMode
        {
            get { return colorMode; }
            set { colorMode = value; dominantType.Clear(); Rebuild(); }
        }

        /// <summary>Колір вузла в режимах «за типом» і «за віком».</summary>
        Color ModeColor(Node n)
        {
            if (colorMode == TreemapColorMode.Age)
                return n.Modified == DateTime.MinValue ? Neutral : AgeScale.For(n.Modified, now);
            if (n.IsGroup) return Neutral;
            if (n.Kind == NodeKind.File) return FileTypes.Colors[FileTypes.Of(n.Name)];
            int t = DominantType(n);
            return t < 0 ? Neutral : FileTypes.Colors[t];
        }

        /// <summary>Категорія, файли якої займають у папці найбільше місця. Дрібні файли (без розбивки за типами)
        /// рахуються як невідомі: якщо їх більше, ніж будь-якої категорії, колір нейтральний.</summary>
        int DominantType(Node dir)
        {
            int cached;
            if (dominantType.TryGetValue(dir, out cached)) return cached;
            var sizes = new long[FileTypes.Names.Length + 1];
            int unknown = FileTypes.Names.Length;
            var stack = new Stack<Node>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                if (d.Children == null) { if (d.IsGroup) sizes[unknown] += d.Size; continue; }
                foreach (var c in d.Children)
                {
                    if (c.Kind == NodeKind.File) sizes[FileTypes.Of(c.Name)] += c.Size;
                    else stack.Push(c);
                }
            }
            int best = 0;
            for (int i = 1; i < sizes.Length; i++) if (sizes[i] > sizes[best]) best = i;
            int result = best == unknown || sizes[best] == 0 ? -1 : best;
            dominantType[dir] = result;
            return result;
        }

        /// <summary>Елементи легенди для режиму.</summary>
        public static List<KeyValuePair<string, Color>> LegendFor(TreemapColorMode mode)
        {
            var list = new List<KeyValuePair<string, Color>>();
            if (mode == TreemapColorMode.FileType)
            {
                for (int i = 0; i < FileTypes.Names.Length; i++) list.Add(new KeyValuePair<string, Color>(FileTypes.Names[i], FileTypes.Colors[i]));
                list.Add(new KeyValuePair<string, Color>("дрібні файли", Neutral));
            }
            else if (mode == TreemapColorMode.Age)
            {
                for (int i = 0; i < AgeScale.Labels.Length; i++) list.Add(new KeyValuePair<string, Color>(AgeScale.Labels[i], AgeScale.StopColor(i)));
                list.Add(new KeyValuePair<string, Color>("без дати", Neutral));
            }
            return list;
        }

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
            now = DateTime.Now;
            cache = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
            using (var g = Graphics.FromImage(cache))
            {
                g.Clear(BackColor);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                if (root == null || root.Size <= 0 || root.Children == null || root.Children.Length == 0)
                {
                    TextRenderer.DrawText(g, root == null ? "Оберіть диск або папку для сканування" : "Тут порожньо",
                        Font, new Rectangle(0, 0, Width, Height), Theme.P.MapText,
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
                bool byFolders = colorMode == TreemapColorMode.Folders;
                Color baseColor = !byFolders ? ModeColor(n) : level == 0 ? Palette[i % Palette.Length] : inherited;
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
                    // За папками: файли світліші за папки, дрібні — сіруваті. В інших режимах колір несе зміст, а папки трохи темніші
                    Color c = !byFolders ? (n.IsDir ? Shade(baseColor, -0.12) : baseColor)
                            : n.IsGroup ? Blend(baseColor, Color.Gray, 0.65) : n.IsDir ? baseColor : Shade(baseColor, 0.18);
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
                if (IsReadyFast(d)) yield return d;
        }

        /// <summary>Мережеві диски, які зараз не готові (відключені або сервер мовчить). Для вкладки «Диски».</summary>
        public static IEnumerable<DriveInfo> NotReadyNetwork()
        {
            foreach (var d in DriveInfo.GetDrives())
                if (d.DriveType == DriveType.Network && !IsReadyFast(d)) yield return d;
        }

        const int NetworkReadyTimeoutMs = 2000, NetworkReadyCacheMs = 10000;
        static readonly Dictionary<string, KeyValuePair<long, bool>> readyCache = new Dictionary<string, KeyValuePair<long, bool>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>IsReady без зависання: для мережевого диска запит іде у фоні й чекає не більше 2 с (сервер, що замовк
        /// під час сеансу, інакше блокує вікно на десятки секунд). Відповідь «не готовий» запам'ятовується на 10 с,
        /// щоб два проходи по списку дисків не чекали двічі (готовий диск кеш не потребує — запит швидкий).</summary>
        public static bool IsReadyFast(DriveInfo d)
        {
            if (d.DriveType != DriveType.Network)
            {
                try { return d.IsReady; } catch { return false; }
            }
            if (IsUnresponsive(d.Name)) return false;
            bool ready = false;
            var probe = System.Threading.Tasks.Task.Factory.StartNew(() => { try { return d.IsReady; } catch { return false; } });
            try { ready = probe.Wait(NetworkReadyTimeoutMs) && probe.Result; } catch { ready = false; }
            if (ready) ForgetUnresponsive(d.Name); else MarkUnresponsive(d.Name);
            return ready;
        }

        static bool IsUnresponsive(string key)
        {
            lock (readyCache)
            {
                KeyValuePair<long, bool> hit;
                return readyCache.TryGetValue(key, out hit) && Environment.TickCount - hit.Key < NetworkReadyCacheMs;
            }
        }

        static void MarkUnresponsive(string key) { lock (readyCache) readyCache[key] = new KeyValuePair<long, bool>(Environment.TickCount, false); }
        static void ForgetUnresponsive(string key) { lock (readyCache) readyCache.Remove(key); }

        /// <summary>Властивості диска, прочитані безпечно (див. ReadFacts).</summary>
        public sealed class DriveFacts
        {
            public bool Ok;                       // false — диск не відповів вчасно або властивості недоступні
            public string Label = "", Format = "";
            public long Total, Free;
            public Icon Icon;                     // лише коли просили; для мережевих дисків теж читається у фоні
            public long Used { get { return Total - Free; } }
            public double Fill { get { return Ok && Total > 0 ? (double)Used / Total : 0; } }
        }

        /// <summary>Мітка, ФС, обсяг, вільне місце (і значок) диска. Для мережевого диска читається у фоні й чекає не більше 2 с:
        /// кожне з цих звернень іде на сервер, а сервер, що замовк, блокує його на ~20 с — разом із вікном, якщо це UI-потік.
        /// Для диска, що не відповів, Ok = false, і наступні 10 с його не питають знову. Для решти дисків читає одразу.</summary>
        public static DriveFacts ReadFacts(DriveInfo d, bool withIcon)
        {
            if (d.DriveType != DriveType.Network) return ReadFactsNow(d, withIcon);
            if (IsUnresponsive(d.Name)) return new DriveFacts();
            DriveFacts f = null;
            var task = System.Threading.Tasks.Task.Factory.StartNew(() => ReadFactsNow(d, withIcon));
            try { if (task.Wait(NetworkReadyTimeoutMs)) f = task.Result; } catch { f = null; }
            if (f == null || !f.Ok) { MarkUnresponsive(d.Name); return new DriveFacts(); }
            return f;
        }

        static DriveFacts ReadFactsNow(DriveInfo d, bool withIcon)
        {
            var f = new DriveFacts();
            try
            {
                f.Label = d.VolumeLabel; f.Format = d.DriveFormat; f.Total = d.TotalSize; f.Free = d.TotalFreeSpace;
                if (withIcon) f.Icon = Native.GetIcon(d.Name, 0, Native.SHGFI_SMALLICON);
                f.Ok = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return f;
        }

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

    // ───────────────────────────── Носій і фрагментація ─────────────────────────────

    enum MediaKind { Unknown, Hdd, Ssd, NvmeSsd, Virtual }

    /// <summary>Фізичний носій під томом. Визначається без прав адміністратора.</summary>
    sealed class MediaInfo
    {
        public MediaKind Kind;
        public bool Raid, Usb;
        public string Model = "";

        public bool IsSolidState { get { return Kind == MediaKind.Ssd || Kind == MediaKind.NvmeSsd; } }

        /// <summary>Фізичний локальний носій, з яким працює оптимізатор Windows (не мережевий, не віртуальний, тип відомий).</summary>
        public bool IsPhysical { get { return Kind != MediaKind.Unknown && Kind != MediaKind.Virtual; } }

        /// <summary>Вибірково дефрагментуємо лише достеменно відомий HDD: якщо тип не визначився,
        /// за ним може ховатися SSD (напр. NVMe за RAID-контролером), а його дефрагментація лише зношує.</summary>
        public bool CanDefragment { get { return Kind == MediaKind.Hdd; } }

        public string Label
        {
            get
            {
                string s;
                switch (Kind)
                {
                    case MediaKind.NvmeSsd: s = "NVMe SSD"; break;
                    case MediaKind.Ssd: s = "SSD"; break;
                    case MediaKind.Hdd: s = "HDD"; break;
                    case MediaKind.Virtual: s = "Віртуальний"; break;
                    default: return "невідомо";
                }
                if (Usb) s = "USB " + s;
                if (Raid) s += " · RAID";
                return s;
            }
        }
    }

    /// <summary>Розміщення частини файлу на диску: VCN (зміщення у файлі) → LCN (кластер тому).</summary>
    struct Extent
    {
        public long Vcn, Lcn, Length;   // Lcn = -1 — віртуальний діапазон (розріджений або стиснений файл)
        public bool IsVirtual { get { return Lcn < 0; } }
    }

    /// <summary>Запити до томів і пристроїв зберігання: тип носія, файлова система, розміщення файлів.</summary>
    static class Storage
    {
        const uint FILE_READ_ATTRIBUTES = 0x80, SYNCHRONIZE = 0x100000, GENERIC_READ = 0x80000000;
        const uint FILE_SHARE_ALL = Native.FILE_SHARE_ALL, OPEN_EXISTING = Native.OPEN_EXISTING,
                   FILE_FLAG_BACKUP_SEMANTICS = Native.FILE_FLAG_BACKUP_SEMANTICS;
        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
        public const uint FSCTL_GET_RETRIEVAL_POINTERS = 0x90073, FSCTL_GET_VOLUME_BITMAP = 0x9006F, FSCTL_MOVE_FILE = 0x90074;
        public const int ERROR_HANDLE_EOF = 38, ERROR_MORE_DATA = 234;

        const int StorageDeviceProperty = 0, StorageDeviceSeekPenaltyProperty = 7;
        const int BusTypeUsb = 7, BusTypeVirtual = 14, BusTypeFileBackedVirtual = 15, BusTypeNvme = 17;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize,
                                                  byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeInformationW(string root, StringBuilder volumeName, int volumeNameSize, out uint serial,
                                                 out uint maxComponent, out uint flags, StringBuilder fsName, int fsNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
                                             out uint freeClusters, out uint totalClusters);

        /// <summary>Пристрій тому («\\?\Volume{guid}», без завершального «\»), на якому лежить path; null — невідомо.</summary>
        public static string VolumeDevice(string path)
        {
            string root = Native.VolumeRoot(path);
            if (root == null) return null;
            var sb = new StringBuilder(64);
            return GetVolumeNameForVolumeMountPointW(root, sb, sb.Capacity) ? sb.ToString().TrimEnd('\\') : null;
        }

        public static string FileSystemName(string path)
        {
            string root = Native.VolumeRoot(path);
            if (root == null) return "";
            var name = new StringBuilder(64); var fs = new StringBuilder(32);
            uint serial, maxComponent, flags;
            return GetVolumeInformationW(root, name, name.Capacity, out serial, out maxComponent, out flags, fs, fs.Capacity)
                ? fs.ToString() : "";
        }

        /// <summary>Розмір кластера і частка вільного місця тому; false — не вдалося дізнатися.</summary>
        public static bool ClusterInfo(string path, out long clusterSize, out double freeShare)
        {
            clusterSize = 0; freeShare = 0;
            string root = Native.VolumeRoot(path);
            uint spc, bps, free, total;
            if (root == null || !GetDiskFreeSpaceW(root, out spc, out bps, out free, out total) || total == 0) return false;
            clusterSize = (long)spc * bps;
            freeShare = (double)free / total;
            return true;
        }

        public static MediaInfo QueryMedia(string path)
        {
            var info = new MediaInfo();
            string device = VolumeDevice(path);
            if (device == null) return info;
            // Доступ 0: властивості пристрою читаються без прав адміністратора
            using (var h = Native.CreateFileW(device, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return info;
                // STORAGE_DEVICE_DESCRIPTOR: VendorIdOffset @12, ProductIdOffset @16, BusType @28
                byte[] d = QueryProperty(h, StorageDeviceProperty, 1024);
                if (d == null) return info;
                int bus = BitConverter.ToInt32(d, 28);
                info.Model = (DescriptorString(d, 12) + " " + DescriptorString(d, 16)).Trim();
                info.Usb = bus == BusTypeUsb;
                // За контролером Intel RST шина завжди «RAID», тож NVMe впізнаємо ще й за ідентифікатором пристрою
                bool nvme = bus == BusTypeNvme || info.Model.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0;
                info.Raid = info.Model.IndexOf("RAID", StringComparison.OrdinalIgnoreCase) >= 0;
                if (bus == BusTypeVirtual || bus == BusTypeFileBackedVirtual) { info.Kind = MediaKind.Virtual; return info; }
                if (nvme) { info.Kind = MediaKind.NvmeSsd; return info; }
                // DEVICE_SEEK_PENALTY_DESCRIPTOR: IncursSeekPenalty @8 — у HDD є час позиціонування головки, у SSD немає
                byte[] seek = QueryProperty(h, StorageDeviceSeekPenaltyProperty, 12);
                if (seek != null) info.Kind = seek[8] != 0 ? MediaKind.Hdd : MediaKind.Ssd;
            }
            return info;
        }

        static byte[] QueryProperty(SafeFileHandle h, int propertyId, int outSize)
        {
            var query = new byte[12];                       // STORAGE_PROPERTY_QUERY, QueryType = PropertyStandardQuery (0)
            BitConverter.GetBytes(propertyId).CopyTo(query, 0);
            var result = new byte[outSize];
            int returned;
            return DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, result, outSize, out returned, IntPtr.Zero)
                ? result : null;
        }

        static string DescriptorString(byte[] d, int offsetField)
        {
            int off = BitConverter.ToInt32(d, offsetField);
            if (off <= 0 || off >= d.Length) return "";
            int end = off;
            while (end < d.Length && d[end] != 0) end++;
            return Encoding.ASCII.GetString(d, off, end - off).Trim();
        }

        // ── Розміщення файлів ──

        /// <summary>Відкриває файл лише для читання атрибутів: цього досить, щоб дізнатися й змінити розміщення.</summary>
        public static SafeFileHandle OpenForLayout(string path)
        {
            return Native.CreateFileW(Native.LongPath(path), FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_ALL, IntPtr.Zero,
                               OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        }

        /// <summary>Відкриває том для читання бітової карти й переміщення кластерів (потрібні права адміністратора).</summary>
        public static SafeFileHandle OpenVolume(string anyPathOnVolume)
        {
            string device = VolumeDevice(anyPathOnVolume);
            if (device == null) throw new IOException("Не вдалося визначити том для " + anyPathOnVolume);
            var h = Native.CreateFileW(device, GENERIC_READ, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            return h;
        }

        /// <summary>Читає розміщення файлу. 0 — гаразд (порожній список: файл цілком у MFT або порожній), інакше код Win32.</summary>
        public static int GetExtents(SafeFileHandle h, List<Extent> extents)
        {
            extents.Clear();
            var input = new byte[8];                        // STARTING_VCN_INPUT_BUFFER
            var output = new byte[64 * 1024];               // RETRIEVAL_POINTERS_BUFFER
            long vcn = 0;
            while (true)
            {
                BitConverter.GetBytes(vcn).CopyTo(input, 0);
                int returned;
                bool ok = DeviceIoControl(h, FSCTL_GET_RETRIEVAL_POINTERS, input, input.Length, output, output.Length, out returned, IntPtr.Zero);
                int err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err == ERROR_HANDLE_EOF) return 0;
                if (!ok && err != ERROR_MORE_DATA) return err;
                // ExtentCount @0, StartingVcn @8, далі пари {NextVcn, Lcn} по 16 байт
                int count = BitConverter.ToInt32(output, 0);
                long prev = BitConverter.ToInt64(output, 8);
                for (int i = 0; i < count; i++)
                {
                    long next = BitConverter.ToInt64(output, 16 + i * 16);
                    long lcn = BitConverter.ToInt64(output, 24 + i * 16);
                    extents.Add(new Extent { Vcn = prev, Lcn = lcn, Length = next - prev });
                    prev = next;
                }
                if (ok) return 0;
                if (count == 0) return ERROR_MORE_DATA;      // захист від нескінченного циклу
                vcn = prev;
            }
        }

        /// <summary>Кількість суцільних шматків на диску (сусідні діапазони, що йдуть впритул, — один шматок).</summary>
        public static int CountFragments(List<Extent> extents)
        {
            int fragments = 0;
            long expectedLcn = long.MinValue;
            foreach (var e in extents)
            {
                if (e.IsVirtual) { expectedLcn = long.MinValue; continue; }
                if (e.Lcn != expectedLcn) fragments++;
                expectedLcn = e.Lcn + e.Length;
            }
            return fragments;
        }

        /// <summary>Фрагментів у файлі: 0 — файл цілком у MFT або порожній; null — не вдалося прочитати.</summary>
        public static int? Fragments(string path)
        {
            using (var h = OpenForLayout(path))
            {
                if (h.IsInvalid) return null;
                var extents = new List<Extent>();
                return GetExtents(h, extents) == 0 ? CountFragments(extents) : (int?)null;
            }
        }

        /// <summary>Обходить усі файли під dir (без junction і точок монтування, тобто в межах тому).</summary>
        public static void WalkFiles(string dir, Action<string> onFile, Func<bool> cancelled)
        {
            var stack = new Stack<string>();
            stack.Push(dir.EndsWith("\\") ? dir : dir + "\\");
            var entries = new List<DirEntry>();
            while (stack.Count > 0 && !cancelled())
            {
                string path = stack.Pop();
                entries.Clear();
                Native.ReadDirectory(path, entries);
                foreach (var e in entries)
                {
                    if ((e.Attributes & Native.ATTR_DIRECTORY) != 0)
                    {
                        if ((e.Attributes & Native.ATTR_REPARSE) == 0) stack.Push(path + e.Name + "\\");
                    }
                    else if ((e.Attributes & Native.ATTR_REPARSE) == 0) onFile(path + e.Name);
                }
            }
        }
    }

    enum DefragOutcome { AlreadyContiguous, Defragmented, Skipped, Failed, Cancelled }

    sealed class DefragResult
    {
        public string Note;
        public int Before, After;
        public DefragOutcome Outcome;
    }

    /// <summary>
    /// Дефрагментація окремих файлів штатним механізмом NTFS (FSCTL_MOVE_FILE), як у Windows Defrag і Sysinternals Contig.
    /// Файлова система сама копіює кластери і перемикає на них файл атомарно, тож дані не можуть зіпсуватися:
    /// у гіршому разі файл просто лишиться де був. Потрібні права адміністратора.
    /// </summary>
    sealed class Defragmenter : IDisposable
    {
        const int MoveChunkClusters = 4096;   // переносимо порціями, щоб можна було зупинити і показати прогрес
        const int MaxPlacementAttempts = 3;
        const int CancelledCode = -1;

        readonly SafeFileHandle volume;
        byte[] bitmap;                        // знімок карти тому: 1 біт на кластер, 1 — зайнятий
        long totalClusters;
        long searchFrom;                      // next-fit: наступний пошук продовжує з місця попереднього розміщення
        // Верхня межа довжини вільної ділянки. Знімок карти лише заповнюється (звільнене переносом не повертаємо),
        // тож після невдалого повного пошуку більших ділянок уже не буде — на майже повному диску це рятує
        // від повторного перебору всієї карти для кожного великого файлу.
        long longestFreeRun = long.MaxValue;

        public Defragmenter(string anyPathOnVolume)
        {
            volume = Storage.OpenVolume(anyPathOnVolume);
            LoadBitmap();
        }

        public void Dispose() { volume.Dispose(); }

        void LoadBitmap()
        {
            var input = new byte[8];                         // STARTING_LCN_INPUT_BUFFER
            var output = new byte[1 << 20];                  // VOLUME_BITMAP_BUFFER: StartingLcn @0, BitmapSize @8, біти з @16
            long lcn = 0;
            while (true)
            {
                BitConverter.GetBytes(lcn).CopyTo(input, 0);
                int returned;
                bool ok = Storage.DeviceIoControl(volume, Storage.FSCTL_GET_VOLUME_BITMAP, input, input.Length, output, output.Length, out returned, IntPtr.Zero);
                int err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err != Storage.ERROR_MORE_DATA) throw new Win32Exception(err);
                long start = BitConverter.ToInt64(output, 0);
                long clustersFromStart = BitConverter.ToInt64(output, 8);
                if (bitmap == null)
                {
                    totalClusters = start + clustersFromStart;
                    bitmap = new byte[(totalClusters + 7) / 8];
                }
                int bytes = Math.Max(0, returned - 16);
                int dest = (int)(start / 8);
                Buffer.BlockCopy(output, 16, bitmap, dest, Math.Min(bytes, bitmap.Length - dest));
                if (ok) return;
                lcn = start + (long)bytes * 8;
            }
        }

        bool IsFree(long lcn) { return (bitmap[lcn >> 3] & (1 << (int)(lcn & 7))) == 0; }

        void MarkUsed(long start, long count)
        {
            for (long c = start; c < start + count; c++) bitmap[c >> 3] |= (byte)(1 << (int)(c & 7));
        }

        /// <summary>Шукає суцільну вільну ділянку з need кластерів: спершу від останнього розміщення до кінця,
        /// потім з початку — до searchFrom + need, щоб не загубити ділянку, яка перетинає точку продовження.</summary>
        bool FindFreeRun(long need, out long start)
        {
            start = -1;
            if (need > longestFreeRun) return false;
            long longest = 0;
            if (FindFreeRun(need, searchFrom, totalClusters, ref longest, out start)) return true;
            if (FindFreeRun(need, 0, Math.Min(totalClusters, searchFrom + need), ref longest, out start)) return true;
            longestFreeRun = longest;
            return false;
        }

        /// <summary>Перша вільна ділянка з need кластерів у [from, to). longest — найдовша вільна ділянка, яку побачили.</summary>
        bool FindFreeRun(long need, long from, long to, ref long longest, out long start)
        {
            start = -1;
            long run = 0, runStart = -1;
            long lcn = from;
            while (lcn < to)
            {
                // Байти карти, повністю зайняті або повністю вільні, обробляємо цілком, решту — по біту
                int step;
                bool free;
                if ((lcn & 7) == 0 && lcn + 8 <= to && (bitmap[lcn >> 3] == 0 || bitmap[lcn >> 3] == 0xFF))
                {
                    step = 8;
                    free = bitmap[lcn >> 3] == 0;
                }
                else
                {
                    step = 1;
                    free = IsFree(lcn);
                }
                if (free)
                {
                    if (run == 0) runStart = lcn;
                    run += step;
                    if (run > longest) longest = run;
                    if (run >= need) { start = runStart; return true; }
                }
                else run = 0;
                lcn += step;
            }
            return false;
        }

        public DefragResult DefragFile(string path, Func<bool> cancelled)
        {
            var r = new DefragResult();
            using (var h = Storage.OpenForLayout(path))
            {
                if (h.IsInvalid) return Fail(r, Marshal.GetLastWin32Error());
                var extents = new List<Extent>();
                int err = Storage.GetExtents(h, extents);
                if (err != 0) return Fail(r, err);
                r.Before = r.After = Storage.CountFragments(extents);
                if (r.Before <= 1) { r.Outcome = DefragOutcome.AlreadyContiguous; return r; }
                if (extents.Any(e => e.IsVirtual))
                {
                    r.Outcome = DefragOutcome.Skipped;
                    r.Note = "стиснений або розріджений файл";
                    return r;
                }

                long clusters = extents.Sum(e => e.Length);
                int lastError = 0;
                for (int attempt = 0; attempt < MaxPlacementAttempts; attempt++)
                {
                    long target;
                    if (!FindFreeRun(clusters, out target))
                    {
                        r.Outcome = DefragOutcome.Skipped;
                        r.Note = "немає суцільного вільного місця на " + Display.Num(clusters) + " кластерів";
                        return r;
                    }
                    // Резервуємо одразу: навіть якщо перенесення не вдасться, ця ділянка, найімовірніше, непридатна
                    MarkUsed(target, clusters);
                    searchFrom = target + clusters;

                    lastError = MoveAll(h, extents, target, cancelled);

                    // Перечитуємо розміщення в окремий список: якщо це не вдасться, старий лишається цілим,
                    // а звіт чесно каже, що результат невідомий (а не «вже суцільний»)
                    var now = new List<Extent>();
                    int readErr = Storage.GetExtents(h, now);
                    if (readErr != 0)
                    {
                        r.Outcome = DefragOutcome.Failed;
                        r.Note = "файл перенесено" + (lastError == 0 ? "" : " частково") +
                                 ", але не вдалося перевірити результат: " + new Win32Exception(readErr).Message;
                        return r;
                    }
                    extents = now;
                    r.After = Storage.CountFragments(extents);

                    if (lastError == 0)
                    {
                        r.Outcome = r.After < r.Before ? DefragOutcome.Defragmented : DefragOutcome.AlreadyContiguous;
                        return r;
                    }
                    if (lastError == CancelledCode) { r.Outcome = DefragOutcome.Cancelled; return r; }
                    // Ділянку встиг зайняти інший процес або її не можна використати (напр. зарезервована зона MFT) — шукаємо іншу
                }
                // Файли, які система тримає відкритими без права переміщення (pagefile.sys, реєстр), NTFS не переносить:
                // це не збій, а очікуване обмеження — показуємо як «пропущено»
                if (lastError == Native.ERROR_ACCESS_DENIED && r.After == r.Before)
                {
                    r.Outcome = DefragOutcome.Skipped;
                    r.Note = "файл зайнятий системою, NTFS не дозволяє його переносити";
                    return r;
                }
                return Fail(r, lastError);
            }
        }

        /// <summary>Переносить файл у ділянку target. Повертає 0, код Win32 або CancelledCode.</summary>
        int MoveAll(SafeFileHandle file, List<Extent> extents, long target, Func<bool> cancelled)
        {
            // MOVE_FILE_DATA: FileHandle @0, StartingVcn @8, StartingLcn @16, ClusterCount @24 — однаково на x86 і x64
            var buf = new byte[32];
            bool added = false;
            try
            {
                file.DangerousAddRef(ref added);
                IntPtr raw = file.DangerousGetHandle();
                byte[] handleBytes = IntPtr.Size == 8 ? BitConverter.GetBytes(raw.ToInt64()) : BitConverter.GetBytes(raw.ToInt32());
                handleBytes.CopyTo(buf, 0);
                foreach (var e in extents.ToArray())
                {
                    for (long done = 0; done < e.Length; done += MoveChunkClusters)
                    {
                        if (cancelled()) return CancelledCode;
                        long vcn = e.Vcn + done;
                        int count = (int)Math.Min(MoveChunkClusters, e.Length - done);
                        BitConverter.GetBytes(vcn).CopyTo(buf, 8);
                        BitConverter.GetBytes(target + vcn).CopyTo(buf, 16);
                        BitConverter.GetBytes(count).CopyTo(buf, 24);
                        int returned;
                        if (!Storage.DeviceIoControl(volume, Storage.FSCTL_MOVE_FILE, buf, buf.Length, null, 0, out returned, IntPtr.Zero))
                            return Marshal.GetLastWin32Error();
                    }
                }
                return 0;
            }
            finally
            {
                if (added) file.DangerousRelease();
            }
        }

        static DefragResult Fail(DefragResult r, int err)
        {
            r.Outcome = DefragOutcome.Failed;
            r.Note = err == Native.ERROR_ACCESS_DENIED ? "файл зайнятий системою або немає доступу" : new Win32Exception(err).Message;
            return r;
        }
    }

    /// <summary>Вікно довгої операції: журнал, прогрес і кнопка «Зупинити». Робота йде у фоновому потоці.</summary>
    sealed class JobDialog : Form
    {
        readonly TextBox log;
        readonly ProgressBar bar;
        readonly Label status;
        readonly Button stopButton;
        volatile bool cancel;
        bool running;

        public bool Cancelled { get { return cancel; } }

        public JobDialog(Form owner, string title)
        {
            Text = title;
            Icon = owner.Icon;
            Font = owner.Font;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(owner.Width * 3 / 5, owner.Height * 3 / 5);
            MinimizeBox = false;
            ShowInTaskbar = false;

            status = new Label { Dock = DockStyle.Top, Height = Font.Height * 2, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            bar = new ProgressBar { Dock = DockStyle.Top, Height = Font.Height, Style = ProgressBarStyle.Marquee };
            log = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = new Font("Consolas", 9f), BackColor = Theme.P.Window
            };
            stopButton = new Button { Text = "Зупинити", AutoSize = true, Anchor = AnchorStyles.Right };
            stopButton.Click += (s, e) => { if (running) RequestCancel(); else Close(); };
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(4) };
            bottom.Controls.Add(stopButton);

            Controls.Add(log);
            Controls.Add(bar);
            Controls.Add(status);
            Controls.Add(bottom);
            Padding = new Padding(8);
            ThemeApply.Attach(this);

            FormClosing += (s, e) => { if (running) { RequestCancel(); e.Cancel = true; } };
        }

        void RequestCancel()
        {
            cancel = true;
            stopButton.Enabled = false;
            stopButton.Text = "Зупиняю…";
        }

        /// <summary>Показує вікно модально і виконує job у фоновому потоці.</summary>
        public void Run(Action<JobDialog> job)
        {
            running = true;
            Shown += (s, e) =>
            {
                var t = new Thread(() =>
                {
                    try { job(this); }
                    catch (Exception ex) { Log("ПОМИЛКА: " + ex.Message); }
                    Ui(() =>
                    {
                        running = false;
                        bar.Style = ProgressBarStyle.Continuous;
                        if (!cancel) bar.Value = bar.Maximum;
                        stopButton.Enabled = true;
                        stopButton.Text = "Закрити";
                    });
                }) { IsBackground = true };
                t.Start();
            };
            ShowDialog();
        }

        void Ui(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        public void Log(string line) { Ui(() => log.AppendText(line + Environment.NewLine)); }

        /// <summary>total ≤ 0 — прогрес невідомий (біжучий індикатор).</summary>
        public void Progress(string text, long done, long total)
        {
            Ui(() =>
            {
                status.Text = text;
                if (total <= 0) { bar.Style = ProgressBarStyle.Marquee; return; }
                bar.Style = ProgressBarStyle.Continuous;
                bar.Maximum = 1000;
                bar.Value = (int)Math.Max(0, Math.Min(1000, done * 1000 / total));
            });
        }
    }

    // ───────────────────────────── Головне вікно ─────────────────────────────

    /// <summary>Головне вікно. Вкладки й дії модулів v1.3 (дублікати, знімки, очищення, стиснення, стан дисків, експорт)
    /// — у файлах Features\MainForm.*.cs.</summary>
    sealed partial class MainForm : Form
    {
        const int TopFilesLimit = 5000;
        const int ShellMaxPath = 259;
        const string IconKeyDir = "<dir>", IconKeyFile = "<file>";

        // Колонки списку папок
        const int ColName = 0, ColSize = 1, ColShare = 2, ColLogical = 3, ColFiles = 4, ColDirs = 5, ColFrags = 6;
        // Колонки списку найбільших файлів
        const int FColName = 0, FColSize = 1, FColFrags = 2, FColModified = 3, FColLocation = 4;

        readonly string startPath;
        readonly float dpiScale;

        ToolStripDropDownButton btnDrive;
        ToolStripButton btnStop, btnRescan, btnUp, btnAdmin;
        Label pathLabel;
        TabControl tabs;
        TabPage tabDrives, tabFolders, tabFiles, tabExt, tabDups, tabChanges, tabCleanup;
        BufferedListView drivesList, folderList, filesList, extList;
        SplitContainer split;
        Treemap treemap;
        ToolStripStatusLabel statusLabel;
        ToolStripProgressBar progress;
        ContextMenuStrip ctx;
        ToolStripMenuItem miOpen, miExplorer, miCopy, miDelete, miMove, miGo, miFragAnalyze, miDefrag, miCompress;
        ComboBox treemapMode;
        ColorLegend legend;
        // Фільтри вкладки «Найбільші файли»
        ToolStripTextBox filterName;
        ToolStripComboBox filterExt, filterMinSize, filterAge;
        ToolStripLabel filterCount;
        System.Windows.Forms.Timer filterDebounce;
        static readonly long[] MinSizeChoices = { 1L << 20, 10L << 20, 100L << 20, 1L << 30 };
        static readonly int[] AgeChoiceMonths = { 0, 6, 12, 36 };
        bool loadingGroup;
        ContextMenuStrip drivesCtx;
        ToolStripMenuItem miDriveScan, miDriveAnalyze, miDriveOptimize, miDriveHealth;
        readonly Dictionary<string, MediaInfo> driveMedia = new Dictionary<string, MediaInfo>(StringComparer.OrdinalIgnoreCase);
        // Обсяг/вільне місце дисків, прочитані в LoadDrives: малювання списку бере звідси й не питає систему про диск
        readonly Dictionary<string, Drives.DriveFacts> driveFacts = new Dictionary<string, Drives.DriveFacts>(StringComparer.OrdinalIgnoreCase);
        // Кількість фрагментів рахується ліниво — лише для рядків, які видно, і лише на локальних томах
        readonly Dictionary<Node, int?> fragCache = new Dictionary<Node, int?>();
        bool fragColumnActive;
        ImageList icons;
        readonly Dictionary<string, int> iconIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        System.Windows.Forms.Timer timer;
        Stopwatch stopwatch;

        Scanner scanner;
        bool scanning;
        Node rootNode, current, ctxNode;
        Node[] curItems = Node.None;
        Node[] allTopFiles = Node.None;   // найбільші файли останнього скану (без видалених і переміщених)
        Node[] topFiles = Node.None;      // те, що показано: allTopFiles після фільтрів, відсортоване
        List<ExtRow> extRows = new List<ExtRow>();   // статистика розширень останнього скану (для експорту)
        DateTime scanTime = DateTime.MinValue;       // коли завершилося останнє сканування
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
            MinimumSize = new Size(Dpi(700), Dpi(450));
            RestoreWindowPlacement();

            Icon = LoadAppIcon();

            Theme.SetMode(ParseThemeMode(AppSettings.GetString(ThemeKey, "system")));
            BuildIcons();
            BuildUi();
            LoadDrives();
            ThemeApply.Attach(this);
            Theme.Changed += OnThemeChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
            FormClosed += (s, e) =>
            {
                Theme.Changed -= OnThemeChanged;
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            };

            timer = new System.Windows.Forms.Timer { Interval = 250 };
            timer.Tick += (s, e) => UpdateProgress();

            Load += (s, e) => { split.SplitterDistance = (int)(split.Width * 0.58); };   // щоб усі колонки списку були видні
            Shown += (s, e) =>
            {
                int tab;
                if (int.TryParse(AppSettings.GetString(TabKey, "0"), out tab) && tab >= 0 && tab < tabs.TabCount) tabs.SelectedIndex = tab;
                if (!string.IsNullOrEmpty(this.startPath)) StartScan(this.startPath);
            };
            FormClosing += (s, e) => { if (scanner != null) scanner.Cancel = true; CancelBackgroundTools(); };
            FormClosed += (s, e) => SaveWindowPlacement();
        }

        const string BoundsKey = "Window", MaximizedKey = "Maximized", TabKey = "Tab";

        /// <summary>Розмір і місце вікна з минулого запуску; якщо вони не потрапляють на жоден монітор — вікно по центру,
        /// 1280×800 або 80% робочої області, якщо екран менший.</summary>
        void RestoreWindowPlacement()
        {
            var work = Screen.PrimaryScreen.WorkingArea;
            bool fits = work.Width >= Dpi(1280) && work.Height >= Dpi(800);
            Size = fits ? new Size(Dpi(1280), Dpi(800)) : new Size(work.Width * 8 / 10, work.Height * 8 / 10);
            StartPosition = FormStartPosition.CenterScreen;
            if (AppSettings.GetBool(MaximizedKey, false)) WindowState = FormWindowState.Maximized;   // не залежить від перевірки меж
            string[] p = AppSettings.GetString(BoundsKey, "").Split(',');
            int x, y, w, h;
            if (p.Length != 4 || !int.TryParse(p[0], out x) || !int.TryParse(p[1], out y) || !int.TryParse(p[2], out w) || !int.TryParse(p[3], out h)) return;
            var r = new Rectangle(x, y, w, h);
            if (w < MinimumSize.Width || h < MinimumSize.Height) return;
            // Видимою має бути смуга заголовка хоча б на одному моніторі
            var title = new Rectangle(r.X, r.Y, r.Width, 40);
            if (!Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(title))) return;
            StartPosition = FormStartPosition.Manual;
            // Розмір не більший за екран, на якому вікно опиниться
            var scr = Screen.FromRectangle(r).WorkingArea;
            r.Width = Math.Min(r.Width, scr.Width); r.Height = Math.Min(r.Height, scr.Height);
            Bounds = r;
        }

        void SaveWindowPlacement()
        {
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            AppSettings.SetString(BoundsKey, b.X + "," + b.Y + "," + b.Width + "," + b.Height);
            AppSettings.SetBool(MaximizedKey, WindowState == FormWindowState.Maximized);
            if (tabs != null) AppSettings.SetString(TabKey, tabs.SelectedIndex.ToString());
        }

        const string ThemeKey = "Theme";
        ToolStripDropDownButton btnTheme;

        static ThemeMode ParseThemeMode(string s)
        {
            return string.Equals(s, "dark", StringComparison.OrdinalIgnoreCase) ? ThemeMode.Dark
                 : string.Equals(s, "light", StringComparison.OrdinalIgnoreCase) ? ThemeMode.Light : ThemeMode.System;
        }

        ToolStripDropDownButton BuildThemeButton()
        {
            btnTheme = new ToolStripDropDownButton("Тема") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "Світла, темна або як у Windows" };
            ThemeIcons.Set(btnTheme, ThemeIcons.ThemeGlyph);
            var modes = new[] { Tuple.Create("Як у Windows", ThemeMode.System), Tuple.Create("Світла", ThemeMode.Light), Tuple.Create("Темна", ThemeMode.Dark) };
            foreach (var m in modes)
            {
                var mode = m.Item2;
                btnTheme.DropDownItems.Add(new ToolStripMenuItem(m.Item1, null, (s, e) => ChooseTheme(mode)) { Tag = mode });
            }
            btnTheme.DropDownOpening += (s, e) =>
            {
                foreach (ToolStripMenuItem mi in btnTheme.DropDownItems) mi.Checked = (ThemeMode)mi.Tag == Theme.Mode;
            };
            return btnTheme;
        }

        void ChooseTheme(ThemeMode mode)
        {
            Theme.SetMode(mode);
            AppSettings.SetString(ThemeKey, mode == ThemeMode.Dark ? "dark" : mode == ThemeMode.Light ? "light" : "system");
        }

        /// <summary>Для перевірочного стенду: вмикає тему за назвою без запису в налаштування.</summary>
        void ApplyThemeForTest(string name) { Theme.SetMode(ParseThemeMode(name)); }

        /// <summary>Тема Windows або висока контрастність змінились: «Як у Windows» і режим контрастності оновлюються наживо.</summary>
        void OnSystemPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (e.Category != Microsoft.Win32.UserPreferenceCategory.General && e.Category != Microsoft.Win32.UserPreferenceCategory.Color) return;
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((MethodInvoker)(() => { if (Theme.Mode == ThemeMode.System || Theme.HighContrast != (Theme.P == Palette.HighContrast)) Theme.SetMode(Theme.Mode); }));
        }

        void OnThemeChanged()
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke((MethodInvoker)OnThemeChanged); return; }
            foreach (var lv in new[] { folderList, filesList, drivesList, snapList, diffList, dupList, cleanList })
                if (lv != null) lv.Invalidate();
            if (cleanList != null && cleanItems != null) FillCleanupList();
            if (treemap != null) treemap.Rebuild();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && scanning && scanner != null)
            {
                scanner.Cancel = true;
                return true;
            }
            if (keyData == (Keys.Control | Keys.F) && tabs.SelectedTab == tabFiles)
            {
                filterName.Focus();
                filterName.SelectAll();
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
            return Theme.Role(new Label
            {
                Dock = DockStyle.Bottom, Height = Dpi(26), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(Dpi(8), 0, 0, 0), Text = text
            }, ThemeRole.Muted);
        }

        void BuildUi()
        {
            // Панель інструментів
            ThemeIcons.Px = Dpi(16);
            var ts = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(Dpi(6), Dpi(3), Dpi(6), Dpi(3)),
                Renderer = new ThemedRenderer(), ImageScalingSize = new Size(ThemeIcons.Px, ThemeIcons.Px)
            };
            btnDrive = ThemeIcons.Set(new ToolStripDropDownButton("Сканувати") { ToolTipText = "Сканувати диск, папку або мережевий шар (NAS)" }, ThemeIcons.Search);
            btnDrive.DropDownOpening += (s, e) => FillDriveMenu();
            btnRescan = ThemeIcons.Set(new ToolStripButton("Пересканувати") { Enabled = false }, ThemeIcons.Refresh);
            btnRescan.Click += (s, e) => { if (rootNode != null) StartScan(rootNode.Name); };
            btnStop = ThemeIcons.Set(new ToolStripButton("Стоп") { Enabled = false, ToolTipText = "Зупинити сканування (Esc)" }, ThemeIcons.Stop);
            btnStop.Click += (s, e) => { if (scanner != null) scanner.Cancel = true; };
            btnUp = ThemeIcons.Set(new ToolStripButton("Вгору") { Enabled = false }, ThemeIcons.Up);
            btnUp.Click += (s, e) => GoUp();
            btnAdmin = ThemeIcons.Set(new ToolStripButton("Перезапустити як адміністратор") { Alignment = ToolStripItemAlignment.Right }, ThemeIcons.Shield);
            btnAdmin.ToolTipText = "Без прав адміністратора частина системних папок недоступна і не буде врахована";
            btnAdmin.Click += (s, e) => RestartAsAdmin();
            btnAdmin.Visible = !IsAdmin();
            ToolStripManager.Renderer = new ThemedRenderer();   // одна тема для всіх панелей і меню (і для діалогів)
            ts.Items.AddRange(new ToolStripItem[] { btnDrive, btnRescan, btnStop, new ToolStripSeparator(), btnUp,
                                                    new ToolStripSeparator(), BuildExportButton(), btnAdmin, BuildThemeButton() });

            foreach (ToolStripItem item in ts.Items)
                if (!(item is ToolStripSeparator)) item.Padding = new Padding(Dpi(6), Dpi(3), Dpi(6), Dpi(3));

            pathLabel = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = Dpi(28), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(Dpi(8), 0, Dpi(8), 0), BackColor = Theme.P.Band,
                Font = new Font("Segoe UI Semibold", 9.5f), AutoEllipsis = true,
                Text = "Оберіть диск (вкладка «Диски» — подвійний клік) або папку для аналізу"
            };

            // Статус
            var ss = new StatusStrip { Renderer = new ThemedRenderer() };
            statusLabel = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft, Text = "Готово" };
            progress = new ToolStripProgressBar { Style = ProgressBarStyle.Marquee, Visible = false, Size = new Size(Dpi(150), Dpi(16)) };
            ss.Items.Add(statusLabel);
            ss.Items.Add(progress);

            // Контекстне меню
            ctx = new ContextMenuStrip();
            miGo = new ToolStripMenuItem("Перейти", null, (s, e) => { if (ctxNode != null && ctxNode.IsGroup) OpenGroup(ctxNode); else GoToNode(ctxNode); });
            miOpen = new ToolStripMenuItem("Відкрити", null, (s, e) => OpenNode(ctxNode));
            miExplorer = new ToolStripMenuItem("Показати в Провіднику", null, (s, e) => ShowInExplorer(ctxNode));
            miCopy = new ToolStripMenuItem("Копіювати шлях", null, (s, e) => { if (ctxNode != null) Clipboard.SetText(ctxNode.ShellPath); });
            miDelete = new ToolStripMenuItem("Видалити в кошик…", null, (s, e) => DeleteNode(ctxNode));
            miFragAnalyze = new ToolStripMenuItem("Аналіз фрагментації", null, (s, e) => AnalyzeFragmentation(ctxNode));
            miDefrag = new ToolStripMenuItem("Дефрагментувати…", null, (s, e) => DefragNode(ctxNode));
            miMove = new ToolStripMenuItem("Перемістити на інший диск…", null, (s, e) => MoveNode(ctxNode));
            miCompress = new ToolStripMenuItem("Стиснути (NTFS)…", null, (s, e) => CompressNode(ctxNode));
            ctx.Items.AddRange(new ToolStripItem[] { miGo, miOpen, miExplorer, miCopy, new ToolStripSeparator(),
                                                     miFragAnalyze, miDefrag, miCompress, new ToolStripSeparator(), miMove, miDelete });
            ctx.Opening += OnCtxOpening;

            // Вкладки
            tabs = new ThemedTabControl { Dock = DockStyle.Fill, Padding = new Point(Dpi(12), Dpi(4)) };
            tabDrives = new TabPage("Диски");
            tabFolders = new TabPage("Папки");
            tabFiles = new TabPage("Найбільші файли");
            tabExt = new TabPage("Типи файлів");
            tabDups = new TabPage("Дублікати");
            tabChanges = new TabPage("Зміни");
            tabCleanup = new TabPage("Очищення");
            tabs.TabPages.AddRange(new[] { tabDrives, tabFolders, tabFiles, tabExt, tabDups, tabChanges, tabCleanup });
            tabs.SelectedIndexChanged += (s, e) =>
            {
                if (tabs.SelectedTab == tabCleanup) EnsureCleanupDiscovered();
                else if (tabs.SelectedTab == tabChanges) RefreshSnapshotList();
            };

            BuildDrivesTab();
            BuildFoldersTab();
            BuildFilesTab();
            BuildExtTab();
            BuildDupsTab();
            BuildChangesTab();
            BuildCleanupTab();

            Controls.Add(tabs);
            Controls.Add(pathLabel);
            Controls.Add(ts);
            Controls.Add(ss);
        }

        void BuildDrivesTab()
        {
            drivesList = new BufferedListView { SmallImageList = icons };
            drivesList.Columns.Add("Диск", Dpi(70));
            drivesList.Columns.Add("Мітка", Dpi(100));
            drivesList.Columns.Add("Тип / ФС", Dpi(160));
            drivesList.Columns.Add("Носій", Dpi(90));
            drivesList.Columns.Add("Обсяг", Dpi(80), HorizontalAlignment.Right);
            drivesList.Columns.Add("Зайнято", Dpi(80), HorizontalAlignment.Right);
            drivesList.Columns.Add("Вільно", Dpi(80), HorizontalAlignment.Right);
            var fillColumn = drivesList.Columns.Add("Заповнення", Dpi(150));
            SetupShareBar(drivesList, fillColumn.Index, it =>
            {
                // Лише готове число з LoadDrives: ця функція викликається при кожному перемальовуванні, а читання
                // розміру диска на UI-потоці для мережевого диска може заблокувати вікно на десятки секунд
                var d = it.Tag as DriveInfo;
                Drives.DriveFacts f;
                return d != null && driveFacts.TryGetValue(d.Name, out f) ? f.Fill : 0;
            }, Theme.FillColor);
            drivesList.Columns.Add("Стан", Dpi(100));
            drivesList.Columns.Add("Темп.", Dpi(55), HorizontalAlignment.Right);
            drivesList.Columns.Add("Знос", Dpi(55), HorizontalAlignment.Right);
            drivesList.Columns.Add("Модель", Dpi(220));
            SetupHealthColumn();

            drivesCtx = new ContextMenuStrip();
            miDriveScan = new ToolStripMenuItem("Сканувати", null, (s, e) => ScanSelectedDrive());
            miDriveAnalyze = new ToolStripMenuItem("Аналіз фрагментації (Windows)…", null, (s, e) => RunWindowsOptimizer(SelectedDriveRoot(), true));
            miDriveOptimize = new ToolStripMenuItem("Оптимізувати диск…", null, (s, e) => RunWindowsOptimizer(SelectedDriveRoot(), false));
            miDriveHealth = new ToolStripMenuItem("Стан диска…", null, (s, e) => ShowDriveHealth(SelectedDriveRoot()));
            drivesCtx.Items.AddRange(new ToolStripItem[] { miDriveScan, miDriveHealth, new ToolStripSeparator(), miDriveAnalyze, miDriveOptimize });
            drivesCtx.Opening += (s, e) =>
            {
                string root = SelectedDriveRoot();
                if (root == null) { e.Cancel = true; return; }
                MediaInfo media;
                driveMedia.TryGetValue(root, out media);
                miDriveAnalyze.Enabled = miDriveOptimize.Enabled = media != null && media.IsPhysical;
                miDriveOptimize.Text = media != null && media.IsSolidState ? "Оптимізувати диск (TRIM для SSD)…" : "Оптимізувати диск (дефрагментація)…";
                miDriveHealth.Enabled = HealthQueryable(drivesList.SelectedItems[0].Tag as DriveInfo);
            };
            drivesList.ContextMenuStrip = drivesCtx;
            drivesList.DoubleClick += (s, e) => ScanSelectedDrive();
            drivesList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) ScanSelectedDrive();
                else if (e.KeyCode == Keys.F5) { ClearHealthCache(); LoadDrives(); }
            };
            tabDrives.Controls.Add(drivesList);
            tabDrives.Controls.Add(MakeHint("Подвійний клік по диску — почати сканування.  Правий клік — стан диска (SMART), аналіз фрагментації й оптимізація.  F5 — оновити список."));
        }

        void BuildFoldersTab()
        {
            folderList = new BufferedListView { VirtualMode = true, SmallImageList = icons, ContextMenuStrip = ctx };
            folderList.Columns.Add("Назва", Dpi(220));
            folderList.Columns.Add("На диску", Dpi(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Частка", Dpi(120));
            folderList.Columns.Add("Логічний", Dpi(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Файлів", Dpi(80), HorizontalAlignment.Right);
            folderList.Columns.Add("Папок", Dpi(65), HorizontalAlignment.Right);
            folderList.Columns.Add("Фрагментів", Dpi(80), HorizontalAlignment.Right);
            folderList.RetrieveVirtualItem += (s, e) => e.Item = e.ItemIndex < curItems.Length ? MakeFolderItem(curItems[e.ItemIndex]) : folderList.BlankItem();
            SetupShareBar(folderList, ColShare, it =>
            {
                var n = it.Tag as Node;
                return (n == null || current == null || current.Size <= 0) ? 0 : (double)n.Size / current.Size;
            }, f => Theme.P.Accent);
            folderList.ColumnClick += (s, e) =>
            {
                folderSort.Click(e.Column, e.Column == ColName);
                if (e.Column == ColFrags) PrefetchFragments(curItems);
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
            treemap.NodeDoubleClicked += n => { if (n.IsGroup) OpenGroup(n); else GoToNode(n); };

            // Над картою — вибір розфарбування і легенда
            treemapMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Dpi(160), Location = new Point(Dpi(90), Dpi(3)), Font = Font };
            treemapMode.Items.AddRange(new object[] { "за папками", "за типом файлу", "за віком" });
            treemapMode.SelectedIndex = 0;
            treemapMode.SelectedIndexChanged += (s, e) => SetTreemapColorMode((TreemapColorMode)treemapMode.SelectedIndex);
            var modeLabel = new Label { Text = "Колір карти:", AutoSize = true, Location = new Point(Dpi(6), Dpi(6)), Font = Font };
            treemapMode.Left = modeLabel.Left + modeLabel.PreferredWidth + Dpi(4);
            var modeBar = new Panel { Dock = DockStyle.Top, Height = treemapMode.Height + Dpi(6) };
            modeBar.Controls.Add(modeLabel);
            modeBar.Controls.Add(treemapMode);
            legend = new ColorLegend { Dock = DockStyle.Top };
            SetTreemapColorMode(TreemapColorMode.Folders);

            split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = Dpi(5) };
            split.Panel1.Controls.Add(folderList);
            split.Panel2.Controls.Add(treemap);
            split.Panel2.Controls.Add(legend);
            split.Panel2.Controls.Add(modeBar);
            tabFolders.Controls.Add(split);
        }

        void SetTreemapColorMode(TreemapColorMode mode)
        {
            treemap.ColorMode = mode;
            string note = mode == TreemapColorMode.Folders ? "кожна папка верхнього рівня — свій колір; файли світліші, дрібні файли сіруваті"
                        : mode == TreemapColorMode.FileType ? "папка — за типом, що займає в ній найбільше"
                        : "папка — середній вік, зважений за розміром";
            legend.SetItems(Treemap.LegendFor(mode), note);
        }

        void BuildFilesTab()
        {
            filesList = new BufferedListView { VirtualMode = true, SmallImageList = icons, ContextMenuStrip = ctx };
            filesList.Columns.Add("Файл", Dpi(300));
            filesList.Columns.Add("На диску", Dpi(90), HorizontalAlignment.Right);
            filesList.Columns.Add("Фрагментів", Dpi(80), HorizontalAlignment.Right);
            filesList.Columns.Add("Змінено", Dpi(130));
            filesList.Columns.Add("Розташування", Dpi(600));
            filesList.RetrieveVirtualItem += (s, e) =>
            {
                if (e.ItemIndex >= topFiles.Length) { e.Item = filesList.BlankItem(); return; }
                var n = topFiles[e.ItemIndex];
                var it = new ListViewItem(n.Name, IconFor(n)) { Tag = n };
                it.SubItems.Add(Display.Size(n.Size));
                it.SubItems.Add(FragText(n));
                it.SubItems.Add(n.Modified == DateTime.MinValue ? "" : n.Modified.ToString("yyyy-MM-dd HH:mm"));
                it.SubItems.Add(n.Parent != null ? n.Parent.FullPath : "");
                e.Item = it;
            };
            filesList.ColumnClick += (s, e) =>
            {
                filesSort.Click(e.Column, e.Column == FColName || e.Column == FColLocation);
                if (e.Column == FColFrags) PrefetchFragments(topFiles);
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
                Display.Size(Scanner.BigFileThreshold) + "). Ctrl+F — пошук. Подвійний клік — перейти до файлу в дереві, Delete — у кошик."));
            tabFiles.Controls.Add(BuildFilesFilterBar());
        }

        ToolStrip BuildFilesFilterBar()
        {
            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Padding = new Padding(Dpi(6), Dpi(2), Dpi(6), Dpi(2)) };
            filterName = new ToolStripTextBox { AutoSize = false, Width = Dpi(200), ToolTipText = "Частина імені файлу, без урахування регістру (Ctrl+F)" };
            filterExt = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = Dpi(190), MaxDropDownItems = 25 };
            filterMinSize = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = Dpi(80) };
            filterAge = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = Dpi(90) };
            foreach (var size in MinSizeChoices) filterMinSize.Items.Add(Display.Size(size));
            filterAge.Items.AddRange(new object[] { "усі", "6 міс.", "1 рік", "3 роки" });
            filterMinSize.SelectedIndex = 0;
            filterAge.SelectedIndex = 0;
            FillExtFilter();
            var reset = ThemeIcons.Set(new ToolStripButton("Скинути") { ToolTipText = "Показати всі файли" }, ThemeIcons.Clear);
            reset.Click += (s, e) => ResetFilesFilter();
            filterCount = Theme.Role(new ToolStripLabel { Alignment = ToolStripItemAlignment.Right }, ThemeRole.Muted);

            // Пошук спрацьовує після паузи в наборі, щоб список не перебудовувався на кожну літеру
            filterDebounce = new System.Windows.Forms.Timer { Interval = 300 };
            filterDebounce.Tick += (s, e) => { filterDebounce.Stop(); ApplyFilesFilter(); };
            filterName.TextChanged += (s, e) => { filterDebounce.Stop(); filterDebounce.Start(); };
            filterName.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { filterDebounce.Stop(); ApplyFilesFilter(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Escape) { filterName.Text = ""; e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Down) { filesList.Focus(); e.SuppressKeyPress = true; }
            };
            filterExt.SelectedIndexChanged += (s, e) => ApplyFilesFilter();
            filterMinSize.SelectedIndexChanged += (s, e) => ApplyFilesFilter();
            filterAge.SelectedIndexChanged += (s, e) => ApplyFilesFilter();

            bar.Items.AddRange(new ToolStripItem[]
            {
                new ToolStripLabel("🔍 Ім'я:"), filterName, new ToolStripSeparator(),
                new ToolStripLabel("Тип:"), filterExt, new ToolStripSeparator(),
                new ToolStripLabel("Від:"), filterMinSize, new ToolStripSeparator(),
                new ToolStripLabel("Не змінювалися понад:"), filterAge, new ToolStripSeparator(),
                reset, filterCount
            });
            return bar;
        }

        /// <summary>Пункт списку розширень у фільтрі: Ext = null — усі, "" — без розширення.</summary>
        sealed class ExtChoice
        {
            public string Ext, Label;
            public override string ToString() { return Label; }
        }

        /// <summary>Заповнює фільтр розширень тими, що є серед найбільших файлів (за спаданням сумарного розміру).</summary>
        void FillExtFilter()
        {
            var prev = filterExt.SelectedItem as ExtChoice;
            filterExt.Items.Clear();
            filterExt.Items.Add(new ExtChoice { Ext = null, Label = "усі" });
            int select = 0;
            foreach (var g in allTopFiles.GroupBy(n => Scanner.ExtOf(n.Name)).Select(g => new { Ext = g.Key, Size = g.Sum(n => n.Size), Count = g.Count() })
                                         .OrderByDescending(g => g.Size))
            {
                if (prev != null && prev.Ext == g.Ext) select = filterExt.Items.Count;
                filterExt.Items.Add(new ExtChoice
                {
                    Ext = g.Ext,
                    Label = (g.Ext == "" ? "(без розширення)" : g.Ext) + " — " + Display.Size(g.Size) + ", файлів: " + Display.Num(g.Count)
                });
            }
            filterExt.SelectedIndex = select;
        }

        void ResetFilesFilter()
        {
            filterDebounce.Stop();
            filterName.Text = "";
            filterExt.SelectedIndex = 0;
            filterMinSize.SelectedIndex = 0;
            filterAge.SelectedIndex = 0;
            filterDebounce.Stop();
            ApplyFilesFilter();
        }

        bool FilesFilterActive
        {
            get
            {
                return filterName.Text.Trim().Length > 0 || filterExt.SelectedIndex > 0 || filterMinSize.SelectedIndex > 0 || filterAge.SelectedIndex > 0;
            }
        }

        /// <summary>Відбирає з allTopFiles файли за фільтрами, сортує поточним порядком і показує підсумок.</summary>
        void ApplyFilesFilter()
        {
            if (filterName == null) return;
            string query = filterName.Text.Trim();
            var ext = filterExt.SelectedItem as ExtChoice;
            string extFilter = ext != null ? ext.Ext : null;
            long minSize = MinSizeChoices[Math.Max(0, filterMinSize.SelectedIndex)];
            int months = AgeChoiceMonths[Math.Max(0, filterAge.SelectedIndex)];
            DateTime notAfter = months > 0 ? DateTime.Now.AddMonths(-months) : DateTime.MaxValue;

            var list = new List<Node>();
            foreach (var n in allTopFiles)
            {
                if (n.Size < minSize) continue;
                if (extFilter != null && Scanner.ExtOf(n.Name) != extFilter) continue;
                if (months > 0 && (n.Modified == DateTime.MinValue || n.Modified > notAfter)) continue;
                if (query.Length > 0 && n.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                list.Add(n);
            }
            var selected = SelectedNode(filesList, topFiles);
            var shown = list.ToArray();
            if (filesSort.Column == FColFrags) PrefetchFragments(shown);
            filesSort.Apply(shown, FilesComparer);
            filesList.ReplaceRows(() => topFiles = shown, shown.Length);
            int idx = selected != null ? Array.IndexOf(topFiles, selected) : -1;
            if (idx >= 0) { filesList.SelectedIndices.Add(idx); filesList.EnsureVisible(idx); }

            long shownSize = 0;
            foreach (var n in topFiles) shownSize += n.Size;
            string summary = "показано " + Display.Num(topFiles.Length) + " з " + Display.Num(allTopFiles.Length) + ", " + Display.Size(shownSize);
            filterCount.Text = summary;
            if (FilesFilterActive && !scanning && tabs.SelectedTab == tabFiles) statusLabel.Text = "Найбільші файли: " + summary;
        }

        /// <summary>Прибирає зі списків найбільших файлів вузол n і все, що під ним.</summary>
        void RemoveFromTopFiles(Node n)
        {
            allTopFiles = allTopFiles.Where(f => !f.IsUnder(n)).ToArray();
            ApplyFilesFilter();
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
                          f => Theme.P.Good);
            tabExt.Controls.Add(extList);
            tabExt.Controls.Add(MakeHint("Статистика за весь останній скан; після видалень оновиться при пересканувані."));
        }

        Comparison<Node> FolderComparer(int column)
        {
            switch (column)
            {
                case ColName: return Node.ByName;
                case ColFrags: return ByFragments;
                case ColLogical: return (a, b) => a.Logical.CompareTo(b.Logical);
                case ColFiles: return (a, b) => a.Files.CompareTo(b.Files);
                case ColDirs: return (a, b) => a.Dirs.CompareTo(b.Dirs);
                default: return (a, b) => a.Size.CompareTo(b.Size);
            }
        }

        Comparison<Node> FilesComparer(int column)
        {
            switch (column)
            {
                case FColName: return Node.ByName;
                case FColFrags: return ByFragments;
                case FColModified: return (a, b) => a.Modified.CompareTo(b.Modified);
                case FColLocation:
                    return (a, b) => string.Compare(a.Parent.FullPath, b.Parent.FullPath, StringComparison.CurrentCultureIgnoreCase);
                default: return (a, b) => a.Size.CompareTo(b.Size);
            }
        }

        void SetupShareBar(BufferedListView lv, int barColumn, Func<ListViewItem, double> share, Func<double, Color> color)
        {
            lv.DrawSubItem += (s, e) =>
            {
                if (e.ColumnIndex != barColumn) return;
                e.DrawDefault = false;
                double f = share(e.Item);
                bool sel = e.Item.Selected;
                var b = e.Bounds;
                using (var bg = new SolidBrush(sel ? Theme.P.Selection : Theme.P.Window)) e.Graphics.FillRectangle(bg, b);
                int textWidth = Dpi(48);
                var track = new Rectangle(b.X + Dpi(4), b.Y + Dpi(4), Math.Max(0, b.Width - textWidth - Dpi(8)), Math.Max(2, b.Height - Dpi(8)));
                if (track.Width > 4)
                {
                    using (var tb = new SolidBrush(Theme.P.Track)) e.Graphics.FillRectangle(tb, track);
                    int filled = (int)Math.Round(track.Width * Math.Max(0, Math.Min(1, f)));
                    if (filled > 0) using (var fb = new SolidBrush(color(f))) e.Graphics.FillRectangle(fb, track.X, track.Y, filled, track.Height);
                }
                var textRect = new Rectangle(b.Right - textWidth - Dpi(4), b.Y, textWidth, b.Height);
                TextRenderer.DrawText(e.Graphics, Display.Pct(f), lv.Font, textRect, sel ? Theme.P.SelectionText : Theme.P.WindowText,
                                      TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
        }

        ListViewItem MakeFolderItem(Node n)
        {
            // У назві показуємо лише власні проблеми вузла; «не прочитано всередині» — у рядку стану
            string problem = n.HasOwnProblem ? n.Problem : null;
            string linkNote = problem == null && n.SkippedLinks > 0 ? "посилань пропущено: " + Display.Num(n.SkippedLinks) : null;
            var it = new ListViewItem(problem != null ? n.Name + "   (" + problem + ")" : linkNote != null ? n.Name + "   (" + linkNote + ")" : n.Name, IconFor(n)) { Tag = n };
            if (n.Error != 0) it.ForeColor = Theme.P.Error;
            else if (n.Incomplete) it.ForeColor = Theme.P.Warning;
            else if (n.IsGroup || linkNote != null) it.ForeColor = Theme.P.Muted;
            it.SubItems.Add(Display.Size(n.Size));
            it.SubItems.Add("");
            it.SubItems.Add(Display.Size(n.Logical));
            it.SubItems.Add(n.IsDir || n.IsGroup ? Display.Num(n.Files) : "");
            it.SubItems.Add(n.IsDir ? Display.Num(n.Dirs) : "");
            it.SubItems.Add(FragText(n));
            return it;
        }

        // ─── Фрагментація ───

        /// <summary>Кількість фрагментів файлу з кешу (рахується при першому зверненні); null — папка, група, вимкнено або невідомо.</summary>
        int? CachedFragments(Node n)
        {
            if (!fragColumnActive || n.Kind != NodeKind.File) return null;
            int? f;
            if (!fragCache.TryGetValue(n, out f))
            {
                f = Storage.Fragments(n.FullPath);
                fragCache[n] = f;
            }
            return f;
        }

        string FragText(Node n)
        {
            if (!fragColumnActive || n.Kind != NodeKind.File) return "";
            int? f = CachedFragments(n);
            return f.HasValue ? Display.Num(f.Value) : "?";
        }

        /// <summary>Порівняння за фрагментами для обох списків: папки й невідомі значення — найменші.</summary>
        int ByFragments(Node a, Node b)
        {
            int? fa = CachedFragments(a), fb = CachedFragments(b);
            return (fa ?? -1).CompareTo(fb ?? -1);
        }

        /// <summary>Рахує фрагменти наперед (з курсором очікування), щоб сортування не «замерзало» без пояснення.</summary>
        void PrefetchFragments(IEnumerable<Node> nodes)
        {
            if (!fragColumnActive) return;
            Cursor = Cursors.WaitCursor;
            try { foreach (var n in nodes) CachedFragments(n); }
            finally { Cursor = Cursors.Default; }
        }

        void RefreshFragColumns()
        {
            fragCache.Clear();
            folderList.Invalidate();
            filesList.Invalidate();
        }

        string SelectedDriveRoot()
        {
            if (drivesList.SelectedItems.Count == 0) return null;
            var d = drivesList.SelectedItems[0].Tag as DriveInfo;
            return d == null ? null : d.RootDirectory.FullName;
        }

        bool EnsureAdmin(string action)
        {
            if (IsAdmin()) return true;
            if (MessageBox.Show(this, action + " потребує прав адміністратора.\n\nПерезапустити програму як адміністратор?", Text,
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                RestartAsAdmin();
            return false;
        }

        /// <summary>Вбудований оптимізатор Windows (defrag.exe) в окремому вікні консолі з підвищеними правами:
        /// на HDD він дефрагментує, на SSD виконує TRIM. Окреме вікно — бо перехоплений вивід defrag губить українські літери.</summary>
        void RunWindowsOptimizer(string root, bool analyzeOnly)
        {
            if (root == null) return;
            MediaInfo media;
            if (!driveMedia.TryGetValue(root, out media)) media = Storage.QueryMedia(root);
            string drive = root.TrimEnd('\\');
            string what;
            if (analyzeOnly)
                what = "Windows проаналізує фрагментацію диска " + drive + " (" + media.Label + ") і покаже звіт.";
            else if (media.IsSolidState)
                what = "Диск " + drive + " — " + media.Label + ". Windows виконає для нього TRIM (повідомить SSD, які блоки вільні), " +
                       "а не дефрагментацію: SSD вона не пришвидшує, а лише зайво зношує.";
            else
                what = "Windows дефрагментує й оптимізує диск " + drive + " (" + media.Label + "). " +
                       "Це може тривати від хвилин до кількох годин; комп'ютером тим часом можна користуватися." +
                       LowFreeSpaceNote(root, "Windows радить мати хоча б 15% вільного місця, інакше дефрагментація буде неповною");
            if (MessageBox.Show(this, what + "\n\nВідкриється окреме вікно з прогресом (Windows попросить підтвердити права адміністратора). " +
                                      "Зупинити — Ctrl+C у тому вікні.\n\nПродовжити?",
                                analyzeOnly ? "Аналіз фрагментації" : "Оптимізація диска", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            string sysDir = IntPtr.Size == 4 && Environment.Is64BitOperatingSystem ? "Sysnative" : "System32";
            string defrag = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), sysDir, "defrag.exe");
            string args = drive + (analyzeOnly ? " /A /V" : " /O /U /V");
            var psi = new ProcessStartInfo("cmd.exe", "/k \"\"" + defrag + "\" " + args + "\"") { UseShellExecute = true, Verb = "runas" };
            try { Process.Start(psi); statusLabel.Text = "Запущено оптимізатор Windows: defrag " + args; }
            catch (Win32Exception) { /* користувач відхилив UAC */ }
        }

        void AnalyzeFragmentation(Node n)
        {
            if (n == null || n.IsGroup) return;
            string path = n.FullPath;
            if (!n.IsDir)
            {
                int? f = Storage.Fragments(path);
                fragCache[n] = f;
                folderList.Invalidate(); filesList.Invalidate();
                MessageBox.Show(this, path + "\n\n" + (f == null ? "Не вдалося прочитати розміщення файлу (немає доступу або файлова система цього не підтримує)."
                                                       : f.Value <= 1 ? "Файл не фрагментований" + (f.Value == 0 ? " (порожній або зберігається всередині MFT)." : ".")
                                                       : "Файл складається з " + Display.Num(f.Value) + " фрагментів."),
                                "Аналіз фрагментації", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var media = Storage.QueryMedia(path);
            new JobDialog(this, "Аналіз фрагментації — " + path).Run(job =>
            {
                job.Log("Папка: " + path);
                job.Log("Носій: " + media.Label + (media.Model.Length > 0 ? " (" + media.Model + ")" : ""));
                if (media.IsSolidState) job.Log("Це SSD: фрагментація на ньому майже не впливає на швидкість, дефрагментація не потрібна.");
                job.Log("");

                var scan = ScanFragmentation(path, true, job);
                long extraFragments = scan.Fragmented.Sum(f => (long)f.Value - 1);
                job.Progress(job.Cancelled ? "Зупинено — результат неповний" : "Готово", 1, 1);
                job.Log("Файлів перевірено: " + Display.Num(scan.Files) + (job.Cancelled ? " (зупинено, результат неповний)" : ""));
                job.Log("Фрагментованих: " + Display.Num(scan.Fragmented.Count) +
                        (scan.Files > 0 ? " (" + Display.Pct((double)scan.Fragmented.Count / scan.Files) + ")" : "") +
                        ", зайвих фрагментів: " + Display.Num(extraFragments));
                if (scan.Unreadable > 0) job.Log("Не вдалося прочитати: " + Display.Num(scan.Unreadable) + " (немає доступу)");
                if (scan.Fragmented.Count > 0)
                {
                    job.Log("");
                    job.Log("Найбільш фрагментовані:");
                    foreach (var worst in scan.Fragmented.OrderByDescending(f => f.Value).Take(30))
                        job.Log(string.Format("{0,8}  {1}", Display.Num(worst.Value), worst.Key));
                }
            });
        }

        sealed class FragmentationScan
        {
            public long Files, Unreadable;
            public readonly List<KeyValuePair<string, int>> Fragmented = new List<KeyValuePair<string, int>>();   // шлях → фрагментів
        }

        /// <summary>Перевіряє файл або всі файли папки і збирає фрагментовані; прогрес показує у вікні job.</summary>
        static FragmentationScan ScanFragmentation(string path, bool isDir, JobDialog job)
        {
            var scan = new FragmentationScan();
            Action<string> check = file =>
            {
                scan.Files++;
                int? fragments = Storage.Fragments(file);
                if (fragments == null) scan.Unreadable++;
                else if (fragments.Value > 1) scan.Fragmented.Add(new KeyValuePair<string, int>(file, fragments.Value));
                if (scan.Files % 250 == 0)
                    job.Progress("Перевірено файлів: " + Display.Num(scan.Files) + ", фрагментованих: " + Display.Num(scan.Fragmented.Count) + "   " + file, 0, 0);
            };
            if (isDir) Storage.WalkFiles(path, check, () => job.Cancelled);
            else check(path);
            return scan;
        }

        void DefragNode(Node n)
        {
            if (n == null || n.IsGroup || scanning) return;
            string path = n.FullPath;
            if (BlockOnNetwork(path, "Дефрагментацію вимкнено")) return;
            string fs = Storage.FileSystemName(path);
            if (!string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Вибіркова дефрагментація працює лише на NTFS, а тут " + (fs.Length > 0 ? fs : "невідома файлова система") + ".",
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var media = Storage.QueryMedia(path);
            if (!media.CanDefragment)
            {
                string why = media.IsSolidState
                    ? "Цей диск — " + media.Label + ". SSD не потребує дефрагментації: швидкість від неї не зростає, а зайві записи зношують накопичувач."
                    : "Не вдалося визначити, що цей диск — HDD (тип носія: " + media.Label + "). За ним може бути SSD, тому вибіркова дефрагментація вимкнена.";
                MessageBox.Show(this, why + "\n\nСкористайтеся вкладкою «Диски» → правий клік → «Оптимізувати диск»: " +
                                      "Windows сама вибере, що потрібно цьому носію — дефрагментацію чи TRIM.",
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!EnsureAdmin("Дефрагментація")) return;

            string notes = LowFreeSpaceNote(path, "для великих файлів може не знайтися суцільного місця");
            if (MessageBox.Show(this, "Дефрагментувати " + (n.IsDir ? "усі файли в папці" : "файл") + "?\n\n" + path + "\n\nНосій: " + media.Label +
                                      "\n\nФайли переносяться штатним механізмом NTFS: вміст не змінюється, а якщо перенести не вдасться — файл лишиться як був. " +
                                      "Зайняті системою файли буде пропущено." + notes,
                                "Дефрагментація", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            new JobDialog(this, "Дефрагментація — " + path).Run(job =>
            {
                // 1. Знаходимо фрагментовані файли
                var scan = ScanFragmentation(path, n.IsDir, job);
                var todo = scan.Fragmented;
                job.Log("Перевірено файлів: " + Display.Num(scan.Files) + ", фрагментованих: " + Display.Num(todo.Count));
                if (job.Cancelled) { job.Log("Зупинено."); job.Progress("Зупинено", 0, 1); return; }
                if (todo.Count == 0) { job.Log("Дефрагментувати нічого."); job.Progress("Готово — фрагментованих файлів немає", 1, 1); return; }

                // 2. Переносимо кожен у суцільну вільну ділянку
                job.Log("Читаю карту вільного місця тому…");
                int defragmented = 0, alreadyContiguous = 0, skipped = 0, failed = 0;
                long fragmentsBefore = 0, fragmentsAfter = 0;
                using (var defragmenter = new Defragmenter(path))
                {
                    for (int i = 0; i < todo.Count && !job.Cancelled; i++)
                    {
                        string file = todo[i].Key;
                        job.Progress("[" + (i + 1) + "/" + todo.Count + "] " + file, i, todo.Count);
                        var result = defragmenter.DefragFile(file, () => job.Cancelled);
                        fragmentsBefore += result.Before; fragmentsAfter += result.After;
                        switch (result.Outcome)
                        {
                            case DefragOutcome.Defragmented:
                                defragmented++;
                                job.Log(string.Format("✓ {0} → {1}  {2}", result.Before, result.After, file));
                                break;
                            case DefragOutcome.AlreadyContiguous: alreadyContiguous++; break;
                            case DefragOutcome.Skipped: skipped++; job.Log("– пропущено (" + result.Note + "): " + file); break;
                            case DefragOutcome.Failed: failed++; job.Log("✗ " + result.Note + ": " + file); break;
                            case DefragOutcome.Cancelled: job.Log("■ зупинено посеред файлу (" + result.Before + " → " + result.After + "): " + file); break;
                        }
                    }
                }
                job.Log("");
                job.Log((job.Cancelled ? "Зупинено. " : "Готово. ") + "Дефрагментовано: " + defragmented + ", пропущено: " + skipped +
                        ", помилок: " + failed + (alreadyContiguous > 0 ? ", вже суцільні: " + alreadyContiguous : ""));
                job.Log("Фрагментів у цих файлах: було " + Display.Num(fragmentsBefore) + " → стало " + Display.Num(fragmentsAfter));
                job.Progress(job.Cancelled ? "Зупинено" : "Готово", 1, 1);
            });
            RefreshFragColumns();
        }

        /// <summary>Попередження для діалогу, якщо на томі менше 10% вільного місця; інакше порожній рядок.</summary>
        static string LowFreeSpaceNote(string path, string consequence)
        {
            long clusterSize; double freeShare;
            if (!Storage.ClusterInfo(path, out clusterSize, out freeShare) || freeShare >= 0.1) return "";
            return "\n\n⚠ Вільно лише " + Display.Pct(freeShare) + " тому — " + consequence + ".";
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
                    // Мережеві диски читаються з таймаутом: сервер, що замовк, інакше «вішає» вікно (див. Drives.ReadFacts)
                    bool haveIcon = iconIndex.ContainsKey(root);
                    var facts = Drives.ReadFacts(d, !haveIcon);
                    driveFacts[d.Name] = facts;
                    if (!facts.Ok) continue;   // не відповів: рядок додасть AddDisconnectedNetworkDrives
                    int ic = haveIcon ? iconIndex[root] : AddIcon(root, facts.Icon);
                    var it = new ListViewItem(root, ic) { Tag = d };
                    it.SubItems.Add(facts.Label);
                    it.SubItems.Add(Drives.TypeName(d.DriveType) + " / " + facts.Format);
                    // Тип носія питаємо лише в локальних дисків: мережеві не відповідають, а запит до них може зависнути
                    var media = d.DriveType == DriveType.Network || d.DriveType == DriveType.CDRom ? new MediaInfo() : Storage.QueryMedia(root);
                    driveMedia[root] = media;
                    it.SubItems.Add(d.DriveType == DriveType.Network ? "NAS / мережа" : media.Label);
                    it.SubItems.Add(Display.Size(facts.Total));
                    it.SubItems.Add(Display.Size(facts.Used));
                    it.SubItems.Add(Display.Size(facts.Free));
                    it.SubItems.Add("");
                    it.SubItems.Add(""); it.SubItems.Add(""); it.SubItems.Add("");   // стан, температура, знос — заповнюються асинхронно
                    it.SubItems.Add(d.DriveType == DriveType.Network ? (NetworkPaths.MappedUnc(root) ?? "") : media.Model);
                    drivesList.Items.Add(it);
                }
                catch { }
            }
            AddDisconnectedNetworkDrives();
            drivesList.EndUpdate();
            FillDriveMenu();
            FillHealthColumns();
            StartNetworkPings();
        }

        void FillDriveMenu()
        {
            btnDrive.DropDownItems.Clear();
            foreach (var d in Drives.Ready())
            {
                try
                {
                    string root = d.RootDirectory.FullName;
                    var facts = Drives.ReadFacts(d, false);
                    if (!facts.Ok) continue;
                    string text = root + "  " + (string.IsNullOrEmpty(facts.Label) ? "" : facts.Label + "  ") +
                                  "— вільно " + Display.Size(facts.Free) + " з " + Display.Size(facts.Total);
                    var mi = new ToolStripMenuItem(text);
                    mi.Click += (s, e) => StartScan(root);
                    btnDrive.DropDownItems.Add(mi);
                }
                catch { }
            }
            if (btnDrive.DropDownItems.Count == 0) btnDrive.DropDownItems.Add(new ToolStripMenuItem("(дисків не знайдено)") { Enabled = false });

            // Папка і мережа — той самий вхід «Сканувати», що й диски
            btnDrive.DropDownItems.Add(new ToolStripSeparator());
            btnDrive.DropDownItems.Add(new ToolStripMenuItem("Папка…", null, (s, e) => ChooseFolder()));
            btnDrive.DropDownItems.Add(new ToolStripMenuItem("Мережевий шлях (NAS)…", null, (s, e) => ChooseNetworkPath())
                { ToolTipText = "Сканувати шар SMB (\\\\сервер\\шар) — лише читання" });
            foreach (string recent in NetworkPaths.LoadHistory().Take(5))
            {
                string path = recent;
                btnDrive.DropDownItems.Add(new ToolStripMenuItem("    " + path, null, (s, e) => StartScan(path)));
            }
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
            // Перевірку мережевого шляху робимо у фоні: недоступний сервер може відповідати десятки секунд
            bool remotePath = Native.IsRemotePath(path);
            if (!remotePath && !Directory.Exists(path))
            {
                MessageBox.Show(this, "Папку не знайдено:\n" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (remotePath && !ConfirmRecentRemoteRescan(path)) return;

            scanning = true;
            scanner = new Scanner();
            var sc = scanner;
            SetScanningUi(true);
            pathLabel.Text = (remotePath ? "Підключення до мережевого шляху, потім сканування: " : "Сканування: ") + path;
            stopwatch = Stopwatch.StartNew();
            timer.Start();

            var t = new Thread(() =>
            {
                Node root = null; Exception err = null;
                try
                {
                    if (remotePath && !Directory.Exists(path))
                        throw new IOException(NetworkPaths.DescribeOpenFailure(path));
                    root = ScanTree(sc, path);
                }
                catch (Exception ex) { err = ex; }
                try { BeginInvoke((MethodInvoker)delegate { ScanDone(sc, root, err); }); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        /// <summary>Будує дерево для path; виконується у фоновому потоці сканування.
        /// Єдине місце вибору способу сканування: сюди підключається швидке читання MFT.</summary>
        static Node ScanTree(Scanner sc, string path)
        {
            // Цілий том NTFS з правами адміністратора — читаємо MFT напряму (у рази швидше).
            // Інакше (не NTFS, не корінь тому, немає прав) або якщо читання MFT не вдалося — звичайний обхід.
            string reason;
            if (MftScanner.CanUse(path, out reason))
            {
                try
                {
                    Node root = MftScanner.Scan(path, sc, () => sc.Cancel, s => sc.Current = s);
                    sc.Method = "швидке читання MFT";
                    return root;
                }
                catch (Exception ex)
                {
                    sc.ResetCounters();
                    sc.Method = "звичайний обхід (MFT не прочитано: " + ex.Message + ")";
                }
            }
            return sc.Scan(path);
        }

        void SetScanningUi(bool on)
        {
            btnDrive.Enabled = !on;
            btnRescan.Enabled = !on && rootNode != null;
            btnStop.Enabled = on;
            progress.Visible = on || dupRunning;
            if (on) progress.Style = ProgressBarStyle.Marquee;
            UpdateExportEnabled();
            UpdateDupsUi();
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

            Node previousRoot = rootNode;
            rootNode = root;
            scanTime = DateTime.Now;
            recycledBytes = 0;
            // Фрагменти рахуємо лише на локальних томах: на мережевих це повільно і зазвичай недоступно
            // і лише на NTFS: віртуальні томи (Google Drive тощо) видаються за локальні, але розміщення файлів не мають
            fragColumnActive = !Native.IsRemotePath(root.Name) && Native.IsOnFixedVolume(root.Name) &&
                               string.Equals(Storage.FileSystemName(root.Name), "NTFS", StringComparison.OrdinalIgnoreCase);
            fragCache.Clear();
            SetScanningUi(false);
            RefreshDriveUsed();

            List<Node> big;
            lock (sc.BigFiles) big = new List<Node>(sc.BigFiles);
            big.Sort(Node.BySizeDesc);
            if (big.Count > TopFilesLimit) big.RemoveRange(TopFilesLimit, big.Count - TopFilesLimit);
            allTopFiles = big.ToArray();
            filesSort.Reset();
            FillExtFilter();
            ApplyFilesFilter();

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
            if (sc.Method != null) parts.Add(sc.Method);
            if (sc.ErrorDirs > 0) parts.Add("не прочитано папок: " + Display.Num(sc.ErrorDirs));
            if (sc.HardlinkDuplicates > 0)
                parts.Add("жорсткі посилання враховано один раз (" + Display.Num(sc.HardlinkDuplicates) + " повторів, " + Display.Size(sc.HardlinkBytes) + ")");
            if (sc.CloudFiles > 0) parts.Add("хмарних файлів: " + Display.Num(sc.CloudFiles));
            if (sc.IsRemote)
            {
                parts.Add("мережевий шар: розмір за даними сервера, лише читання");
                if (sc.SkippedLinks > 0) parts.Add("символічних посилань пропущено: " + Display.Num(sc.SkippedLinks));
                if (sc.NetworkRetriesDone > 0) parts.Add("повторів через збої мережі: " + Display.Num(sc.NetworkRetriesDone));
                if (sc.ErrorDirs > 0 && !sc.Cancel) parts.Insert(1, "ЧАСТКОВЕ СКАНУВАННЯ");
            }
            statusLabel.Text = string.Join("   •   ", parts);
            LoadDrives();
            UpdateExportEnabled();
            OnScanCompleted(previousRoot, !sc.Cancel);
        }

        void RefreshDriveUsed()
        {
            driveUsed = -1;
            if (rootNode == null || rootNode.Name.Length > 3) return; // лише коли скануємо цілий диск
            try
            {
                var facts = Drives.ReadFacts(new DriveInfo(rootNode.Name), false);   // мережевий диск — з таймаутом
                if (facts.Ok) driveUsed = facts.Used;
            }
            catch (ArgumentException) { }
        }

        void FillExtList(Scanner sc)
        {
            var rows = sc.Ext.Select(kv => new ExtRow { Ext = kv.Key, Size = kv.Value.Size, Count = kv.Value.Count }).ToList();
            long total = rows.Sum(r => r.Size);
            foreach (var r in rows) r.Share = total > 0 ? (double)r.Size / total : 0;
            rows.Sort((a, b) => b.Size.CompareTo(a.Size));
            extRows = rows;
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
            var items = (n.Children ?? Node.None).ToArray();
            folderSort.Apply(items, FolderComparer);

            suppressSelect = true;
            folderList.ReplaceRows(() => curItems = items, items.Length);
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
                current.FullPath + (current.IsGroup ? "  ›  " + current.Name : "") + "     " + Display.Size(current.Size) + " на диску",
                "логічно: " + Display.Size(current.Logical),
                "файлів: " + Display.Num(current.Files)
            };
            if (current.IsGroup) parts.Add("Backspace — назад до папки");
            else parts.Add("папок: " + Display.Num(current.Dirs));
            if (current.SkippedLinks > 0) parts.Add("символічних посилань пропущено в цій папці: " + Display.Num(current.SkippedLinks) + " (розмір не рахується)");
            if (current.Problem != null) parts.Add("⚠ " + current.Problem + (current.HasOwnProblem ? " — цифри неповні" : ""));
            if (current == rootNode && !rootNode.Incomplete && driveUsed > 0)
            {
                // Не скановане місце: системні метадані, недоступні папки, тіньові копії, кошик з цього сеансу
                long outside = driveUsed - rootNode.Size - recycledBytes;
                parts.Add("зайнято на диску: " + Display.Size(driveUsed));
                if (recycledBytes > 0) parts.Add("у кошику з цього сеансу: " + Display.Size(recycledBytes));
                parts.Add(outside >= 0
                    ? "поза скануванням: " + Display.Size(outside) + (Native.IsRemotePath(rootNode.Name) ? " (інші шари цього сховища та службові дані NAS)" : " (системні/недоступні файли, тіньові копії)")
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
            else if (n.IsGroup) OpenGroup(n);
            else ShowInExplorer(n);
        }

        /// <summary>Відкриває групу дрібних файлів як папку. Під час сканування файли поштучно не зберігаються,
        /// тож при першому відкритті папку перечитуємо у фоновому потоці й беремо файли, менші за поріг.
        /// Жорсткі посилання тут не відсіюються: такий файл показано з повним розміром.</summary>
        void OpenGroup(Node g)
        {
            if (g == null || !g.IsGroup) return;
            tabs.SelectedTab = tabFolders;
            if (g.Children != null) { ShowNode(g); return; }
            if (loadingGroup) return;
            loadingGroup = true;
            string dir = g.ShellPath;
            Cursor = Cursors.WaitCursor;
            statusLabel.Text = "Читаю список дрібних файлів: " + dir + "…";
            var t = new Thread(() =>
            {
                var entries = new List<DirEntry>();
                int err;
                try { err = Native.ReadDirectory(dir.EndsWith("\\") ? dir : dir + "\\", entries); }
                catch (Exception) { err = -1; }
                var files = new List<Node>();
                string prefix = dir.EndsWith("\\") ? dir : dir + "\\";
                foreach (var e in entries)
                {
                    if ((e.Attributes & Native.ATTR_DIRECTORY) != 0) continue;
                    long size = Native.OnDiskSize(prefix + e.Name, e);
                    if (size >= Scanner.BigFileThreshold) continue;
                    files.Add(new Node { Name = e.Name, Parent = g, Kind = NodeKind.File, Size = size, Logical = e.Logical, Files = 1,
                                         Modified = Scanner.FileTimeToLocal(e.LastWrite) });
                }
                files.Sort(Node.BySizeDesc);
                try { BeginInvoke((MethodInvoker)delegate { GroupLoaded(g, files.ToArray(), err); }); } catch { }
            }) { IsBackground = true };
            t.Start();
        }

        void GroupLoaded(Node g, Node[] files, int err)
        {
            loadingGroup = false;
            Cursor = Cursors.Default;
            // За час читання дерево могли пересканувати або групу — видалити разом із папкою
            if (rootNode == null || !g.IsUnder(rootNode) || !g.Parent.Children.Contains(g)) return;
            lock (treeLock) { if (g.Children == null) g.Children = files; }
            ShowNode(g);
            long listed = files.Sum(f => f.Size);
            string text = "Дрібних файлів: " + Display.Num(files.Length) + ", " + Display.Size(listed) + " на диску";
            if (err != 0) text += "   •   ⚠ папку прочитано не повністю: " + (err > 0 ? new Win32Exception(err).Message : "невідома помилка");
            else if (files.Length != g.Files || listed != g.Size) text += "   •   під час сканування було " + Display.Num(g.Files) + ", " + Display.Size(g.Size) +
                                                                          " (вміст змінився або є жорсткі посилання)";
            statusLabel.Text = text;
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
            miGo.Visible = src != folderList || ctxNode.IsGroup;
            miGo.Text = ctxNode.IsGroup ? "Показати дрібні файли" : ctxNode.IsDir ? "Перейти в цю папку" : "Перейти до файлу в дереві";
            miOpen.Enabled = !ctxNode.IsGroup;
            miDelete.Enabled = !ctxNode.IsGroup && ctxNode.Parent != null && !scanning;
            miMove.Enabled = miDelete.Enabled;
            miFragAnalyze.Enabled = !ctxNode.IsGroup && !scanning;
            miDefrag.Enabled = !ctxNode.IsGroup && !scanning;
            miCompress.Visible = ctxNode.IsDir;
            miCompress.Enabled = !scanning;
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
            if (BlockOnNetwork(path, "Видалення вимкнено")) return;

            bool recyclable = Drives.HasRecycleBin(path);
            string what = path + "\n\nНа диску: " + Display.Size(n.Size) + (n.IsDir ? "\nФайлів: " + Display.Num(n.Files) : "");
            string question = recyclable
                ? "Перемістити в кошик?\n\n" + what
                : "⚠ На цьому диску немає кошика (мережевий або знімний диск).\nОб'єкт буде видалено НАЗАВЖДИ.\n\n" + what + "\n\nВидалити безповоротно?";
            if (MessageBox.Show(this, question, recyclable ? "Видалення в кошик" : "Безповоротне видалення",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            var r = Recycle(path, recyclable);
            if (!r.Gone)
            {
                if (r.Aborted) { statusLabel.Text = "Видалення скасовано: " + path; return; }
                MessageBox.Show(this, "Не вдалося видалити повністю: " + r.Failure + "\n" + path +
                                      "\n\nЯкщо частину вмісту видалено, натисніть «Пересканувати», щоб оновити цифри.",
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            long size = n.Size;
            RemoveFromTree(n);
            if (r.InRecycleBin) recycledBytes += size;
            statusLabel.Text = r.Outcome + path + " (" + Display.Size(size) + ")";
        }

        /// <summary>Чим закінчилося видалення в кошик одного об'єкта.</summary>
        sealed class RecycleOutcome
        {
            public bool Gone, Aborted, InRecycleBin, Verified;
            public int Rc;

            /// <summary>Чому об'єкт лишився на місці (коли Gone == false і не Aborted).</summary>
            public string Failure
            {
                get { return Rc == 0 ? "Windows повідомила про успіх, але об'єкт лишився на місці" : Native.DescribeShellError(Rc); }
            }

            /// <summary>Початок рядка стану для зниклого об'єкта: що з ним сталося насправді.</summary>
            public string Outcome
            {
                get
                {
                    return InRecycleBin ? (Verified ? "У кошик: " : "Ймовірно, у кошик (не вдалося перевірити): ")
                                        : "Видалено назавжди: ";
                }
            }
        }

        /// <summary>Видаляє файл або папку в кошик (без власного запитання — питати має той, хто викликає)
        /// і з'ясовує, чи об'єкт справді зник і чи потрапив у кошик.</summary>
        RecycleOutcome Recycle(string path, bool recyclable)
        {
            // Кошик питаємо за батьківською папкою: вона існує і до, і після видалення, а том за нею
            // визначається правильно навіть для диска, змонтованого в папку
            string parentDir = Path.GetDirectoryName(path) ?? path;
            long? binBefore = recyclable ? Native.RecycleBinItemCount(parentDir) : null;
            bool aborted;
            int rc = Native.MoveToRecycleBin(Handle, path, out aborted);
            var r = new RecycleOutcome { Aborted = aborted, Rc = rc, Gone = !(File.Exists(path) || Directory.Exists(path)) };
            if (!r.Gone) return r;

            // Чи справді об'єкт у кошику, видно з кількості об'єктів у кошику диска. Оболонка могла видалити
            // назавжди (кошик вимкнено, об'єкт завеликий) — тоді його місце звільнилось і в кошик не рахуємо.
            // Якщо кошик запитати не вдалося, лишається припущення за типом диска — і рядок стану про це каже.
            long? binAfter = binBefore.HasValue ? Native.RecycleBinItemCount(parentDir) : null;
            r.Verified = binBefore.HasValue && binAfter.HasValue;
            r.InRecycleBin = r.Verified ? binAfter.Value > binBefore.Value : recyclable;
            return r;
        }

        /// <summary>Вузол дерева останнього скану за повним шляхом (папка, файл від 1 МБ або файл
        /// з уже розгорнутої групи дрібних файлів); null — у дереві такого вузла немає.</summary>
        Node FindNode(string path)
        {
            if (rootNode == null || string.IsNullOrEmpty(path)) return null;
            string root = rootNode.Name.TrimEnd('\\'), p = path.TrimEnd('\\');
            if (string.Equals(p, root, StringComparison.OrdinalIgnoreCase)) return rootNode;
            if (!p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return null;
            Node n = rootNode;
            foreach (string part in p.Substring(root.Length + 1).Split('\\'))
            {
                Node next = null;
                foreach (var c in n.Children ?? Node.None)
                    if (!c.IsGroup && string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase)) { next = c; break; }
                if (next == null)
                    foreach (var g in n.Children ?? Node.None)
                    {
                        if (!g.IsGroup || g.Children == null) continue;
                        foreach (var f in g.Children)
                            if (string.Equals(f.Name, part, StringComparison.OrdinalIgnoreCase)) { next = f; break; }
                        if (next != null) break;
                    }
                if (next == null) return null;
                n = next;
            }
            return n;
        }

        /// <summary>Незалежна копія дерева (з Parent) — щоб фонові потоки (знімок, експорт, порівняння) читали
        /// незмінні дані, поки користувач видаляє чи переносить щось у живому дереві. Робиться на потоці інтерфейсу;
        /// без звернень до диска, лише пам'ять.</summary>
        static Node CloneTree(Node n, Node parent)
        {
            var c = new Node
            {
                Name = n.Name, Parent = parent, Kind = n.Kind, Error = n.Error, Incomplete = n.Incomplete, UnreadDirs = n.UnreadDirs,
                Size = n.Size, Logical = n.Logical, Files = n.Files, Dirs = n.Dirs, Modified = n.Modified
            };
            if (n.Children != null)
            {
                var kids = new Node[n.Children.Length];
                for (int i = 0; i < kids.Length; i++) kids[i] = CloneTree(n.Children[i], c);
                c.Children = kids;
            }
            return c;
        }

        /// <summary>Вилучає з дерева і списків вузол, якого вже немає на диску (видалено або переміщено), і оновлює вигляд.
        /// Файл з розгорнутої групи дрібних файлів зменшує підсумки групи; порожня група зникає.</summary>
        void RemoveFromTree(Node n)
        {
            Node group = n.Parent.IsGroup ? n.Parent : null;
            Node show;
            // Замок treeLock: фоновий потік може саме серіалізувати це дерево у знімок
            lock (treeLock)
            {
                if (group != null)
                {
                    // Розмір групи зі сканування не містить повторів жорстких посилань, а перелік — містить:
                    // не віднімаємо більше, ніж є в групі, щоб підсумки предків не стали меншими за правду
                    n.Size = Math.Min(n.Size, Math.Max(0, group.Size));
                    n.Logical = Math.Min(n.Logical, Math.Max(0, group.Logical));
                }
                n.Detach();
                show = current != null && current.IsUnder(n) ? n.Parent : current;
                if (group != null)
                {
                    if (group.Children.Length == 0)
                    {
                        group.Files = Math.Max(0, group.Files);
                        group.Detach();
                        if (show == group) show = group.Parent;
                    }
                    else group.Name = Scanner.SmallFilesGroupName(Math.Max(0, group.Files));
                }
            }
            RefreshDriveUsed();
            RemoveFromTopFiles(n);
            ShowNode(show);
        }

        /// <summary>Переміщує файл або папку на інший том (FO_MOVE оболонки: копіювання + видалення джерела, з прогресом і скасуванням).</summary>
        void MoveNode(Node n)
        {
            if (n == null || n.IsGroup || n.Parent == null || scanning) return;
            string path = n.FullPath;
            if (!ShellCanHandle(path)) return;
            if (BlockOnNetwork(path, "Переміщення вимкнено")) return;

            string target;
            using (var dlg = new FolderBrowserDialog { Description = "Куди перемістити «" + n.Name + "» (" + Display.Size(n.Size) + ")? Оберіть папку на іншому диску.",
                                                       ShowNewFolderButton = true })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                target = dlg.SelectedPath;
            }

            string srcVolume = Native.VolumeRoot(path), dstVolume = Native.VolumeRoot(target);
            if (srcVolume != null && dstVolume != null && string.Equals(srcVolume, dstVolume, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Обрана папка на тому самому диску (" + srcVolume + "), що й «" + n.Name + "».\n\n" +
                                      "Переміщення в межах диска місця не звільняє. Оберіть папку на іншому диску.",
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string dest = Path.Combine(target, n.Name);
            if (dest.Length > ShellMaxPath)
            {
                MessageBox.Show(this, "Шлях призначення задовгий для оболонки Windows (" + dest.Length + " символів, можна до " + ShellMaxPath + "):\n" + dest,
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Записано буде логічний розмір (стиснення й розрідженість на новому місці можуть і не зберегтися)
            long need = Math.Max(n.Logical, n.Size);
            long? free = Native.FreeBytes(target);
            if (free.HasValue && free.Value < need)
            {
                MessageBox.Show(this, "На цільовому диску замало місця.\n\nПотрібно: " + Display.Size(need) + "\nВільно: " + Display.Size(free.Value) +
                                      "\n\n" + target, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string question = "Перемістити " + (n.IsDir ? "папку" : "файл") + "?\n\n" + path + "\n→ " + target +
                              "\n\nНа диску: " + Display.Size(n.Size) + (n.IsDir ? ", файлів: " + Display.Num(n.Files) : "") +
                              "\nНа цільовому диску вільно: " + (free.HasValue ? Display.Size(free.Value) : "невідомо") +
                              (File.Exists(dest) || Directory.Exists(dest) ? "\n\n⚠ У цільовій папці вже є «" + n.Name + "» — Windows спитає, що з ним робити." : "");
            if (MessageBox.Show(this, question, "Переміщення на інший диск", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            bool aborted;
            int rc;
            // Якщо призначення вже існувало, його наявність після операції нічого не доводить (користувач міг вибрати «Пропустити»):
            // тоді порівнюємо вміст джерела до й після
            bool destExisted = File.Exists(dest) || Directory.Exists(dest);
            long entriesBefore = destExisted && n.IsDir ? CountEntries(path) : -1;
            Cursor = Cursors.WaitCursor;
            try { rc = Native.MoveToFolder(Handle, path, target, out aborted); }
            finally { Cursor = Cursors.Default; }
            bool stillExists = File.Exists(path) || Directory.Exists(path);
            bool arrived = File.Exists(dest) || Directory.Exists(dest);
            if (arrived && destExisted && stillExists && n.IsDir)
            {
                long entriesAfter = CountEntries(path);
                if (entriesBefore >= 0 && entriesAfter == entriesBefore) arrived = false;   // з джерела нічого не зникло: нічого не переміщено
            }

            if (!stillExists)
            {
                long size = n.Size;
                RemoveFromTree(n);
                statusLabel.Text = "Переміщено: " + path + " → " + dest + " (" + Display.Size(size) + ")";
                return;
            }

            string reason = aborted ? "операцію скасовано" : rc == 0 ? "Windows повідомила про успіх, але об'єкт лишився на місці" : Native.DescribeShellError(rc);
            if (n.IsDir && arrived)
            {
                // Папку переносять по файлу: частина вже може бути на новому місці, а дерево про це не знає
                statusLabel.Text = "Переміщено частково (" + reason + "): " + path + " → " + dest;
                if (MessageBox.Show(this, "Папку переміщено не повністю: " + reason + ".\n\n" + path + "\n→ " + dest +
                                          "\n\nЧастина вмісту вже на новому місці. Пересканувати, щоб оновити цифри?",
                                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes && rootNode != null)
                    StartScan(rootNode.Name);
                return;
            }
            statusLabel.Text = (aborted ? "Переміщення скасовано: " : "Не вдалося перемістити (" + reason + "): ") + path;
            if (!aborted)
                MessageBox.Show(this, "Не вдалося перемістити: " + reason + "\n" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>Кількість об'єктів у папці з усіма вкладеними; -1 — не вдалося порахувати.</summary>
        static long CountEntries(string dir)
        {
            try
            {
                long c = 0;
                foreach (string s in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)) c++;
                return c;
            }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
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
