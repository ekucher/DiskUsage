// Швидке сканування NTFS-тому читанням MFT напряму (потрібні права адміністратора).
// Дає те саме дерево вузлів і ті самі лічильники, що й Scanner.Scan, але в рази швидше:
// замість тисяч викликів читання папок — послідовне читання таблиці MFT великими блоками.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DiskUsage
{
    static class MftScanner
    {
        const int MaxDepth = 1000;   // як у Scanner: захист від переповнення стеку

        /// <summary>Чи можна сканувати root через MFT: це корінь локального NTFS-тому, а процес має права адміністратора.
        /// Якщо ні — reason пояснює чому.</summary>
        public static bool CanUse(string root, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(root)) { reason = "шлях не вказано"; return false; }
            if (root.Length == 2 && root[1] == ':') root += "\\";   // «C:» без «\» — це поточна папка диска, а мається на увазі корінь
            if (root.StartsWith(@"\\")) { reason = "мережевий шлях: MFT можна прочитати лише з локального тому"; return false; }
            string full;
            try { full = Path.GetFullPath(root); }
            catch { reason = "некоректний шлях"; return false; }
            string vol = Native.VolumeRoot(full);
            if (vol == null) { reason = "не вдалося визначити том"; return false; }
            if (!string.Equals(WithSlash(full), WithSlash(vol), StringComparison.OrdinalIgnoreCase))
            {
                reason = "це папка, а не корінь диска: через MFT сканується лише весь том";
                return false;
            }
            uint type = GetDriveTypeW(vol);
            if (type != DRIVE_FIXED && type != DRIVE_REMOVABLE) { reason = "тип диска не підтримується (потрібен локальний диск)"; return false; }
            string fs = Storage.FileSystemName(vol);
            if (!string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reason = "файлова система " + (fs.Length > 0 ? fs : "невідома") + ", а не NTFS";
                return false;
            }
            if (!IsElevated()) { reason = "потрібні права адміністратора"; return false; }
            try
            {
                using (var h = Storage.OpenVolume(vol))
                {
                    var g = MftVolume.QueryGeometry(h);
                    if (g == null) { reason = "не вдалося прочитати параметри NTFS-тому"; return false; }
                }
            }
            catch (Exception ex) { reason = "не вдалося відкрити том: " + ex.Message; return false; }
            return true;
        }

        /// <summary>Сканує весь том через MFT. Повертає дерево такої самої форми, як Scanner.Scan, і заповнює
        /// ті самі лічильники sink. Можна викликати з фонового потоку; cancelled і sink.Cancel перевіряються
        /// регулярно; progress (може бути null) отримує короткі повідомлення про етап.</summary>
        public static Node Scan(string volumeRoot, Scanner sink, Func<bool> cancelled, Action<string> progress)
        {
            if (sink == null) throw new ArgumentNullException("sink");
            Func<bool> stop = () => sink.Cancel || (cancelled != null && cancelled());
            Action<string> report = s => { sink.Current = s; if (progress != null) progress(s); };

            var root = new Node { Name = volumeRoot, Kind = NodeKind.Dir, Children = Node.None };
            MftVolume vol = MftVolume.Load(volumeRoot, stop, report);
            if (vol == null)
            {
                // Перервано під час читання MFT: дерева ще немає
                root.Incomplete = true;
                Interlocked.Increment(ref sink.DirCount);
                return root;
            }
            report("Побудова дерева папок…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            BuildTree(vol, root, sink, stop);
            MftVolume.LastTimings += string.Format("; дерево {0:0.00} с", sw.Elapsed.TotalSeconds);
            report("");
            return root;
        }

        /// <summary>Будує дерево вузлів під root із уже прочитаної MFT.</summary>
        public static void BuildTree(MftVolume vol, Node root, Scanner sink, Func<bool> stop)
        {
            new TreeBuilder(vol, sink, stop).Build(root);
        }

        /// <summary>Час етапів останнього сканування (для діагностики й рядка стану).</summary>
        public static string LastTimings { get { return MftVolume.LastTimings; } }

        static string WithSlash(string p) { return p.EndsWith("\\") ? p : p + "\\"; }

        static bool IsElevated()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        const uint DRIVE_REMOVABLE = 2, DRIVE_FIXED = 3;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetDriveTypeW(string rootPath);

        // ── Побудова дерева Node з розібраних записів MFT ──

        sealed class TreeBuilder
        {
            readonly MftVolume v;
            readonly Scanner sink;
            readonly Func<bool> stop;
            readonly bool[] seen;                 // запис уже врахований (жорсткі посилання — один раз)
            readonly int[] childStart, childList; // імена, згруповані за батьківською папкою
            readonly Dictionary<string, ExtCounter> ext = new Dictionary<string, ExtCounter>(StringComparer.OrdinalIgnoreCase);
            long fileCount, bytes, cloud, dups, dupBytes; // накопичуються локально, у sink — пачками
            int dirsSinceFlush;

            public TreeBuilder(MftVolume vol, Scanner sink, Func<bool> stop)
            {
                v = vol; this.sink = sink; this.stop = stop;
                seen = new bool[v.RecordCount];
                // Групуємо придатні імена за батьком (сортування підрахунком)
                childStart = new int[v.RecordCount + 1];
                int n = v.NameCount, valid = 0;
                var ok = new bool[n];
                for (int i = 0; i < n; i++)
                {
                    if (!v.IsVisibleName(i)) continue;
                    ok[i] = true; valid++;
                    childStart[v.NameParent[i] + 1]++;
                }
                for (int i = 0; i < v.RecordCount; i++) childStart[i + 1] += childStart[i];
                childList = new int[valid];
                var fill = new int[v.RecordCount];
                for (int i = 0; i < n; i++)
                {
                    if (!ok[i]) continue;
                    int p = v.NameParent[i];
                    childList[childStart[p] + fill[p]++] = i;
                }
            }

            public void Build(Node root)
            {
                seen[MftVolume.RootRecord] = true;
                BuildDir(root, MftVolume.RootRecord, 0);
                Flush();
                foreach (var kv in ext)
                {
                    var st = sink.Ext.GetOrAdd(kv.Key, k => new ExtCounter());
                    Interlocked.Add(ref st.Size, kv.Value.Size);
                    Interlocked.Add(ref st.Count, kv.Value.Count);
                }
            }

            void Flush()
            {
                Interlocked.Add(ref sink.FileCount, fileCount);
                Interlocked.Add(ref sink.Bytes, bytes);
                Interlocked.Add(ref sink.CloudFiles, cloud);
                Interlocked.Add(ref sink.HardlinkDuplicates, dups);
                Interlocked.Add(ref sink.HardlinkBytes, dupBytes);
                fileCount = bytes = cloud = dups = dupBytes = 0;
                dirsSinceFlush = 0;
            }

            // Повторює логіку Scanner.ScanDir
            void BuildDir(Node dir, int rec, int depth)
            {
                Interlocked.Increment(ref sink.DirCount);
                dir.Children = Node.None;
                if (++dirsSinceFlush >= 256) Flush();

                if (depth > MaxDepth)
                {
                    dir.Error = Node.ErrTooDeep;
                    dir.Incomplete = true;
                    dir.UnreadDirs = 1;
                    Interlocked.Increment(ref sink.ErrorDirs);
                    return;
                }

                var subdirs = new List<Node>();
                var subRecs = new List<int>();
                var kids = new List<Node>();
                long filesSize = 0, filesLogical = 0, files = 0, smallSize = 0, smallLogical = 0, smallCount = 0;
                bool incomplete = false;
                long unread = 0;

                for (int ci = childStart[rec], end = childStart[rec + 1]; ci < end; ci++)
                {
                    if (stop()) { incomplete = true; break; }
                    int ni = childList[ci];
                    int r = v.NameRecord[ni];

                    if (v.IsDir(r))
                    {
                        // Junction / symlink / точку монтування не обходимо — як Scanner
                        uint a = v.Attributes[r];
                        if ((a & Native.ATTR_REPARSE) != 0 &&
                            (v.ReparseTag[r] == Native.TAG_MOUNT_POINT || v.ReparseTag[r] == Native.TAG_SYMLINK))
                            continue;
                        if (seen[r]) continue;       // у здоровій ФС не трапляється: у папок немає жорстких посилань
                        seen[r] = true;
                        subdirs.Add(new Node { Name = v.NameString(ni), Parent = dir, Kind = NodeKind.Dir });
                        subRecs.Add(r);
                        continue;
                    }

                    long size = v.Allocated[r], logical = v.Logical[r];
                    if ((v.Attributes[r] & Native.ATTR_CLOUD_ONLY) != 0) cloud++;
                    if (seen[r])
                    {
                        dups++;
                        dupBytes += size;
                        size = 0; logical = 0;
                    }
                    else seen[r] = true;

                    files++;
                    filesSize += size;
                    filesLogical += logical;
                    fileCount++;
                    bytes += size;

                    string e = v.ExtOf(ni);
                    ExtCounter st;
                    if (!ext.TryGetValue(e, out st)) { st = new ExtCounter(); ext.Add(e, st); }
                    st.Size += size;
                    st.Count++;

                    if (size >= Scanner.BigFileThreshold)
                    {
                        DateTime mod;
                        try { mod = DateTime.FromFileTime(v.Modified[r]); } catch { mod = DateTime.MinValue; }
                        var f = new Node { Name = v.NameString(ni), Parent = dir, Kind = NodeKind.File, Size = size, Logical = logical, Files = 1, Modified = mod };
                        kids.Add(f);
                        lock (sink.BigFiles) sink.BigFiles.Add(f);
                    }
                    else
                    {
                        smallSize += size;
                        smallLogical += logical;
                        smallCount++;
                    }
                }

                if (!incomplete)
                {
                    for (int i = 0; i < subdirs.Count; i++)
                    {
                        if (stop()) break;
                        BuildDir(subdirs[i], subRecs[i], depth + 1);
                    }
                }

                long total = filesSize, logicalTotal = filesLogical, fileTotal = files, dirs = subdirs.Count;
                foreach (var d in subdirs)
                {
                    if (d.Children == null) { d.Children = Node.None; d.Incomplete = true; } // не дійшли через «Стоп»
                    if (d.Incomplete) incomplete = true;
                    unread += d.UnreadDirs;
                    total += d.Size; logicalTotal += d.Logical; fileTotal += d.Files; dirs += d.Dirs;
                }
                dir.Size = total; dir.Logical = logicalTotal; dir.Files = fileTotal; dir.Dirs = dirs;
                dir.Incomplete = incomplete;
                dir.UnreadDirs = unread;

                kids.AddRange(subdirs);
                if (smallCount > 0)
                    kids.Add(new Node
                    {
                        Name = "[" + Display.Num(smallCount) + " дрібних файлів < " + Display.Size(Scanner.BigFileThreshold) + "]",
                        Parent = dir, Kind = NodeKind.SmallFilesGroup, Size = smallSize, Logical = smallLogical, Files = smallCount
                    });
                kids.Sort(Node.BySizeDesc);
                dir.Children = kids.ToArray();
            }
        }
    }

    /// <summary>Розібрана таблиця MFT тому: компактні масиви за номером запису й окремо — імена ($FILE_NAME).</summary>
    sealed class MftVolume
    {
        public const int RootRecord = 5;
        const int FirstUserRecord = 24;        // записи 0–23 — службові файли NTFS ($MFT, $Bitmap, $Extend…) і резерв
        const int ChunkBytes = 8 * 1024 * 1024;
        const uint FSCTL_GET_NTFS_VOLUME_DATA = 0x90064;
        const uint GENERIC_READ = 0x80000000, FILE_FLAG_NO_BUFFERING = 0x20000000;
        const uint AttrStandardInfo = 0x10, AttrList = 0x20, AttrFileName = 0x30, AttrData = 0x80, AttrReparse = 0xC0,
                   AttrEaInformation = 0xD0, AttrEa = 0xE0, AttrEnd = 0xFFFFFFFF;
        const ushort FlagCompressed = 0x0001, FlagEncrypted = 0x4000, FlagSparse = 0x8000;
        const byte NamespaceDos = 2;
        // У $STANDARD_INFORMATION цей біт означає «є розширені атрибути (EA)», а не RECALL_ON_OPEN:
        // перелік папки його не показує, тож для файлів з EA прибираємо
        const uint SiAttrHasEa = 0x40000;

        // Біти DataFlags (для діагностики й порівняння зі Scanner)
        public const byte DfResident = 1, DfCompressed = 2, DfSparse = 4, DfEncrypted = 8, DfNamedData = 16, DfHasData = 32, DfHasEa = 64;
        const byte RfInUse = 1, RfDir = 2;

        /// <summary>Час етапів останнього завантаження (для діагностики).</summary>
        public static volatile string LastTimings = "";

        public long ClusterSize, RecordSize, SectorSize;
        public int RecordCount;

        // За номером запису (атрибути з записів-розширень зведені до базового запису)
        public byte[] RecFlags;
        public ushort[] Sequence;
        public uint[] Attributes;     // FileAttributes із $STANDARD_INFORMATION
        public uint[] ReparseTag;
        public long[] Modified;       // FILETIME останнього запису
        public long[] Allocated;      // місце на диску неіменованого $DATA (як AllocationSize у переліку папки)
        public long[] Logical;
        public byte[] DataFlags;
        long[] WofAllocated;          // місце потоку WofCompressedData (лише на час завантаження)

        static readonly string WofStreamName = "WofCompressedData";

        static bool IsWofStreamName(byte[] b, int pos, int len)
        {
            if (len != WofStreamName.Length) return false;
            for (int i = 0; i < len; i++)
                if ((char)(b[pos + 2 * i] | (b[pos + 2 * i + 1] << 8)) != WofStreamName[i]) return false;
            return true;
        }

        // Імена: по одному на кожне жорстке посилання (DOS-імена 8.3 пропущено)
        public int NameCount;
        public int[] NameRecord, NameParent, NameOffset;
        public ushort[] NameParentSeq;
        public byte[] NameLength;
        public char[] NamePool;
        int poolUsed;

        readonly List<Run> mftRuns = new List<Run>();
        readonly List<KeyValuePair<int, long>> pendingReparse = new List<KeyValuePair<int, long>>(); // запис → LCN даних reparse

        long readTicks, parseTicks;
        readonly object[] flagLocks = CreateLocks(64);   // степінь двійки

        static object[] CreateLocks(int n)
        {
            var a = new object[n];
            for (int i = 0; i < n; i++) a[i] = new object();
            return a;
        }

        struct Run { public long Vcn, Lcn, Length; }

        /// <summary>Імена, знайдені в одному блоці MFT; зливаються в загальний список у порядку блоків.</summary>
        sealed class ChunkNames
        {
            public int Count, CharCount;
            public int[] Rec = new int[4096], Parent = new int[4096];
            public ushort[] Seq = new ushort[4096];
            public byte[] Len = new byte[4096];
            public char[] Chars = new char[4096 * 24];
        }

        public sealed class Geometry
        {
            public long BytesPerSector, BytesPerCluster, BytesPerRecord, MftValidDataLength, MftStartLcn;
        }

        public bool IsDir(int rec) { return (RecFlags[rec] & RfDir) != 0; }
        public bool InUse(int rec) { return (RecFlags[rec] & RfInUse) != 0; }

        public string NameString(int ni) { return new string(NamePool, NameOffset[ni], NameLength[ni]); }

        /// <summary>Те саме, що Scanner.ExtOf, але без створення рядка з повним ім'ям.</summary>
        public string ExtOf(int ni)
        {
            int off = NameOffset[ni], len = NameLength[ni];
            int dot = -1;
            for (int i = len - 1; i >= 0; i--) if (NamePool[off + i] == '.') { dot = i; break; }
            if (dot <= 0 || dot == len - 1) return "";
            return new string(NamePool, off + dot, len - dot).ToLowerInvariant();
        }

        /// <summary>Чи видно це ім'я при звичайному переліку папок (і чи воно цілісне).</summary>
        public bool IsVisibleName(int ni)
        {
            int r = NameRecord[ni], p = NameParent[ni];
            if (r < 0 || r >= RecordCount || p < 0 || p >= RecordCount || r == p) return false;
            if (!InUse(r) || !InUse(p) || !IsDir(p)) return false;
            if (Sequence[p] != NameParentSeq[ni]) return false;           // батька вже видалено, запис перевикористано
            if (p == RootRecord && r < FirstUserRecord) return false;     // службові файли в корені ($MFT, $Extend…)
            return true;
        }

        // ── Завантаження ──

        public static Geometry QueryGeometry(SafeFileHandle h)
        {
            var o = new byte[128];
            int returned;
            if (!Storage.DeviceIoControl(h, FSCTL_GET_NTFS_VOLUME_DATA, null, 0, o, o.Length, out returned, IntPtr.Zero) || returned < 96)
                return null;
            var g = new Geometry
            {
                BytesPerSector = BitConverter.ToUInt32(o, 40),
                BytesPerCluster = BitConverter.ToUInt32(o, 44),
                BytesPerRecord = BitConverter.ToUInt32(o, 48),
                MftValidDataLength = BitConverter.ToInt64(o, 56),
                MftStartLcn = BitConverter.ToInt64(o, 64)
            };
            if (g.BytesPerSector == 0 || g.BytesPerCluster == 0 || g.BytesPerRecord < 512) return null;
            return g;
        }

        /// <summary>Читає й розбирає всю MFT тому. null — перервано.</summary>
        public static MftVolume Load(string volumeRoot, Func<bool> stop, Action<string> report)
        {
            string device = Storage.VolumeDevice(volumeRoot);
            if (device == null) throw new IOException("Не вдалося визначити том для " + volumeRoot);
            // Некешоване читання: MFT у кілька ГБ не витісняє з кешу Windows корисні дані
            Func<SafeFileHandle> open = () =>
            {
                var h = Native.CreateFileW(device, GENERIC_READ, Native.FILE_SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING,
                                           FILE_FLAG_NO_BUFFERING, IntPtr.Zero);
                if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                return h;
            };
            Geometry g;
            using (var h = open()) g = QueryGeometry(h);
            if (g == null) throw new IOException("Не вдалося прочитати параметри NTFS-тому " + volumeRoot);
            // SSD/NVMe швидші з кількома одночасними запитами; HDD — з майже послідовним читанням
            MediaKind media = MediaKind.Unknown;
            try { media = Storage.QueryMedia(volumeRoot).Kind; } catch { }
            int readers = media == MediaKind.Hdd ? 2 : 4;
            return LoadCore(open, g, readers, stop, report);
        }

        /// <summary>Читання з будь-якого джерела з відомою геометрією (том або, для перевірки, файл-образ).</summary>
        public static MftVolume LoadCore(Func<SafeFileHandle> open, Geometry g, int readers, Func<bool> stop, Action<string> report)
        {
            var total = System.Diagnostics.Stopwatch.StartNew();
            var v = new MftVolume { ClusterSize = g.BytesPerCluster, RecordSize = g.BytesPerRecord, SectorSize = g.BytesPerSector };
            using (var rd = new VolumeReader(open(), v.SectorSize))
            {
                if (report != null) report("Читання MFT…");
                long mftDataSize = v.ReadMftLayout(rd, g.MftStartLcn);
                long bytes = Math.Min(mftDataSize, g.MftValidDataLength > 0 ? g.MftValidDataLength : mftDataSize);
                long count = bytes / v.RecordSize;
                if (count > int.MaxValue - 1) throw new IOException("Завелика MFT");
                v.Allocate((int)count);
                if (!v.ReadRecords(open, Math.Max(1, readers), stop, report)) return null;
                v.ResolvePendingReparse(rd);
            }
            for (int i = 0; i < v.RecordCount; i++)
            {
                if ((v.DataFlags[i] & DfHasEa) != 0) v.Attributes[i] &= ~SiAttrHasEa;
                // WOF: неіменований $DATA розріджений і майже нічого не займає, а місце на диску — це потік
                // WofCompressedData (саме його розмір повертає GetCompressedFileSizeW, яким користується Scanner)
                if (v.ReparseTag[i] == Native.TAG_WOF && v.WofAllocated[i] > 0) v.Allocated[i] = v.WofAllocated[i];
            }
            v.WofAllocated = null;
            LastTimings = string.Format("MFT: записів {0:#,0}, імен {1:#,0}; усього {2:0.00} с, читання {3:0.00} с і розбір {4:0.00} с (сума {5} потоків)",
                v.RecordCount, v.NameCount, total.Elapsed.TotalSeconds,
                TimeSpan.FromTicks(v.readTicks).TotalSeconds, TimeSpan.FromTicks(v.parseTicks).TotalSeconds, readers);
            return v;
        }

        void Allocate(int n)
        {
            RecordCount = n;
            RecFlags = new byte[n]; Sequence = new ushort[n]; Attributes = new uint[n]; ReparseTag = new uint[n];
            Modified = new long[n]; Allocated = new long[n]; Logical = new long[n]; DataFlags = new byte[n];
            WofAllocated = new long[n];
            int cap = Math.Max(1024, n);
            NameRecord = new int[cap]; NameParent = new int[cap]; NameOffset = new int[cap];
            NameParentSeq = new ushort[cap]; NameLength = new byte[cap];
            NamePool = new char[Math.Max(4096, cap * 24)];
        }

        /// <summary>Читає запис 0 ($MFT) і збирає всі фрагменти MFT. Повертає розмір даних $MFT.</summary>
        long ReadMftLayout(VolumeReader h, long mftStartLcn)
        {
            int readLen = (int)RoundUp(RecordSize, SectorSize);
            var rec = new byte[readLen];
            h.Read(mftStartLcn * ClusterSize, rec, 0, readLen);
            if (!ApplyFixups(rec, 0)) throw new IOException("Пошкоджений запис $MFT");

            long dataSize = -1;
            var extensionRecs = new List<long>();
            CollectMftRuns(rec, 0, ref dataSize, extensionRecs, h);
            if (dataSize < 0 || mftRuns.Count == 0) throw new IOException("Не знайдено розміщення $MFT");

            // Дуже фрагментована MFT: частина її фрагментів описана в записах-розширеннях
            var done = new HashSet<long>();
            bool progress = true;
            while (progress)
            {
                progress = false;
                foreach (long er in extensionRecs.ToArray())
                {
                    if (er == 0 || done.Contains(er)) continue;
                    var buf = new byte[readLen];
                    if (!TryReadStream(h, er * RecordSize, buf, readLen)) continue;   // фрагмент ще невідомий
                    done.Add(er);
                    progress = true;
                    if (!ApplyFixups(buf, 0)) throw new IOException("Пошкоджений запис-розширення $MFT");
                    long ignored = -1;
                    CollectMftRuns(buf, 0, ref ignored, null, h);
                }
            }
            mftRuns.Sort((a, b) => a.Vcn.CompareTo(b.Vcn));
            return dataSize;
        }

        void CollectMftRuns(byte[] b, int off, ref long dataSize, List<long> extensionRecs, VolumeReader h)
        {
            int end = off + Math.Min((int)U32(b, off + 0x18), (int)RecordSize);
            int p = off + U16(b, off + 0x14);
            while (p + 16 <= end)
            {
                uint type = U32(b, p);
                if (type == AttrEnd) break;
                int len = (int)U32(b, p + 4);
                if (len < 16 || p + len > end) break;
                bool nonRes = b[p + 8] != 0;
                int nameLen = b[p + 9];
                if (type == AttrData && nameLen == 0 && nonRes)
                {
                    long startVcn = I64(b, p + 0x10);
                    if (startVcn == 0) dataSize = I64(b, p + 0x30);
                    DecodeRuns(b, p + U16(b, p + 0x20), p + len, startVcn, mftRuns);
                }
                else if (type == AttrList && extensionRecs != null)
                {
                    byte[] list; int lp, lend;
                    if (!nonRes) { list = b; lp = p + U16(b, p + 0x14); lend = lp + (int)U32(b, p + 0x10); }
                    else
                    {
                        // Список атрибутів поза записом: читаємо його кластери
                        var runs = new List<Run>();
                        DecodeRuns(b, p + U16(b, p + 0x20), p + len, 0, runs);
                        long size = I64(b, p + 0x30);
                        list = new byte[RoundUp(size, ClusterSize)];
                        long pos = 0;
                        foreach (var r in runs)
                        {
                            int n = (int)Math.Min(r.Length * ClusterSize, list.Length - pos);
                            if (n <= 0) break;
                            if (r.Lcn >= 0) h.Read(r.Lcn * ClusterSize, list, (int)pos, n);
                            pos += n;
                        }
                        lp = 0; lend = (int)size;
                    }
                    while (lp + 0x1A <= lend)
                    {
                        uint et = U32(list, lp);
                        int elen = U16(list, lp + 4);
                        if (elen < 0x1A) break;
                        if (et == AttrData && list[lp + 6] == 0)
                            extensionRecs.Add(I64(list, lp + 0x10) & 0xFFFFFFFFFFFFL);
                        lp += elen;
                    }
                }
                p += len;
            }
        }

        /// <summary>Кілька потоків (кожен зі своїм дескриптором тому) по черзі беруть блоки MFT, читають і розбирають їх;
        /// імена зливаються в загальний список строго в порядку блоків, тож результат не залежить від потоків.</summary>
        bool ReadRecords(Func<SafeFileHandle> open, int readers, Func<bool> stop, Action<string> report)
        {
            long total = (long)RecordCount * RecordSize;
            int chunk = (int)Math.Max(ChunkBytes, Math.Max(RecordSize, ClusterSize));
            chunk = (int)(chunk / RecordSize * RecordSize);
            int nChunks = (int)((total + chunk - 1) / chunk);
            var results = new ChunkNames[nChunks];
            var mergeLock = new object();
            int next = -1, nextMerge = 0, lastPct = -1;
            Exception error = null;

            ThreadStart work = () =>
            {
                try
                {
                    using (var rd = new VolumeReader(open(), SectorSize))
                    {
                        var buf = new byte[chunk];
                        while (error == null && !stop())
                        {
                            int k = Interlocked.Increment(ref next);
                            if (k >= nChunks) break;
                            long pos = (long)k * chunk;
                            int len = (int)Math.Min(chunk, total - pos);
                            int readLen = (int)Math.Min(chunk, RoundUp(len, Math.Max(ClusterSize, SectorSize)));
                            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            if (!TryReadStream(rd, pos, buf, readLen)) throw new IOException("Не вдалося прочитати MFT на зміщенні " + pos);
                            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                            Interlocked.Add(ref readTicks, ToTicks(t1 - t0));
                            var names = new ChunkNames();
                            ParseChunk(buf, (int)(pos / RecordSize), (int)(len / RecordSize), names);
                            Interlocked.Add(ref parseTicks, ToTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t1));
                            lock (mergeLock)
                            {
                                results[k] = names;
                                while (nextMerge < nChunks && results[nextMerge] != null)
                                {
                                    MergeNames(results[nextMerge]);
                                    results[nextMerge] = null;
                                    nextMerge++;
                                }
                                int pct = (int)((long)nextMerge * 100 / nChunks);
                                if (pct != lastPct && report != null) { lastPct = pct; report("Читання MFT… " + pct + "%"); }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (mergeLock) if (error == null) error = ex;
                }
            };

            var threads = new Thread[readers];
            for (int i = 0; i < readers; i++)
            {
                threads[i] = new Thread(work) { IsBackground = true, Name = "MFT reader " + i };
                threads[i].Start();
            }
            foreach (var t in threads) t.Join();
            if (error != null) throw new IOException("Помилка читання MFT: " + error.Message, error);
            return !stop() && nextMerge == nChunks;
        }

        static long ToTicks(long stopwatchTicks)
        {
            return (long)(stopwatchTicks * (double)TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency);
        }

        void MergeNames(ChunkNames c)
        {
            int need = NameCount + c.Count;
            if (need > NameRecord.Length)
            {
                int cap = Math.Max(need, NameRecord.Length * 2);
                Array.Resize(ref NameRecord, cap); Array.Resize(ref NameParent, cap); Array.Resize(ref NameOffset, cap);
                Array.Resize(ref NameParentSeq, cap); Array.Resize(ref NameLength, cap);
            }
            if (poolUsed + c.CharCount > NamePool.Length)
                Array.Resize(ref NamePool, Math.Max(NamePool.Length * 2, poolUsed + c.CharCount));
            Array.Copy(c.Chars, 0, NamePool, poolUsed, c.CharCount);
            int off = poolUsed;
            for (int i = 0; i < c.Count; i++)
            {
                int n = NameCount + i;
                NameRecord[n] = c.Rec[i]; NameParent[n] = c.Parent[i]; NameParentSeq[n] = c.Seq[i];
                NameLength[n] = c.Len[i]; NameOffset[n] = off;
                off += c.Len[i];
            }
            NameCount = need;
            poolUsed += c.CharCount;
        }

        void ParseChunk(byte[] b, int firstRecord, int count, ChunkNames names)
        {
            for (int i = 0; i < count; i++)
            {
                // Пошкоджений запис з неправильними зміщеннями пропускаємо, а не обриваємо весь скан
                try { ParseRecord(b, (int)(i * RecordSize), firstRecord + i, names); }
                catch (IndexOutOfRangeException) { }
            }
        }

        void ParseRecord(byte[] b, int off, int rec, ChunkNames names)
        {
            if (U32(b, off) != 0x454C4946) return;            // «FILE»
            ushort flags = U16(b, off + 0x16);
            if ((flags & 1) == 0) return;                     // запис не використовується
            if (!ApplyFixups(b, off)) return;
            int usaOff = U16(b, off + 0x04);
            if (usaOff >= 0x30 && U32(b, off + 0x2C) != (uint)rec) return; // запис не на своєму місці

            long baseRef = I64(b, off + 0x20) & 0xFFFFFFFFFFFFL;
            int target = rec;
            if (baseRef != 0)
            {
                if (baseRef >= RecordCount) return;
                target = (int)baseRef;                        // запис-розширення: атрибути належать базовому
            }
            else
            {
                RecFlags[rec] = (byte)(RfInUse | ((flags & 2) != 0 ? RfDir : 0));
                Sequence[rec] = U16(b, off + 0x10);
            }

            // Базовий запис і його розширення можуть розбиратися в різних потоках одночасно,
            // тому біти DataFlags накопичуємо локально й додаємо під замком
            byte df = 0;
            int end = off + Math.Min((int)U32(b, off + 0x18), (int)RecordSize);
            int p = off + U16(b, off + 0x14);
            while (p + 16 <= end)
            {
                uint type = U32(b, p);
                if (type == AttrEnd) break;
                int len = (int)U32(b, p + 4);
                if (len < 16 || p + len > end) break;
                bool nonRes = b[p + 8] != 0;
                int attrNameLen = b[p + 9];

                if (type == AttrStandardInfo && !nonRes)
                {
                    int vo = p + U16(b, p + 0x14);
                    if (U32(b, p + 0x10) >= 0x24)
                    {
                        Modified[target] = I64(b, vo + 0x08);
                        Attributes[target] = U32(b, vo + 0x20);
                    }
                }
                else if (type == AttrFileName && !nonRes)
                {
                    int vo = p + U16(b, p + 0x14);
                    int nlen = b[vo + 0x40];
                    if (b[vo + 0x41] != NamespaceDos && vo + 0x42 + nlen * 2 <= p + len)
                    {
                        long parentRef = I64(b, vo);
                        AddName(names, target, (int)(parentRef & 0xFFFFFFFFFFFFL), (ushort)((ulong)parentRef >> 48), b, vo + 0x42, nlen);
                    }
                }
                else if (type == AttrData)
                {
                    if (attrNameLen != 0)
                    {
                        df |= DfNamedData;
                        // Файл, стиснений через WOF: дані — в іменованому потоці WofCompressedData
                        if (IsWofStreamName(b, p + U16(b, p + 0x0A), attrNameLen))
                        {
                            // Навіть резидентний потік GetCompressedFileSizeW показує як цілий кластер
                            if (!nonRes) WofAllocated[target] = RoundUp(Math.Max(1, U32(b, p + 0x10)), ClusterSize);
                            else if (I64(b, p + 0x10) == 0) WofAllocated[target] = I64(b, p + 0x28);
                        }
                    }
                    else if (!nonRes)
                    {
                        long vlen = U32(b, p + 0x10);
                        Logical[target] = vlen;
                        Allocated[target] = (vlen + 7) & ~7L;   // NTFS повідомляє резидентний розмір, вирівняний до 8 байтів
                        df |= DfHasData | DfResident;
                    }
                    else if (I64(b, p + 0x10) == 0)              // розміри — лише в першому фрагменті атрибута
                    {
                        ushort af = U16(b, p + 0x0C);
                        long alloc = I64(b, p + 0x28);
                        // Для стиснених і розріджених файлів місце на диску — фактично виділене (поле compressed size)
                        if ((af & (FlagCompressed | FlagSparse)) != 0 && len >= 0x48) alloc = I64(b, p + 0x40);
                        Allocated[target] = alloc;
                        Logical[target] = I64(b, p + 0x30);
                        df |= DfHasData;
                        if ((af & FlagCompressed) != 0) df |= DfCompressed;
                        if ((af & FlagSparse) != 0) df |= DfSparse;
                        if ((af & FlagEncrypted) != 0) df |= DfEncrypted;
                    }
                }
                else if (type == AttrEa || type == AttrEaInformation) df |= DfHasEa;
                else if (type == AttrReparse)
                {
                    if (!nonRes)
                    {
                        if (U32(b, p + 0x10) >= 4) ReparseTag[target] = U32(b, p + U16(b, p + 0x14));
                    }
                    else if (I64(b, p + 0x10) == 0)
                    {
                        var runs = new List<Run>();
                        DecodeRuns(b, p + U16(b, p + 0x20), p + len, 0, runs);
                        if (runs.Count > 0 && runs[0].Lcn >= 0)
                            lock (pendingReparse) pendingReparse.Add(new KeyValuePair<int, long>(target, runs[0].Lcn));
                    }
                }
                p += len;
            }
            if (df != 0)
            {
                object l = flagLocks[target & (flagLocks.Length - 1)];
                lock (l) DataFlags[target] |= df;
            }
        }

        static void AddName(ChunkNames c, int rec, int parent, ushort parentSeq, byte[] b, int pos, int nlen)
        {
            if (c.Count == c.Rec.Length)
            {
                int cap = c.Rec.Length * 2;
                Array.Resize(ref c.Rec, cap); Array.Resize(ref c.Parent, cap);
                Array.Resize(ref c.Seq, cap); Array.Resize(ref c.Len, cap);
            }
            if (c.CharCount + nlen > c.Chars.Length) Array.Resize(ref c.Chars, Math.Max(c.Chars.Length * 2, c.CharCount + nlen));
            char[] chars = c.Chars;
            int o = c.CharCount;
            for (int i = 0; i < nlen; i++) chars[o + i] = (char)(b[pos + 2 * i] | (b[pos + 2 * i + 1] << 8));
            int n = c.Count++;
            c.Rec[n] = rec; c.Parent[n] = parent; c.Seq[n] = parentSeq; c.Len[n] = (byte)nlen;
            c.CharCount += nlen;
        }

        void ResolvePendingReparse(VolumeReader h)
        {
            if (pendingReparse.Count == 0) return;
            int len = (int)RoundUp(ClusterSize, SectorSize);
            var buf = new byte[len];
            foreach (var kv in pendingReparse)
            {
                try { h.Read(kv.Value * ClusterSize, buf, 0, len); ReparseTag[kv.Key] = U32(buf, 0); }
                catch (IOException) { }
                catch (Win32Exception) { }
            }
        }

        /// <summary>Застосовує масив оновлень (update sequence) до запису: false — запис пошкоджений або дописаний не повністю.</summary>
        bool ApplyFixups(byte[] b, int off)
        {
            int usaOff = U16(b, off + 0x04), usaCount = U16(b, off + 0x06);
            if (usaCount == 0 || usaOff + usaCount * 2 > RecordSize || (usaCount - 1) * 512 != RecordSize) return false;
            byte c0 = b[off + usaOff], c1 = b[off + usaOff + 1];
            for (int i = 1; i < usaCount; i++)
            {
                int pos = off + i * 512 - 2;
                if (b[pos] != c0 || b[pos + 1] != c1) return false;
                b[pos] = b[off + usaOff + 2 * i];
                b[pos + 1] = b[off + usaOff + 2 * i + 1];
            }
            return true;
        }

        static void DecodeRuns(byte[] b, int p, int end, long vcn, List<Run> runs)
        {
            long lcn = 0;
            while (p < end && b[p] != 0)
            {
                int hdr = b[p++];
                int lenSize = hdr & 0xF, offSize = hdr >> 4;
                if (lenSize == 0 || lenSize > 8 || offSize > 8 || p + lenSize + offSize > end) break;
                long length = 0;
                for (int i = 0; i < lenSize; i++) length |= (long)b[p + i] << (8 * i);
                p += lenSize;
                if (offSize == 0)
                    runs.Add(new Run { Vcn = vcn, Lcn = -1, Length = length });   // розріджений фрагмент
                else
                {
                    long delta = 0;
                    for (int i = 0; i < offSize; i++) delta |= (long)b[p + i] << (8 * i);
                    if (offSize < 8 && (b[p + offSize - 1] & 0x80) != 0) delta |= -1L << (8 * offSize);
                    p += offSize;
                    lcn += delta;
                    runs.Add(new Run { Vcn = vcn, Lcn = lcn, Length = length });
                }
                vcn += length;
            }
        }

        /// <summary>Читає len байтів потоку $MFT з позиції pos; false — ця частина MFT ще невідома.</summary>
        bool TryReadStream(VolumeReader h, long pos, byte[] buf, int len)
        {
            int done = 0;
            while (done < len)
            {
                long cur = pos + done;
                long vcn = cur / ClusterSize;
                int ri = -1;
                for (int i = 0; i < mftRuns.Count; i++)
                    if (vcn >= mftRuns[i].Vcn && vcn < mftRuns[i].Vcn + mftRuns[i].Length) { ri = i; break; }
                if (ri < 0) return false;
                Run r = mftRuns[ri];
                long runEnd = (r.Vcn + r.Length) * ClusterSize;
                int n = (int)Math.Min(len - done, runEnd - cur);
                if (r.Lcn < 0) Array.Clear(buf, done, n);
                else h.Read(r.Lcn * ClusterSize + (cur - r.Vcn * ClusterSize), buf, done, n);
                done += n;
            }
            return true;
        }

        static long RoundUp(long v, long unit) { return (v + unit - 1) / unit * unit; }

        // ── Сирі звертання до тому ──

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, uint method);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle h, IntPtr buffer, int toRead, out int read, IntPtr overlapped);

        /// <summary>Некешоване читання тому: зміщення й довжина кратні сектору, адреса буфера — теж,
        /// тому читаємо через власний вирівняний буфер. Один екземпляр — для одного потоку.</summary>
        sealed class VolumeReader : IDisposable
        {
            readonly SafeFileHandle h;
            readonly long sectorSize;
            IntPtr raw = IntPtr.Zero, aligned = IntPtr.Zero;
            int size;

            public VolumeReader(SafeFileHandle handle, long sectorSize) { h = handle; this.sectorSize = sectorSize; }

            public void Read(long offset, byte[] buf, int bufOffset, int len)
            {
                if (size < len)
                {
                    Free();
                    int align = (int)Math.Max(4096, sectorSize);
                    raw = Marshal.AllocHGlobal(len + align);
                    aligned = new IntPtr((raw.ToInt64() + align - 1) / align * align);
                    size = len;
                }
                long np;
                if (!SetFilePointerEx(h, offset, out np, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
                int done = 0;
                while (done < len)
                {
                    int got;
                    if (!ReadFile(h, aligned + done, len - done, out got, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (got == 0) throw new IOException("Несподіваний кінець тому");
                    done += got;
                }
                Marshal.Copy(aligned, buf, bufOffset, len);
            }

            void Free()
            {
                if (raw != IntPtr.Zero) Marshal.FreeHGlobal(raw);
                raw = aligned = IntPtr.Zero;
                size = 0;
            }

            public void Dispose() { Free(); h.Dispose(); }
        }



        static ushort U16(byte[] b, int p) { return (ushort)(b[p] | (b[p + 1] << 8)); }
        static uint U32(byte[] b, int p) { return (uint)(b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24)); }
        static long I64(byte[] b, int p) { return (long)U32(b, p) | ((long)U32(b, p + 4) << 32); }
    }
}
