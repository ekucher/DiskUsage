using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DiskUsage
{
    /// <summary>Один файл із групи дублікатів.</summary>
    sealed class DuplicateFile
    {
        public string Path;
        public long Size;
        public long Allocated;
        public DateTime Modified;
        /// <summary>Сирі дані з переліку папки на момент пошуку: перед видаленням перевіряємо, що файл той самий.</summary>
        public long LastWrite, FileId;
    }

    /// <summary>Група файлів з однаковим вмістом.</summary>
    sealed class DuplicateGroup
    {
        public long Size;
        public List<DuplicateFile> Files = new List<DuplicateFile>();
        /// <summary>Скільки місця займають усі копії, крім однієї (виділений розмір; лишається найбільша).</summary>
        public long Wasted;
        /// <summary>SHA-256 усього вмісту (Base64) — щоб перед видаленням перевірити копію, яка лишається.</summary>
        public string Hash;
    }

    /// <summary>Стан пошуку для індикатора. Для фаз хешування Done/Total — у байтах або файлах, для збору Total = 0.</summary>
    sealed class DuplicateProgress
    {
        public string Phase;
        public long Done, Total;
        public string Current;
    }

    /// <summary>Підсумок пошуку разом із лічильниками пропущеного.</summary>
    sealed class DuplicateResult
    {
        public List<DuplicateGroup> Groups = new List<DuplicateGroup>();
        public bool Cancelled;
        public long FilesScanned;       // файлів, що пройшли фільтр розміру
        public int UnreadableDirs;      // папок, які не вдалося прочитати
        public int CloudFiles;          // хмарні/офлайн-файли (не читалися, щоб не завантажувати)
        public int OpenFailures;        // файлів, що не відкрилися або змінилися під час читання
        public long TotalWasted;

        public string Note()
        {
            var parts = new List<string>();
            if (UnreadableDirs > 0) parts.Add("недоступних папок: " + UnreadableDirs);
            if (CloudFiles > 0) parts.Add("хмарних файлів пропущено: " + CloudFiles);
            if (OpenFailures > 0) parts.Add("файлів не вдалося прочитати: " + OpenFailures);
            return string.Join("; ", parts.ToArray());
        }
    }

    static class DuplicateFinder
    {
        const int PartialBytes = 64 * 1024;
        const int BufferSize = 1024 * 1024;
        const uint GENERIC_READ = 0x80000000, FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

        /// <summary>Спрощений виклик: повертає лише групи (порожній список, якщо скасовано).</summary>
        public static List<DuplicateGroup> Find(string root, long minSize, Func<bool> cancelled, Action<DuplicateProgress> progress)
        {
            return Run(root, minSize, cancelled, progress).Groups;
        }

        /// <summary>Повний виклик: групи + лічильники пропущеного. Безпечний для фонового потоку.</summary>
        public static DuplicateResult Run(string root, long minSize, Func<bool> cancelled, Action<DuplicateProgress> progress)
        {
            if (cancelled == null) cancelled = () => false;
            var res = new DuplicateResult();
            var rep = new Reporter(progress);

            // Фаза 1: обхід
            var files = new List<DuplicateFile>();
            if (!Walk(root, minSize, cancelled, rep, res, files)) { res.Cancelled = true; return res; }

            // Фаза 2: групи за розміром, далі хеш початку й кінця
            var bySize = files.GroupBy(f => f.Size).Where(g => g.Count() >= 2).ToList();
            long total2 = 0;
            foreach (var g in bySize) total2 += g.Count();
            long done2 = 0;
            var confirmed = new List<KeyValuePair<string, List<DuplicateFile>>>();   // хеш усього вмісту → група, де вміст уже визначено повністю
            var needFull = new List<List<DuplicateFile>>();
            foreach (var sg in bySize)
            {
                long size = sg.Key;
                var byPartial = new Dictionary<string, List<DuplicateFile>>();
                foreach (var f in sg)
                {
                    if (cancelled()) return Cancel(res);
                    rep.Report("Швидке порівняння", done2, total2, f.Path, false);
                    done2++;
                    string h = HashPartial(f, size);
                    if (h == null) { res.OpenFailures++; continue; }
                    List<DuplicateFile> l;
                    if (!byPartial.TryGetValue(h, out l)) { l = new List<DuplicateFile>(); byPartial[h] = l; }
                    l.Add(f);
                }
                foreach (var kv in byPartial)
                {
                    if (kv.Value.Count < 2) continue;
                    // файл до 128 КБ уже прочитано цілком двома суміжними шматками: це й є SHA-256 усього вмісту
                    if (size <= 2L * PartialBytes) confirmed.Add(kv); else needFull.Add(kv.Value);
                }
            }
            rep.Report("Швидке порівняння", total2, total2, null, true);

            // Фаза 3: повний SHA-256 для тих, що ще збігаються
            long totalBytes = 0;
            foreach (var l in needFull) totalBytes += l[0].Size * l.Count;
            long doneBytes = 0;
            foreach (var l in needFull)
            {
                var byFull = new Dictionary<string, List<DuplicateFile>>();
                foreach (var f in l)
                {
                    if (cancelled()) return Cancel(res);
                    long before = doneBytes;
                    string h = HashFull(f, cancelled, rep, ref doneBytes, totalBytes);
                    if (h == null)
                    {
                        if (cancelled()) return Cancel(res);
                        res.OpenFailures++;
                        doneBytes = before + f.Size;
                        continue;
                    }
                    List<DuplicateFile> x;
                    if (!byFull.TryGetValue(h, out x)) { x = new List<DuplicateFile>(); byFull[h] = x; }
                    x.Add(f);
                }
                foreach (var kv in byFull) if (kv.Value.Count >= 2) confirmed.Add(kv);
            }
            rep.Report("Повне порівняння", totalBytes, totalBytes, null, true);

            foreach (var kv in confirmed)
            {
                var l = kv.Value;
                var g = new DuplicateGroup { Size = l[0].Size, Hash = kv.Key };
                g.Files = l.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
                long sum = 0, max = 0;
                foreach (var f in g.Files) { sum += f.Allocated; if (f.Allocated > max) max = f.Allocated; }
                g.Wasted = sum - max;
                res.TotalWasted += g.Wasted;
                res.Groups.Add(g);
            }
            res.Groups.Sort(delegate(DuplicateGroup a, DuplicateGroup b)
            {
                int c = b.Wasted.CompareTo(a.Wasted);
                return c != 0 ? c : b.Size.CompareTo(a.Size);
            });
            return res;
        }

        static DuplicateResult Cancel(DuplicateResult res)
        {
            res.Cancelled = true;
            res.Groups.Clear();
            res.TotalWasted = 0;
            return res;
        }

        // ───────────────────────── обхід ─────────────────────────

        static bool Walk(string root, long minSize, Func<bool> cancelled, Reporter rep, DuplicateResult res, List<DuplicateFile> files)
        {
            if (!root.EndsWith("\\")) root += "\\";
            var stack = new Stack<string>();
            stack.Push(root);
            var seenIds = new HashSet<long>();
            var entries = new List<DirEntry>();
            long seen = 0;
            while (stack.Count > 0)
            {
                if (cancelled()) return false;
                string dir = stack.Pop();
                entries.Clear();
                int err = Native.ReadDirectory(dir, entries);
                if (err != 0) res.UnreadableDirs++;
                rep.Report("Збір файлів", seen, 0, dir, false);
                foreach (var e in entries)
                {
                    if ((e.Attributes & Native.ATTR_DIRECTORY) != 0)
                    {
                        // junction/symlink/mount point: не заходимо (щоб не рахувати двічі й не зациклитись)
                        if ((e.Attributes & Native.ATTR_REPARSE) != 0) continue;
                        // Кошик і точки відновлення — не «зайві копії»: звідти нічого не пропонуємо видаляти
                        if (IsSystemStore(e.Name)) continue;
                        stack.Push(dir + e.Name + "\\");
                        continue;
                    }
                    if (e.Logical < minSize) continue;
                    if ((e.Attributes & Native.ATTR_CLOUD_ONLY) != 0) { res.CloudFiles++; continue; }
                    // Той самий FileId: жорсткі посилання на один файл, а не дублікати.
                    // 0 і FILE_INVALID_FILE_ID означають «ідентифікатора немає».
                    if (e.FileId != 0 && e.FileId != Native.FILE_INVALID_FILE_ID && !seenIds.Add(e.FileId)) continue;
                    DateTime mod = DateTime.MinValue;
                    try { if (e.LastWrite > 0) mod = DateTime.FromFileTime(e.LastWrite); } catch (ArgumentException) { }
                    files.Add(new DuplicateFile { Path = dir + e.Name, Size = e.Logical, Allocated = Native.OnDiskSize(dir + e.Name, e), Modified = mod,
                                                  LastWrite = e.LastWrite, FileId = e.FileId });
                    res.FilesScanned++;
                    seen++;
                }
            }
            return true;
        }

        /// <summary>Кошик ($Recycle.Bin, старий RECYCLER) і System Volume Information: службові сховища Windows.</summary>
        static bool IsSystemStore(string name)
        {
            return string.Equals(name, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "RECYCLER", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase);
        }

        static readonly string[] VolatileSegments = { "temp", "tmp", "cache", "caches", "cache_data", "code cache", "gpucache",
                                                      "inetcache", "temporary internet files", "$recycle.bin", "recycler" };

        /// <summary>Файл лежить у тимчасовій папці чи кеші (%TEMP%, Windows\Temp, …\Cache\…): такі папки чистять
        /// програми й «Очищення диска», тож лишати там єдину копію ризиковано.</summary>
        public static bool IsTempOrCache(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string temp = "";
            try { temp = System.IO.Path.GetTempPath().TrimEnd('\\'); } catch (Exception) { }
            if (temp.Length > 3 && path.StartsWith(temp + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            string[] parts = path.Split('\\');
            for (int i = 0; i < parts.Length - 1; i++)   // останній елемент — ім'я файлу
                foreach (string s in VolatileSegments)
                    if (string.Equals(parts[i], s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Перевірка перед видаленням: кожен файл, що видаляється, досі той самий (розмір, час запису, FileId),
        /// і в кожній групі хоча б одна копія, що лишається, існує, не змінилася й має той самий вміст (повторний SHA-256).
        /// null — усе гаразд; інакше пояснення для користувача.</summary>
        public static string VerifyBeforeDelete(List<DuplicateGroup> groups, ICollection<DuplicateFile> toDelete,
                                                Func<bool> cancelled, Action<string, long, long> progress)
        {
            if (cancelled == null) cancelled = () => false;
            var dirCache = new Dictionary<string, List<DirEntry>>(StringComparer.OrdinalIgnoreCase);
            long total = 0, done = 0;
            foreach (var g in groups) total += g.Size;
            foreach (var g in groups)
            {
                foreach (var f in g.Files)
                {
                    if (!toDelete.Contains(f)) continue;
                    string why = Changed(f, dirCache);
                    if (why != null) return "Файл, який мав бути видалений, " + why + ":\n" + f.Path;
                }
                if (g.Hash == null) return "Для групи немає контрольної суми вмісту:\n" + g.Files[0].Path;
                string firstProblem = null;
                bool kept = false;
                foreach (var k in g.Files)
                {
                    if (toDelete.Contains(k)) continue;
                    if (cancelled()) return "Перевірку скасовано.";
                    string why = Changed(k, dirCache);
                    if (why == null)
                    {
                        if (progress != null) progress(k.Path, done, total);
                        long dummy = 0;
                        string h = HashFull(k, cancelled, new Reporter(null), ref dummy, 0);
                        if (h == g.Hash) { kept = true; break; }
                        why = cancelled() ? "не перевірено (скасовано)" : h == null ? "не читається" : "має інший вміст";
                    }
                    if (firstProblem == null) firstProblem = why + ":\n" + k.Path;
                }
                done += g.Size;
                if (!kept) return "Файл, який мав лишитися, " + (firstProblem ?? "не знайдена") +
                                  "\n\nЯкщо її видалити, вміст зникне повністю.";
            }
            return null;
        }

        /// <summary>null — файл на місці й не змінився з часу пошуку; інакше коротко, що з ним не так.</summary>
        static string Changed(DuplicateFile f, Dictionary<string, List<DirEntry>> cache)
        {
            string dir = System.IO.Path.GetDirectoryName(f.Path), name = System.IO.Path.GetFileName(f.Path);
            if (string.IsNullOrEmpty(dir)) return "має некоректний шлях";
            if (!dir.EndsWith("\\")) dir += "\\";
            List<DirEntry> entries;
            if (!cache.TryGetValue(dir, out entries))
            {
                entries = new List<DirEntry>();
                Native.ReadDirectory(dir, entries);
                cache[dir] = entries;
            }
            foreach (var e in entries)
            {
                if (!string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if ((e.Attributes & (Native.ATTR_DIRECTORY | Native.ATTR_REPARSE)) != 0 && e.ReparseTag != Native.TAG_WOF) return "замінено папкою чи посиланням";
                if (e.Logical != f.Size) return "змінив розмір";
                if (f.LastWrite != 0 && e.LastWrite != f.LastWrite) return "змінився (інший час запису)";
                if (f.FileId != 0 && f.FileId != Native.FILE_INVALID_FILE_ID && e.FileId != 0 && e.FileId != f.FileId) return "замінено іншим файлом";
                return null;
            }
            return "зник";
        }

        // ───────────────────────── хешування ─────────────────────────

        static FileStream Open(string path)
        {
            SafeFileHandle h = Native.CreateFileW(Native.LongPath(path), GENERIC_READ, Native.FILE_SHARE_ALL, IntPtr.Zero,
                                                  Native.OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
            if (h.IsInvalid) { h.Dispose(); return null; }
            return new FileStream(h, FileAccess.Read, 4096, false);
        }

        static string HashPartial(DuplicateFile f, long size)
        {
            try
            {
                using (var fs = Open(f.Path))
                {
                    if (fs == null) return null;
                    if (fs.Length != size) return null;   // файл змінився після обходу
                    using (var sha = SHA256.Create())
                    {
                        var buf = new byte[PartialBytes];
                        int head = (int)Math.Min(size, PartialBytes);
                        if (!ReadExact(fs, buf, head)) return null;
                        sha.TransformBlock(buf, 0, head, null, 0);
                        if (size > PartialBytes)
                        {
                            long tailStart = Math.Max(PartialBytes, size - PartialBytes);
                            int tail = (int)(size - tailStart);
                            fs.Seek(tailStart, SeekOrigin.Begin);
                            if (!ReadExact(fs, buf, tail)) return null;
                            sha.TransformBlock(buf, 0, tail, null, 0);
                        }
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        return Convert.ToBase64String(sha.Hash);
                    }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        static string HashFull(DuplicateFile f, Func<bool> cancelled, Reporter rep, ref long doneBytes, long totalBytes)
        {
            try
            {
                using (var fs = Open(f.Path))
                {
                    if (fs == null) return null;
                    if (fs.Length != f.Size) return null;
                    using (var sha = SHA256.Create())
                    {
                        var buf = new byte[BufferSize];
                        long read = 0;
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            sha.TransformBlock(buf, 0, n, null, 0);
                            read += n;
                            doneBytes += n;
                            rep.Report("Повне порівняння", doneBytes, totalBytes, f.Path, false);
                            if (cancelled()) return null;
                        }
                        if (read != f.Size) return null;
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        return Convert.ToBase64String(sha.Hash);
                    }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>Не частіше ніж раз на ~100 мс, щоб не засипати UI-потік.</summary>
        sealed class Reporter
        {
            readonly Action<DuplicateProgress> cb;
            int last = Environment.TickCount - 1000;
            public Reporter(Action<DuplicateProgress> cb) { this.cb = cb; }
            public void Report(string phase, long done, long total, string current, bool force)
            {
                if (cb == null) return;
                int now = Environment.TickCount;
                if (!force && unchecked(now - last) < 100) return;
                last = now;
                cb(new DuplicateProgress { Phase = phase, Done = done, Total = total, Current = current });
            }
        }
    }
}
