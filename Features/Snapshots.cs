using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace DiskUsage
{
    /// <summary>Метадані знімка (читаються лише із заголовка файла).</summary>
    sealed class SnapshotInfo
    {
        public string File;       // повний шлях до файла знімка
        public string Root;       // корінь, який скановано
        public DateTime Taken;    // час створення знімка
        public long TotalSize;    // розмір кореня (місце на диску)
        public long Files;        // кількість файлів
        public long Dirs;         // кількість папок
        public long NodeCount;    // кількість вузлів у збереженому дереві
    }

    /// <summary>Рядок порівняння двох знімків.</summary>
    sealed class DiffRow
    {
        public string Path;
        public bool IsDir;
        public long OldSize, NewSize;
        public long Delta;        // NewSize - OldSize
        public string Change;     // "нове", "видалено", "зросло", "зменшилось"
        public bool Incomplete;   // з якогось боку скан неповний (або є непрочитані папки): цифри приблизні
    }

    /// <summary>
    /// Збереження знімків дерева сканування та їх порівняння.
    /// Формат: GZip( "DUSN", версія, заголовок, дерево у прямому порядку обходу, маркер кінця ).
    /// Усі числа — varint (знакові через zigzag), рядки — UTF-8 з довжиною.
    /// </summary>
    static class Snapshots
    {
        const string Magic = "DUSN";
        const byte Version = 1;
        const byte EndMarker = 0xE5;
        const string Ext = ".dusnap";
        const int MaxDepth = 4000;        // захист від переповнення стеку на зіпсованому файлі
        const int MaxNameBytes = 65536;
        const string GroupKey = "\u0001g";
        const string GroupLabel = "[дрібні файли]";

        /// <summary>Каталог знімків; для тестів можна перевизначити.</summary>
        public static string Store = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskUsage", "Snapshots");

        // ───────────────────────────── Збереження ─────────────────────────────

        /// <summary>Серіалізоване (ще не стиснене) дерево: його можна зберегти на диск пізніше, без доступу до живого дерева.</summary>
        public sealed class Captured
        {
            public string Root;
            public DateTime Taken;
            public long TotalSize, Files, Dirs, NodeCount;
            public byte[] Data;
        }

        /// <summary>Швидко серіалізує дерево в пам'ять (без стиснення й без диска). Викликати, поки дерево ніхто не змінює.</summary>
        public static Captured Capture(Node root, DateTime taken)
        {
            if (root == null) throw new ArgumentNullException("root");
            long count = CountNodes(root, 0);
            var ms = new MemoryStream();
            byte[] m = Encoding.ASCII.GetBytes(Magic);
            ms.Write(m, 0, m.Length);
            ms.WriteByte(Version);
            WriteStr(ms, root.Name ?? "");
            WriteVar(ms, (ulong)taken.Ticks);
            WriteSigned(ms, root.Size);
            WriteSigned(ms, root.Files);
            WriteSigned(ms, root.Dirs);
            WriteVar(ms, (ulong)count);
            WriteNode(ms, root);
            ms.WriteByte(EndMarker);
            return new Captured
            {
                Root = NetworkPaths.Canonical(root.Name), Taken = taken, TotalSize = root.Size, Files = root.Files, Dirs = root.Dirs,
                NodeCount = count, Data = ms.ToArray()
            };
        }

        /// <summary>Записує знімок атомарно (тимчасовий файл + перейменування).</summary>
        public static SnapshotInfo Save(Node root, DateTime taken)
        {
            return Save(Capture(root, taken));
        }

        /// <summary>Стискає й записує вже серіалізований знімок атомарно (тимчасовий файл + перейменування).</summary>
        public static SnapshotInfo Save(Captured c)
        {
            if (c == null) throw new ArgumentNullException("c");
            Directory.CreateDirectory(Store);

            string baseName = MakeBaseName(c.Root, c.Taken);
            string path = Path.Combine(Store, baseName + Ext);
            for (int i = 2; System.IO.File.Exists(path); i++)
                path = Path.Combine(Store, baseName + "-" + i + Ext);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var gz = new GZipStream(fs, CompressionMode.Compress))
                    gz.Write(c.Data, 0, c.Data.Length);
                System.IO.File.Move(tmp, path);
            }
            catch
            {
                try { System.IO.File.Delete(tmp); } catch { }
                throw;
            }

            return new SnapshotInfo
            {
                File = path, Root = c.Root, Taken = c.Taken, TotalSize = c.TotalSize,
                Files = c.Files, Dirs = c.Dirs, NodeCount = c.NodeCount
            };
        }

        /// <summary>Видаляє залишки перерваного запису (*.tmp) старші за десять хвилин; свіжі можуть бути ще в роботі.</summary>
        static void CleanStaleTemp()
        {
            try
            {
                foreach (string f in Directory.GetFiles(Store, "*" + Ext + ".*.tmp"))
                {
                    try
                    {
                        if (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(10))
                            System.IO.File.Delete(f);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static long CountNodes(Node n, int depth)
        {
            if (depth > MaxDepth) throw new InvalidOperationException("Дерево надто глибоке для збереження.");
            long c = 1;
            if (n.Children != null) foreach (var k in n.Children) c += CountNodes(k, depth + 1);
            return c;
        }

        static void WriteNode(Stream s, Node n)
        {
            WriteStr(s, n.Name ?? "");
            s.WriteByte((byte)n.Kind);
            s.WriteByte((byte)(n.Incomplete ? 1 : 0));
            WriteSigned(s, n.Error);
            WriteSigned(s, n.Size);
            WriteSigned(s, n.Logical);
            WriteSigned(s, n.Files);
            WriteSigned(s, n.Dirs);
            WriteSigned(s, n.UnreadDirs);
            WriteVar(s, (ulong)n.Modified.Ticks);
            int cc = n.Children == null ? 0 : n.Children.Length;
            WriteVar(s, (ulong)cc);
            for (int i = 0; i < cc; i++) WriteNode(s, n.Children[i]);
        }

        // ───────────────────────────── Список ─────────────────────────────

        /// <summary>Знімки того самого кореня (без урахування регістру), найновіші першими. Пошкоджені файли пропускаються.</summary>
        public static List<SnapshotInfo> List(string root)
        {
            var res = new List<SnapshotInfo>();
            if (!Directory.Exists(Store)) return res;
            CleanStaleTemp();
            string want = NormRoot(root);
            string[] files;
            try { files = Directory.GetFiles(Store, "*" + Ext); }
            catch (IOException) { return res; }
            catch (UnauthorizedAccessException) { return res; }

            foreach (string f in files)
            {
                try
                {
                    var info = ReadInfo(f);
                    if (string.Equals(NormRoot(info.Root), want, StringComparison.OrdinalIgnoreCase)) res.Add(info);
                }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            res.Sort(delegate (SnapshotInfo a, SnapshotInfo b)
            {
                int c = b.Taken.CompareTo(a.Taken);
                return c != 0 ? c : string.Compare(b.File, a.File, StringComparison.OrdinalIgnoreCase);
            });
            return res;
        }

        static SnapshotInfo ReadInfo(string file)
        {
            try
            {
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                using (var bs = new BufferedStream(gz, 1 << 12))
                    return ReadHeader(bs, file);
            }
            catch (EndOfStreamException) { throw Corrupt(file, "файл обрізано"); }
        }

        static SnapshotInfo ReadHeader(Stream s, string file)
        {
            byte[] m = new byte[Magic.Length];
            int got = 0;
            while (got < m.Length)
            {
                int r = s.Read(m, got, m.Length - got);
                if (r <= 0) throw Corrupt(file, "файл порожній або обрізаний");
                got += r;
            }
            if (Encoding.ASCII.GetString(m) != Magic) throw Corrupt(file, "це не файл знімка Disk Usage");
            int ver = s.ReadByte();
            if (ver < 0) throw Corrupt(file, "файл обрізано");
            if (ver != Version)
                throw new InvalidDataException("Знімок «" + Path.GetFileName(file) + "» має формат версії " + ver +
                    ", яку ця програма не підтримує (потрібна " + Version + ").");

            var info = new SnapshotInfo { File = file };
            info.Root = ReadStr(s, file);
            ulong ticks = ReadVar(s, file);
            if (ticks > (ulong)DateTime.MaxValue.Ticks) throw Corrupt(file, "некоректний час знімка");
            info.Taken = new DateTime((long)ticks);
            info.TotalSize = ReadSigned(s, file);
            info.Files = ReadSigned(s, file);
            info.Dirs = ReadSigned(s, file);
            ulong nc = ReadVar(s, file);
            if (nc == 0 || nc > 1000000000UL) throw Corrupt(file, "некоректна кількість вузлів");
            info.NodeCount = (long)nc;
            return info;
        }

        // ───────────────────────────── Завантаження ─────────────────────────────

        /// <summary>Відновлює дерево зі знімка (Parent виставлено). При пошкодженні — InvalidDataException з поясненням.</summary>
        public static Node Load(string file)
        {
            try
            {
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                using (var bs = new BufferedStream(gz, 1 << 16))
                {
                    var info = ReadHeader(bs, file);
                    long budget = info.NodeCount;
                    Node root = ReadNode(bs, null, 0, ref budget, file);
                    if (budget != 0) throw Corrupt(file, "кількість вузлів не збігається із заголовком");
                    int end = bs.ReadByte();
                    if (end != EndMarker) throw Corrupt(file, end < 0 ? "файл обрізано" : "відсутній маркер кінця");
                    return root;
                }
            }
            catch (EndOfStreamException) { throw Corrupt(file, "файл обрізано"); }
            catch (InvalidDataException ex)
            {
                // Помилка розпакування GZip (власні винятки вже мають наш текст)
                if (ex.Message.StartsWith("Знімок") || ex.Message.StartsWith("Файл знімка")) throw;
                throw Corrupt(file, "помилка розпакування: " + ex.Message);
            }
        }

        static Node ReadNode(Stream s, Node parent, int depth, ref long budget, string file)
        {
            if (depth > MaxDepth) throw Corrupt(file, "надто глибока вкладеність");
            if (--budget < 0) throw Corrupt(file, "вузлів більше, ніж зазначено в заголовку");

            var n = new Node();
            n.Parent = parent;
            n.Name = ReadStr(s, file);
            int kind = Need(s, file);
            if (kind > (int)NodeKind.SmallFilesGroup) throw Corrupt(file, "невідомий тип вузла");
            n.Kind = (NodeKind)kind;
            int flags = Need(s, file);
            n.Incomplete = (flags & 1) != 0;
            n.Error = (int)ReadSigned(s, file);
            n.Size = ReadSigned(s, file);
            n.Logical = ReadSigned(s, file);
            n.Files = ReadSigned(s, file);
            n.Dirs = ReadSigned(s, file);
            n.UnreadDirs = ReadSigned(s, file);
            ulong ticks = ReadVar(s, file);
            if (ticks > (ulong)DateTime.MaxValue.Ticks) throw Corrupt(file, "некоректна дата зміни");
            n.Modified = new DateTime((long)ticks);

            ulong cc = ReadVar(s, file);
            if (cc > (ulong)budget) throw Corrupt(file, "некоректна кількість дочірніх вузлів");
            if (cc == 0)
            {
                // Як у сканера: папки мають порожній масив, файли й групи — null
                n.Children = n.Kind == NodeKind.Dir ? Node.None : null;
            }
            else
            {
                // Кількість узято з файла: не виділяємо масив одразу на весь заявлений обсяг (на зіпсованому файлі це OOM)
                var kids = new List<Node>((int)Math.Min(cc, 1024UL));
                for (ulong i = 0; i < cc; i++) kids.Add(ReadNode(s, n, depth + 1, ref budget, file));
                n.Children = kids.ToArray();
            }
            return n;
        }

        // ───────────────────────────── Видалення ─────────────────────────────

        public static void Delete(string file)
        {
            if (System.IO.File.Exists(file)) System.IO.File.Delete(file);
        }

        /// <summary>Залишає <paramref name="keep"/> найновіших знімків кореня, решту видаляє.</summary>
        public static void Prune(string root, int keep)
        {
            if (keep < 0) keep = 0;
            var all = List(root);
            for (int i = keep; i < all.Count; i++)
            {
                try { Delete(all[i].File); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // ───────────────────────────── Порівняння ─────────────────────────────

        /// <summary>Чи містить дерево неповні дані (скан перервано або є непрочитані папки).</summary>
        public static bool IsIncomplete(Node root)
        {
            return root != null && (root.Incomplete || root.UnreadDirs > 0 || root.Error != 0);
        }

        /// <summary>
        /// Порівнює два знімки. Дочірні вузли зіставляються за назвою без урахування регістру
        /// (група дрібних файлів — одна на папку). У результат потрапляють вузли, розмір яких змінився
        /// щонайменше на minDelta (мінімум 1 байт), а також нові/видалені елементи: для них — лише верхній
        /// елемент піддерева. Рядки відсортовано за |Delta| спаданням.
        ///
        /// Проти «ланцюжка» однакових рядків (C:\ → Users → user → AppData → ...): якщо дочірній вузол
        /// пояснює ≥ 90% зміни батька (той самий знак) і сам потрапив у результат, рядок БАТЬКА
        /// пропускається — користувач бачить найглибшого винуватця, а не всі проміжні папки.
        /// Корінь теж може бути пропущений; його підсумок є в SnapshotInfo.TotalSize.
        /// Якщо зміну розподілено між багатьма дочірніми вузлами (жоден не ≥ 90%), показується і батько, і діти.
        /// </summary>
        public static List<DiffRow> Compare(Node older, Node newer, long minDelta)
        {
            if (older == null) throw new ArgumentNullException("older");
            if (newer == null) throw new ArgumentNullException("newer");
            var ctx = new DiffCtx { Min = minDelta < 1 ? 1 : minDelta };
            long p, q;
            Walk(older, newer, newer.Name ?? older.Name ?? "", ctx, out p, out q);
            ctx.Rows.Sort(delegate (DiffRow a, DiffRow b)
            {
                long x = Math.Abs(a.Delta), y = Math.Abs(b.Delta);
                if (x != y) return y.CompareTo(x);
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            return ctx.Rows;
        }

        sealed class DiffCtx
        {
            public List<DiffRow> Rows = new List<DiffRow>();
            public long Min;
        }

        static string Key(Node n) { return n.IsGroup ? GroupKey : n.Name; }

        static string ChildPath(string parent, Node c)
        {
            string name = c.IsGroup ? GroupLabel : c.Name;
            return parent.EndsWith("\\") ? parent + name : parent + "\\" + name;
        }

        static bool Imprecise(Node n) { return n.Incomplete || n.UnreadDirs > 0 || n.Error != 0; }

        // pos/neg — найбільший |Delta| серед уже виведених рядків піддерева з додатним/від'ємним знаком
        static void Walk(Node o, Node n, string path, DiffCtx c, out long pos, out long neg)
        {
            long cpos = 0, cneg = 0;
            long d = n.Size - o.Size;

            if ((o.Children != null && o.Children.Length > 0) || (n.Children != null && n.Children.Length > 0))
            {
                var oldMap = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
                var oldUnmatched = new List<Node>();
                if (o.Children != null)
                    foreach (var k in o.Children)
                    {
                        string key = Key(k);
                        if (oldMap.ContainsKey(key)) oldUnmatched.Add(k); else oldMap[key] = k;
                    }

                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (n.Children != null)
                    foreach (var nk in n.Children)
                    {
                        string key = Key(nk);
                        Node ok;
                        string cp = ChildPath(path, nk);
                        if (oldMap.TryGetValue(key, out ok) && ok.Kind == nk.Kind && used.Add(key))
                        {
                            long a, b;
                            Walk(ok, nk, cp, c, out a, out b);
                            if (a > cpos) cpos = a;
                            if (b > cneg) cneg = b;
                        }
                        else
                        {
                            long v = EmitAddedRemoved(c, nk, cp, true);
                            if (v > cpos) cpos = v;
                        }
                    }

                foreach (var kv in oldMap)
                    if (!used.Contains(kv.Key)) oldUnmatched.Add(kv.Value);
                foreach (var ok in oldUnmatched)
                {
                    long v = EmitAddedRemoved(c, ok, ChildPath(path, ok), false);
                    if (v > cneg) cneg = v;
                }
            }

            pos = cpos; neg = cneg;
            if (d == 0) return;
            long abs = d > 0 ? d : -d;
            long covered = d > 0 ? cpos : cneg;
            if (abs >= c.Min && covered * 10 < abs * 9)
            {
                c.Rows.Add(new DiffRow
                {
                    Path = path, IsDir = n.IsDir, OldSize = o.Size, NewSize = n.Size, Delta = d,
                    Change = d > 0 ? "зросло" : "зменшилось", Incomplete = Imprecise(o) || Imprecise(n)
                });
                if (d > 0) pos = abs; else neg = abs;
            }
        }

        static long EmitAddedRemoved(DiffCtx c, Node node, string path, bool added)
        {
            long size = node.Size;
            if (size < c.Min) return 0;
            c.Rows.Add(new DiffRow
            {
                Path = path, IsDir = node.IsDir,
                OldSize = added ? 0 : size, NewSize = added ? size : 0,
                Delta = added ? size : -size, Change = added ? "нове" : "видалено",
                Incomplete = Imprecise(node)
            });
            return size;
        }

        // ───────────────────────────── Імена файлів ─────────────────────────────

        static string NormRoot(string root)
        {
            if (root == null) return "";
            return NetworkPaths.Canonical(root);
        }

        static string MakeBaseName(string root, DateTime taken)
        {
            string norm = NormRoot(root).ToLowerInvariant();
            uint h = 2166136261;
            foreach (char ch in norm) { h ^= ch; h *= 16777619; }
            var sb = new StringBuilder();
            foreach (char ch in norm)
            {
                if (sb.Length >= 48) break;
                bool ok = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '.';
                char r = ok ? ch : '_';
                if (r == '_' && sb.Length > 0 && sb[sb.Length - 1] == '_') continue;
                sb.Append(r);
            }
            string s = sb.ToString().Trim('.', ' ');
            if (s.Length == 0) s = "root";
            return s + "_" + h.ToString("x8") + "_" + taken.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        }

        // ───────────────────────────── Бінарні примітиви ─────────────────────────────

        static InvalidDataException Corrupt(string file, string reason)
        {
            return new InvalidDataException("Файл знімка «" + Path.GetFileName(file) + "» пошкоджено: " + reason + ".");
        }

        static void WriteVar(Stream s, ulong v)
        {
            while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
            s.WriteByte((byte)v);
        }

        static void WriteSigned(Stream s, long v)
        {
            WriteVar(s, (ulong)((v << 1) ^ (v >> 63)));
        }

        static void WriteStr(Stream s, string str)
        {
            byte[] b = Encoding.UTF8.GetBytes(str);
            WriteVar(s, (ulong)b.Length);
            s.Write(b, 0, b.Length);
        }

        static int Need(Stream s, string file)
        {
            int b = s.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            return b;
        }

        static ulong ReadVar(Stream s, string file)
        {
            ulong v = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                int b = Need(s, file);
                v |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return v;
            }
            throw Corrupt(file, "некоректне число");
        }

        static long ReadSigned(Stream s, string file)
        {
            ulong u = ReadVar(s, file);
            return (long)(u >> 1) ^ -(long)(u & 1);
        }

        static string ReadStr(Stream s, string file)
        {
            ulong len = ReadVar(s, file);
            if (len > MaxNameBytes) throw Corrupt(file, "задовгий рядок");
            byte[] b = new byte[(int)len];
            int got = 0;
            while (got < b.Length)
            {
                int r = s.Read(b, got, b.Length - got);
                if (r <= 0) throw new EndOfStreamException();
                got += r;
            }
            return Encoding.UTF8.GetString(b);
        }
    }
}
