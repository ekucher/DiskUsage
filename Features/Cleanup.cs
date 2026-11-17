using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DiskUsage
{
    // ───────────────────────────── Безпечне очищення ─────────────────────────────

    enum CleanupAction
    {
        DeleteContents,   // ми самі видаляємо вміст (файли старші за MinAge, без reparse point)
        EmptyRecycleBin,  // SHEmptyRecycleBin
        External,         // UI запускає зовнішній засіб (Command + Arguments)
        Info              // лише інформація (розмір, пояснення); очищення — штатними засобами Windows
    }

    sealed class CleanupItem
    {
        public string Id, Title, Description;
        /// <summary>Папки (вміст видаляється) або окремі файли.</summary>
        public List<string> Paths = new List<string>();
        public CleanupAction Action;
        public bool NeedsAdmin;
        /// <summary>Хоч щось із Paths існує (інакше категорію варто сховати).</summary>
        public bool Exists;
        /// <summary>Розмір на диску (Allocated) усього вмісту; має сенс лише коли SizeKnown.</summary>
        public long Size;
        public long Count;
        /// <summary>Скільки буде звільнено: тільки файли старші за MinAge.</summary>
        public long CleanableSize;
        public long CleanableCount;
        public bool SizeKnown;
        /// <summary>Частину вмісту не вдалося прочитати (немає прав).</summary>
        public bool AccessDenied;
        /// <summary>Готовий до показу статус: «немає доступу — потрібні права адміністратора» тощо; порожній — усе добре.</summary>
        public string Status = "";
        /// <summary>Попередження (наприклад, браузер запущений); коли непорожнє — Clean нічого не видалить.</summary>
        public string Warning = "";
        public string[] BlockingProcesses = new string[0];
        public TimeSpan MinAge = TimeSpan.FromHours(24);
        /// <summary>Розмір орієнтовний (WinSxS: жорсткі посилання).</summary>
        public bool Approximate;
        /// <summary>Для External: що запустити.</summary>
        public string Command = "", Arguments = "";
        public List<string> Alternatives = new List<string>();
    }

    sealed class CleanResult
    {
        public CleanupItem Item;
        /// <summary>Реально звільнено: розмір на диску до мінус після (вимірюється, не припускається).</summary>
        public long Freed;
        public long Deleted;
        /// <summary>Не видалено: файл зайнятий / немає доступу.</summary>
        public long Skipped;
        /// <summary>Не торкалися, бо файл свіжіший за MinAge.</summary>
        public long Recent;
        public long Errors;
        public bool Blocked;
        public bool Cancelled;
        public string Note = "";
    }

    /// <summary>Корені категорій (підміняються в тестах).</summary>
    sealed class CleanupRoots
    {
        public string UserTemp, WinDir, LocalAppData, ProgramData, SystemDrive;
        public bool IncludeRecycleBin = true;
        public bool MeasureWinSxS = true;
        public bool CheckBrowserProcesses = true;

        public static CleanupRoots FromEnvironment()
        {
            string win = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            string temp = Path.GetTempPath();
            return new CleanupRoots
            {
                UserTemp = temp.TrimEnd('\\'),
                WinDir = win.TrimEnd('\\'),
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                SystemDrive = Path.GetPathRoot(win)
            };
        }
    }

    sealed class SweepStats
    {
        public long Total, TotalCount, Cleanable, CleanableCount;
        public long Deleted, Skipped, Recent, Errors, Links, UnreadableDirs;
        public bool RootDenied, AnyRoot;
    }

    static class Cleanup
    {
        public const string DeniedText = "немає доступу — потрібні права адміністратора";

        /// <summary>Прапорці SHEmptyRecycleBin. 0 — оболонка сама спитає підтвердження; UI може додати
        /// SHERB_NOCONFIRMATION (1), SHERB_NOPROGRESSUI (2), SHERB_NOSOUND (4).</summary>
        public static uint RecycleBinFlags = 0;
        public static IntPtr RecycleBinOwner = IntPtr.Zero;

        const uint ATTR_COMPRESSED = 0x800;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFileW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetFileAttributesW(string path, uint attrs);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool RemoveDirectoryW(string path);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        static extern int SHQueryRecycleBinRaw(string rootPath, IntPtr info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
        static extern int SHEmptyRecycleBinRaw(IntPtr hwnd, string rootPath, uint flags);

        public static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        // ───────────── Виявлення ─────────────

        public static List<CleanupItem> Discover(Func<bool> cancelled, Action<string> progress)
        {
            return Discover(CleanupRoots.FromEnvironment(), cancelled, progress);
        }

        public static List<CleanupItem> Discover(CleanupRoots r, Func<bool> cancelled, Action<string> progress)
        {
            if (cancelled == null) cancelled = delegate { return false; };
            if (progress == null) progress = delegate { };
            var list = new List<CleanupItem>();
            string win = r.WinDir, local = r.LocalAppData;

            var userTemp = New("user-temp", "Тимчасові файли користувача",
                "Папка %TEMP%: тимчасові файли програм і встановлювачів. Безпечно: видаляються лише файли старші за 24 години, зайняті пропускаються.",
                CleanupAction.DeleteContents, false, r.UserTemp);
            list.Add(userTemp);

            list.Add(New("win-temp", "Тимчасові файли Windows",
                @"Папка Windows\Temp. Безпечно: видаляються лише файли старші за 24 години, зайняті пропускаються.",
                CleanupAction.DeleteContents, true, Path.Combine(win, "Temp")));

            list.Add(New("sw-download", "Завантажені оновлення Windows",
                @"Windows\SoftwareDistribution\Download: уже завантажені, але не встановлені пакети оновлень. Безпечно: Windows завантажить потрібне знову.",
                CleanupAction.DeleteContents, true, Path.Combine(win, @"SoftwareDistribution\Download")));

            list.Add(New("crash-user", "Дампи збоїв програм",
                @"%LOCALAPPDATA%\CrashDumps: дампи пам'яті аварійно завершених програм. Безпечно, потрібні лише для налагодження.",
                CleanupAction.DeleteContents, false, Path.Combine(local, "CrashDumps")));

            list.Add(New("crash-system", "Системні дампи збоїв",
                @"Windows\Minidump і MEMORY.DMP: дампи синього екрана. Безпечно, якщо ви не аналізуєте збої Windows.",
                CleanupAction.DeleteContents, true, Path.Combine(win, "Minidump"), Path.Combine(win, "MEMORY.DMP")));

            list.Add(New("wer", "Звіти про помилки Windows",
                @"Черги звітів Windows Error Reporting (ProgramData\Microsoft\Windows\WER та профіль користувача). Безпечно.",
                CleanupAction.DeleteContents, true,
                Path.Combine(r.ProgramData, @"Microsoft\Windows\WER\ReportQueue"),
                Path.Combine(r.ProgramData, @"Microsoft\Windows\WER\ReportArchive"),
                Path.Combine(local, @"Microsoft\Windows\WER\ReportQueue"),
                Path.Combine(local, @"Microsoft\Windows\WER\ReportArchive")));

            list.Add(Browser("browser-chrome", "Кеш Google Chrome", "Chrome", new[] { "chrome" },
                Path.Combine(local, @"Google\Chrome\User Data")));
            list.Add(Browser("browser-edge", "Кеш Microsoft Edge", "Edge", new[] { "msedge" },
                Path.Combine(local, @"Microsoft\Edge\User Data")));
            list.Add(Browser("browser-brave", "Кеш Brave", "Brave", new[] { "brave" },
                Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data")));

            var ff = New("browser-firefox", "Кеш Mozilla Firefox",
                "Кеш (cache2) усіх профілів Firefox. Безпечно: сторінки просто завантажаться знову. Спершу закрийте Firefox.",
                CleanupAction.DeleteContents, false);
            ff.MinAge = TimeSpan.Zero;
            ff.BlockingProcesses = new[] { "firefox" };
            AddSubdirs(ff.Paths, Path.Combine(local, @"Mozilla\Firefox\Profiles"), "cache2", false);
            list.Add(ff);

            if (r.IncludeRecycleBin)
            {
                var rb = New("recycle-bin", "Кошик",
                    "Файли, які ви видалили в кошик. Очищення безповоротне: перед ним перегляньте вміст кошика.",
                    CleanupAction.EmptyRecycleBin, false);
                rb.MinAge = TimeSpan.Zero;
                rb.Exists = true;
                list.Add(rb);
            }

            string sysDrive = r.SystemDrive;
            var hib = New("hiberfil", "Файл гібернації (hiberfil.sys)",
                "Зберігає стан пам'яті для гібернації та швидкого запуску. Розмір ≈ 40–75% обсягу ОЗП. Вимкнення гібернації (powercfg /h off) видаляє файл; режим reduced лишає швидкий запуск, але менший файл.",
                CleanupAction.External, true, Path.Combine(sysDrive, "hiberfil.sys"));
            hib.Command = "powercfg.exe"; hib.Arguments = "/h off";
            hib.Alternatives.Add("powercfg.exe /h /type reduced");
            hib.MinAge = TimeSpan.Zero;
            list.Add(hib);

            var sxs = New("winsxs", "Сховище компонентів WinSxS",
                "Старі версії компонентів Windows. Розмір орієнтовний: файли там — жорсткі посилання, «Провідник» теж показує завищене число. Очищення штатне й безпечне, але повільне.",
                CleanupAction.External, true, Path.Combine(win, "WinSxS"));
            sxs.Command = "dism.exe"; sxs.Arguments = "/Online /Cleanup-Image /StartComponentCleanup";
            sxs.Approximate = true; sxs.MinAge = TimeSpan.Zero;
            list.Add(sxs);

            var dod = New("delivery-opt", "Кеш оптимізації доставки",
                "Кеш Windows Update для обміну оновленнями між комп'ютерами. Безпечно очищати.",
                CleanupAction.External, true,
                Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"));
            dod.Command = "powershell.exe";
            dod.Arguments = "-NoProfile -Command \"Delete-DeliveryOptimizationCache -Force\"";
            dod.MinAge = TimeSpan.Zero;
            list.Add(dod);

            var old = New("windows-old", "Попередні версії Windows",
                "Windows.old, $WINDOWS.~BT, $WINDOWS.~WS: залишки після оновлення Windows, дають змогу відкотитися. Видаляти лише через «Очищення диска» (cleanmgr), вручну — не можна.",
                CleanupAction.Info, true,
                Path.Combine(sysDrive, "Windows.old"), Path.Combine(sysDrive, "$WINDOWS.~BT"), Path.Combine(sysDrive, "$WINDOWS.~WS"));
            old.Command = "cleanmgr.exe"; old.Arguments = "/d " + sysDrive.TrimEnd('\\');
            old.MinAge = TimeSpan.Zero;
            list.Add(old);

            var cm = New("cleanmgr", "Очищення диска Windows",
                "Штатна утиліта Windows: оновлення, попередні версії, мініатюри, журнали тощо. Запускається окремим вікном.",
                CleanupAction.External, false);
            cm.Command = "cleanmgr.exe"; cm.Arguments = "/d " + sysDrive.TrimEnd('\\');
            cm.Exists = true;
            list.Add(cm);

            // Вимірювання
            bool admin = IsAdmin();
            foreach (var it in list)
            {
                if (cancelled()) break;
                progress("Вимірювання: " + it.Title);
                if (it.Action == CleanupAction.EmptyRecycleBin) { MeasureRecycleBin(it); continue; }
                if (it.Paths.Count == 0) { it.SizeKnown = false; continue; }
                if (it.Id == "winsxs" && !r.MeasureWinSxS) { it.Exists = Directory.Exists(it.Paths[0]); continue; }

                long cutoff = it.MinAge == TimeSpan.Zero ? long.MaxValue : DateTime.UtcNow.ToFileTimeUtc() - it.MinAge.Ticks;
                var st = new SweepStats();
                HashSet<long> seen = it.Id == "winsxs" ? new HashSet<long>() : null;
                foreach (string p in it.Paths)
                    Sweep(p, false, cutoff, cancelled, progress, st, seen);

                it.Exists = st.AnyRoot;
                it.Size = st.Total; it.Count = st.TotalCount;
                it.CleanableSize = st.Cleanable; it.CleanableCount = st.CleanableCount;
                it.AccessDenied = st.RootDenied || st.UnreadableDirs > 0;
                it.SizeKnown = !(st.RootDenied && st.TotalCount == 0);
                if (st.RootDenied && st.TotalCount == 0)
                    it.Status = admin ? "немає доступу" : DeniedText;
                else if (st.RootDenied || st.UnreadableDirs > 0)
                    it.Status = "частково без доступу" + (admin ? "" : " — потрібні права адміністратора");

                if (it.BlockingProcesses.Length > 0 && r.CheckBrowserProcesses)
                {
                    string running = RunningOf(it.BlockingProcesses);
                    if (running.Length > 0 && it.Exists)
                        it.Warning = "Програма запущена (" + running + ") — закрийте її, інакше кеш не буде очищено.";
                }
            }
            return list;
        }

        static CleanupItem New(string id, string title, string desc, CleanupAction act, bool admin, params string[] paths)
        {
            var it = new CleanupItem { Id = id, Title = title, Description = desc, Action = act, NeedsAdmin = admin };
            it.Paths.AddRange(paths);
            return it;
        }

        static CleanupItem Browser(string id, string title, string name, string[] procs, string userData)
        {
            var it = New(id, title,
                "Кеш " + name + " (Cache_Data, Code Cache, GPUCache усіх профілів). Безпечно: сторінки завантажаться знову, паролі й закладки не зачіпаються. Спершу закрийте браузер.",
                CleanupAction.DeleteContents, false);
            it.MinAge = TimeSpan.Zero;
            it.BlockingProcesses = procs;
            if (Directory.Exists(userData))
            {
                try
                {
                    foreach (string prof in Directory.GetDirectories(userData))
                    {
                        string n = Path.GetFileName(prof);
                        if (n != "Default" && !n.StartsWith("Profile ", StringComparison.Ordinal) && n != "Guest Profile") continue;
                        string[] subs = { @"Cache\Cache_Data", "Code Cache", "GPUCache" };
                        foreach (string s in subs)
                        {
                            string p = Path.Combine(prof, s);
                            if (Directory.Exists(p)) it.Paths.Add(p);
                        }
                    }
                }
                catch (Exception) { }
            }
            return it;
        }

        static void AddSubdirs(List<string> into, string parent, string sub, bool dummy)
        {
            try
            {
                if (!Directory.Exists(parent)) return;
                foreach (string d in Directory.GetDirectories(parent))
                {
                    string p = Path.Combine(d, sub);
                    if (Directory.Exists(p)) into.Add(p);
                }
            }
            catch (Exception) { }
        }

        static string RunningOf(string[] names)
        {
            var found = new List<string>();
            foreach (string n in names)
            {
                Process[] ps = null;
                try { ps = Process.GetProcessesByName(n); } catch (Exception) { }
                if (ps == null) continue;
                if (ps.Length > 0) found.Add(n + ".exe");
                foreach (var p in ps) p.Dispose();
            }
            return string.Join(", ", found.ToArray());
        }

        // ───────────── Кошик ─────────────

        /// <summary>Розмір і кількість об'єктів кошика на всіх дисках; false — не вдалося.</summary>
        public static bool QueryRecycleBin(out long bytes, out long items)
        {
            bytes = 0; items = 0;
            int sizeOffset = IntPtr.Size == 8 ? 8 : 4;
            int numOffset = sizeOffset + 8;
            int structSize = numOffset + 8;
            IntPtr buf = Marshal.AllocHGlobal(structSize);
            try
            {
                for (int i = 0; i < structSize; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.WriteInt32(buf, 0, structSize);
                if (SHQueryRecycleBinRaw(null, buf) != 0) return false;
                bytes = Marshal.ReadInt64(buf, sizeOffset);
                items = Marshal.ReadInt64(buf, numOffset);
                return true;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static void MeasureRecycleBin(CleanupItem it)
        {
            long b, n;
            it.SizeKnown = QueryRecycleBin(out b, out n);
            it.Size = b; it.Count = n; it.CleanableSize = b; it.CleanableCount = n;
            if (!it.SizeKnown) it.Status = "не вдалося дізнатися розмір кошика";
        }

        // ───────────── Очищення ─────────────

        public static CleanResult Clean(CleanupItem item, Func<bool> cancelled, Action<string> progress)
        {
            if (cancelled == null) cancelled = delegate { return false; };
            if (progress == null) progress = delegate { };
            var res = new CleanResult { Item = item };

            switch (item.Action)
            {
                case CleanupAction.External:
                case CleanupAction.Info:
                    res.Note = "Автоматично не очищується. " +
                        (item.Command.Length > 0 ? "Виконайте: " + item.Command + " " + item.Arguments : "Див. опис.");
                    return res;

                case CleanupAction.EmptyRecycleBin:
                    return CleanRecycleBin(item, res, progress);
            }

            if (item.BlockingProcesses.Length > 0)
            {
                string running = RunningOf(item.BlockingProcesses);
                if (running.Length > 0)
                {
                    res.Blocked = true;
                    res.Note = "Пропущено: запущено " + running + ". Закрийте програму й повторіть.";
                    return res;
                }
            }

            long cutoff = item.MinAge == TimeSpan.Zero ? long.MaxValue : DateTime.UtcNow.ToFileTimeUtc() - item.MinAge.Ticks;
            var before = new SweepStats();
            foreach (string p in item.Paths) Sweep(p, false, long.MaxValue, cancelled, progress, before, null);

            var st = new SweepStats();
            foreach (string p in item.Paths)
            {
                if (cancelled()) break;
                progress("Очищення: " + item.Title);
                Sweep(p, true, cutoff, cancelled, progress, st, null);
            }

            var after = new SweepStats();
            foreach (string p in item.Paths) Sweep(p, false, long.MaxValue, delegate { return false; }, progress, after, null);

            res.Freed = Math.Max(0, before.Total - after.Total);
            res.Deleted = st.Deleted; res.Skipped = st.Skipped; res.Recent = st.Recent; res.Errors = st.Errors;
            res.Cancelled = cancelled();

            var sb = new StringBuilder();
            sb.Append("Видалено файлів: " + Display.Num(res.Deleted) + ", звільнено " + Display.Size(res.Freed) + ".");
            if (res.Skipped > 0) sb.Append(" Пропущено (зайняті або немає доступу): " + Display.Num(res.Skipped) + ".");
            if (res.Recent > 0) sb.Append(" Лишено свіжих (молодших за " + (int)item.MinAge.TotalHours + " год): " + Display.Num(res.Recent) + ".");
            if (st.Links > 0) sb.Append(" Посилань (junction/symlink) не чіпали: " + Display.Num(st.Links) + ".");
            if (res.Errors > 0) sb.Append(" Помилок: " + Display.Num(res.Errors) + ".");
            if (st.RootDenied && st.TotalCount == 0) sb.Append(" " + char.ToUpper(DeniedText[0]) + DeniedText.Substring(1) + ".");
            if (res.Cancelled) sb.Append(" Скасовано користувачем.");
            res.Note = sb.ToString();
            return res;
        }

        static CleanResult CleanRecycleBin(CleanupItem item, CleanResult res, Action<string> progress)
        {
            long b0, n0, b1, n1;
            bool known = QueryRecycleBin(out b0, out n0);
            progress("Очищення кошика");
            int hr = SHEmptyRecycleBinRaw(RecycleBinOwner, null, RecycleBinFlags);
            QueryRecycleBin(out b1, out n1);
            res.Freed = known ? Math.Max(0, b0 - b1) : 0;
            res.Deleted = known ? Math.Max(0, n0 - n1) : 0;
            if (hr == 0 || (known && n1 == 0))
                res.Note = "Кошик очищено, звільнено " + Display.Size(res.Freed) + ".";
            else if (known && n1 < n0)
                res.Note = "Кошик очищено частково, звільнено " + Display.Size(res.Freed) + ".";
            else
            {
                res.Note = "Кошик не очищено (" + "HRESULT 0x" + hr.ToString("X8") + "). Можливо, користувач скасував дію.";
                res.Errors = 1;
            }
            return res;
        }

        // ───────────── Обхід: вимірювання або видалення ─────────────

        /// <summary>Обходить target (папку або окремий файл). У режимі delete видаляє файли не новіші за cutoff
        /// (FILETIME UTC); не заходить у reparse point і не видаляє їх; потім прибирає порожні підпапки.</summary>
        internal static void Sweep(string target, bool delete, long cutoff, Func<bool> cancelled, Action<string> progress,
                                   SweepStats st, HashSet<long> seen)
        {
            string startDir; string onlyName = null;
            if (Directory.Exists(target)) startDir = target.EndsWith("\\") ? target : target + "\\";
            else if (File.Exists(target))
            {
                startDir = Path.GetDirectoryName(target);
                if (!startDir.EndsWith("\\")) startDir += "\\";
                onlyName = Path.GetFileName(target);
            }
            else return;
            st.AnyRoot = true;

            var stack = new Stack<string>();
            stack.Push(startDir);
            var dirs = new List<KeyValuePair<string, long>>();
            var entries = new List<DirEntry>();
            bool first = true;
            long tick = 0;

            while (stack.Count > 0 && !cancelled())
            {
                string path = stack.Pop();
                entries.Clear();
                int err = Native.ReadDirectory(path, entries);
                if (err != 0)
                {
                    if (first && err == Native.ERROR_ACCESS_DENIED) st.RootDenied = true;
                    else if (err != Native.ERROR_FILE_NOT_FOUND && err != Native.ERROR_PATH_NOT_FOUND)
                    {
                        if (err == Native.ERROR_ACCESS_DENIED) st.UnreadableDirs++; else st.Errors++;
                    }
                }
                bool isRoot = first;
                first = false;

                foreach (var e in entries)
                {
                    if (isRoot && onlyName != null && !string.Equals(e.Name, onlyName, StringComparison.OrdinalIgnoreCase)) continue;
                    if ((e.Attributes & Native.ATTR_REPARSE) != 0) { st.Links++; continue; }
                    if ((e.Attributes & Native.ATTR_DIRECTORY) != 0)
                    {
                        if (onlyName != null && isRoot) continue;
                        string sub = path + e.Name + "\\";
                        stack.Push(sub);
                        if (delete) dirs.Add(new KeyValuePair<string, long>(sub, e.LastWrite));
                        continue;
                    }

                    if (seen != null && e.FileId > 0 && !seen.Add(e.FileId)) continue;   // жорстке посилання вже пораховано
                    long alloc = Compression.OnDisk(path + e.Name, e);
                    st.Total += alloc; st.TotalCount++;
                    bool old = e.LastWrite == 0 || e.LastWrite <= cutoff;
                    if (!old) { st.Recent++; continue; }
                    st.Cleanable += alloc; st.CleanableCount++;

                    if (delete)
                    {
                        if (DeleteOne(path + e.Name, st)) st.Deleted++;
                        if (progress != null && (++tick % 500) == 0) progress("Видалено файлів: " + Display.Num(st.Deleted));
                    }
                }
            }

            if (delete && !cancelled())
            {
                for (int i = dirs.Count - 1; i >= 0; i--)
                {
                    long lw = dirs[i].Value;
                    if (lw != 0 && lw > cutoff) continue;       // свіжу папку (її може використовувати програма) не чіпаємо
                    RemoveDirectoryW(Native.LongPath(dirs[i].Key.TrimEnd('\\')));   // не вдасться, якщо не порожня — і добре
                }
            }
        }

        static bool DeleteOne(string full, SweepStats st)
        {
            string lp = Native.LongPath(full);
            if (DeleteFileW(lp)) return true;
            int err = Marshal.GetLastWin32Error();
            if (err == Native.ERROR_FILE_NOT_FOUND || err == Native.ERROR_PATH_NOT_FOUND) return false;
            if (err == Native.ERROR_ACCESS_DENIED)
            {
                // Можливо, лише атрибут «тільки читання»
                SetFileAttributesW(lp, Native.ATTR_NORMAL);
                if (DeleteFileW(lp)) return true;
                err = Marshal.GetLastWin32Error();
            }
            if (err == 32 || err == 33 || err == Native.ERROR_ACCESS_DENIED) st.Skipped++;   // зайнятий / немає доступу
            else st.Errors++;
            return false;
        }
    }

    // ───────────────────────────── Стиснення NTFS ─────────────────────────────

    enum CompressionKind { Ntfs, Xpress4K, Xpress8K, Xpress16K, Lzx }

    sealed class ExtEstimate
    {
        public string Ext;
        public long Count, Logical, Allocated;
        /// <summary>Файли, що можуть виграти: більші за кластер і ще не стиснені.</summary>
        public long EligibleCount, EligibleLogical, EligibleAllocated;
        public bool KnownIncompressible;
        public bool Sampled;
        public long SampledBytes;
        /// <summary>Частка розміру після Deflate (1.0 — не стискається).</summary>
        public double Ratio = 1.0;
    }

    sealed class CompressionEstimate
    {
        public string Dir;
        public bool Refused, Cancelled;
        public string Note = "";
        public long Files, TotalLogical, TotalAllocated, AlreadyCompressedAllocated, SampledBytes;
        public long ClusterSize;
        public bool Approximate = true;
        public Dictionary<string, ExtEstimate> ByExt = new Dictionary<string, ExtEstimate>();

        // Поправка Deflate → алгоритм NTFS: LZNT1 слабший за Deflate, LZX трохи кращий. Емпіричні коефіцієнти.
        static double Factor(CompressionKind k)
        {
            switch (k)
            {
                case CompressionKind.Ntfs: return 0.74;
                case CompressionKind.Xpress4K: return 0.82;
                case CompressionKind.Xpress8K: return 0.87;
                case CompressionKind.Xpress16K: return 0.90;
                default: return 1.00;
            }
        }

        /// <summary>Орієнтовна економія місця на диску (байти) для обраного алгоритму.</summary>
        public long Saving(CompressionKind kind)
        {
            double f = Factor(kind), total = 0;
            foreach (var e in ByExt.Values)
            {
                if (e.EligibleCount == 0 || e.Ratio >= 0.97) continue;
                double eff = 1 - (1 - e.Ratio) * f;
                if (eff < 0.05) eff = 0.05;
                double newAlloc = e.EligibleLogical * eff + e.EligibleCount * (ClusterSize / 2.0);
                if (newAlloc < e.EligibleAllocated) total += e.EligibleAllocated - newAlloc;
            }
            return (long)total;
        }
    }

    sealed class CompressResult
    {
        public bool Refused, Cancelled;
        public string Note = "";
        public long Before, After;
        public int ExitCode = -1;
        /// <summary>Реальна економія: розмір на диску до мінус після (від'ємна — файли зросли).</summary>
        public long Saved { get { return Before - After; } }
    }

    static class Compression
    {
        static readonly HashSet<string> Incompressible = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz4", ".cab", ".wim", ".esd",
            ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".avif", ".gif",
            ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac", ".wma",
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".mpg", ".mpeg", ".flv",
            ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub", ".jar", ".apk", ".msix", ".appx", ".nupkg", ".vsix"
        };

        const int Chunk = 64 * 1024;                 // одиниця стиснення NTFS — 16 кластерів ≈ 64 КБ
        const int MaxFilesPerExt = 16;
        const long MaxBytesPerExt = 3L * 1024 * 1024;
        const long MaxBytesTotal = 96L * 1024 * 1024;
        const int CandidatesPerExt = 64;
        const uint ATTR_COMPRESSED = 0x800;
        const uint GENERIC_READ = 0x80000000;

        // ───────────── Перевірка допустимості ─────────────

        static string ExtOfName(string name)
        {
            int dot = name.LastIndexOf('.');
            return (dot <= 0 || dot == name.Length - 1) ? "" : name.Substring(dot).ToLowerInvariant();
        }

        static string Norm(string p)
        {
            string f = Path.GetFullPath(p);
            return f.Length > 3 ? f.TrimEnd('\\') : f;
        }

        static bool Under(string child, string parent)
        {
            if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase)) return true;
            string pp = parent.EndsWith("\\") ? parent : parent + "\\";
            return child.StartsWith(pp, StringComparison.OrdinalIgnoreCase);
        }

        static List<string> ProtectedDirs()
        {
            var l = new List<string>();
            string[] vars = { "SystemRoot", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" };
            foreach (string v in vars)
            {
                string s = Environment.GetEnvironmentVariable(v);
                if (!string.IsNullOrEmpty(s)) l.Add(Norm(s));
            }
            return l;
        }

        /// <summary>true — папку можна стискати; інакше reason пояснює чому ні.</summary>
        public static bool CheckAllowed(string dir, CompressionKind kind, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(dir)) { reason = "Папку не вказано."; return false; }
            string d;
            try { d = Norm(dir); } catch (Exception) { reason = "Некоректний шлях."; return false; }
            if (!Directory.Exists(d)) { reason = "Папку не знайдено."; return false; }

            string fs = Storage.FileSystemName(d);
            if (!string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Стиснення підтримує лише NTFS; файлова система цього тому: " + (fs.Length == 0 ? "невідома" : fs) + ".";
                return false;
            }
            foreach (string p in ProtectedDirs())
            {
                if (Under(d, p) || Under(p, d))
                {
                    reason = "Системні папки (Windows, Program Files) і корінь системного диска стискати не можна: " +
                             "це уповільнить систему й може зламати оновлення. Для системних файлів є штатний CompactOS (compact /compactOS:always).";
                    return false;
                }
            }
            if (kind == CompressionKind.Ntfs)
            {
                long cl; double free;
                if (Storage.ClusterInfo(d, out cl, out free) && cl > 4096)
                {
                    reason = "Класичне стиснення NTFS не працює на томах із кластером більшим за 4 КБ (тут " + Display.Size(cl) +
                             "). Оберіть XPRESS або LZX.";
                    return false;
                }
            }
            return true;
        }

        // ───────────── Вимірювання розміру на диску ─────────────

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetCompressedFileSizeW(string path, out uint high);

        /// <summary>Розмір файлу на диску. Для файлів, стиснених через WOF (XPRESS/LZX, CompactOS), каталог
        /// повертає Allocated = 0, тож справжній розмір питаємо окремо; решта — це Allocated із каталогу.</summary>
        internal static long OnDisk(string fullPath, DirEntry e)
        {
            if (e.Allocated != 0 || e.Logical <= 1024) return e.Allocated;
            uint high; uint low = GetCompressedFileSizeW(Native.LongPath(fullPath), out high);
            if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) return e.Allocated;
            return ((long)high << 32) | low;
        }

        /// <summary>Сума розміру на диску (Allocated) усіх файлів папки, без reparse point.</summary>
        public static long MeasureAllocation(string dir, Func<bool> cancelled, out long files)
        {
            long total = 0, count = 0;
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
                    if ((e.Attributes & Native.ATTR_REPARSE) != 0) continue;
                    if ((e.Attributes & Native.ATTR_DIRECTORY) != 0) stack.Push(path + e.Name + "\\");
                    else { total += OnDisk(path + e.Name, e); count++; }
                }
            }
            files = count;
            return total;
        }

        // ───────────── Оцінка ─────────────

        public static CompressionEstimate Estimate(string dir, Func<bool> cancelled, Action<string> progress)
        {
            if (cancelled == null) cancelled = delegate { return false; };
            if (progress == null) progress = delegate { };
            var est = new CompressionEstimate { Dir = dir };
            string reason;
            if (!CheckAllowed(dir, CompressionKind.Xpress8K, out reason)) { est.Refused = true; est.Note = reason; return est; }

            long cluster = 4096; double free;
            Storage.ClusterInfo(dir, out cluster, out free);
            if (cluster <= 0) cluster = 4096;
            est.ClusterSize = cluster;

            // Прохід 1: статистика по розширеннях + кандидати для вибірки (резервуар, фіксований seed)
            var cand = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var seenEligible = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var rnd = new Random(12345);
            var stack = new Stack<string>();
            stack.Push(dir.EndsWith("\\") ? dir : dir + "\\");
            var entries = new List<DirEntry>();
            long tick = 0;
            while (stack.Count > 0 && !cancelled())
            {
                string path = stack.Pop();
                entries.Clear();
                Native.ReadDirectory(path, entries);
                foreach (var e in entries)
                {
                    if ((e.Attributes & Native.ATTR_REPARSE) != 0) continue;
                    if ((e.Attributes & Native.ATTR_DIRECTORY) != 0) { stack.Push(path + e.Name + "\\"); continue; }
                    long onDisk = OnDisk(path + e.Name, e);
                    est.Files++; est.TotalLogical += e.Logical; est.TotalAllocated += onDisk;
                    string ext = ExtOfName(e.Name);
                    
                    ExtEstimate x;
                    if (!est.ByExt.TryGetValue(ext, out x))
                    {
                        x = new ExtEstimate { Ext = ext, KnownIncompressible = Incompressible.Contains(ext) };
                        est.ByExt[ext] = x;
                    }
                    x.Count++; x.Logical += e.Logical; x.Allocated += onDisk;
                    bool compressed = (e.Attributes & ATTR_COMPRESSED) != 0;
                    if (compressed || (e.Allocated == 0 && onDisk > 0 && onDisk < e.Logical)) { est.AlreadyCompressedAllocated += onDisk; continue; }
                    if (onDisk <= cluster || e.Logical < 4096) continue;   // менше кластера — нема що вигравати
                    x.EligibleCount++; x.EligibleLogical += e.Logical; x.EligibleAllocated += onDisk;
                    if (x.KnownIncompressible) continue;
                    List<string> l;
                    if (!cand.TryGetValue(ext, out l)) { l = new List<string>(); cand[ext] = l; seenEligible[ext] = 0; }
                    int n = ++seenEligible[ext];
                    if (l.Count < CandidatesPerExt) l.Add(path + e.Name);
                    else { int j = rnd.Next(n); if (j < CandidatesPerExt) l[j] = path + e.Name; }
                    if ((++tick % 2000) == 0) progress("Аналіз: " + Display.Num(est.Files) + " файлів");
                }
            }
            if (cancelled()) { est.Cancelled = true; est.Note = "Скасовано."; return est; }

            // Прохід 2: вибірка за розширеннями, найбільш «вагомі» (за розміром) першими
            var order = new List<ExtEstimate>(est.ByExt.Values);
            order.Sort(delegate (ExtEstimate a, ExtEstimate b) { return b.EligibleAllocated.CompareTo(a.EligibleAllocated); });
            long budget = MaxBytesTotal;
            foreach (var x in order)
            {
                if (cancelled()) break;
                List<string> l;
                if (x.KnownIncompressible || x.EligibleCount == 0 || !cand.TryGetValue(x.Ext, out l)) continue;
                if (budget <= 0) break;
                progress("Вибірка: " + (x.Ext.Length == 0 ? "(без розширення)" : x.Ext));
                long read = 0, comp = 0;
                int filesDone = 0;
                foreach (string f in l)
                {
                    if (filesDone >= MaxFilesPerExt || read >= MaxBytesPerExt || budget <= 0 || cancelled()) break;
                    long r, c;
                    if (!SampleFile(f, out r, out c)) continue;
                    read += r; comp += c; budget -= r; filesDone++;
                }
                if (read > 0)
                {
                    x.Sampled = true; x.SampledBytes = read;
                    x.Ratio = Math.Min(1.0, (double)comp / read);
                    est.SampledBytes += read;
                }
            }
            est.Cancelled = cancelled();
            est.Note = "Оцінка орієнтовна: ґрунтується на пробному стисненні невеликих фрагментів (до " +
                       Display.Size(MaxBytesPerExt) + " на тип файлів) алгоритмом Deflate; реальний виграш залежить від алгоритму й може відрізнятися.";
            return est;
        }

        /// <summary>Читає до трьох блоків по 64 КБ (початок, середина, кінець) і стискає кожен окремо — як NTFS.</summary>
        static bool SampleFile(string path, out long read, out long compressed)
        {
            read = 0; compressed = 0;
            try
            {
                using (var h = Native.CreateFileW(Native.LongPath(path), GENERIC_READ, Native.FILE_SHARE_ALL, IntPtr.Zero,
                                                  Native.OPEN_EXISTING, Native.ATTR_NORMAL, IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    using (var fs = new FileStream(h, FileAccess.Read, 4096, false))
                    {
                        long len = fs.Length;
                        if (len <= 0) return false;
                        var offsets = new List<long>();
                        offsets.Add(0);
                        if (len > 2L * Chunk) offsets.Add((len - Chunk) / 2);
                        if (len > 3L * Chunk) offsets.Add(len - Chunk);
                        var buf = new byte[Chunk];
                        foreach (long off in offsets)
                        {
                            fs.Seek(off, SeekOrigin.Begin);
                            int got = 0, n;
                            while (got < Chunk && (n = fs.Read(buf, got, Chunk - got)) > 0) got += n;
                            if (got == 0) continue;
                            var sink = new CountingStream();
                            using (var ds = new DeflateStream(sink, CompressionLevel.Optimal, true)) ds.Write(buf, 0, got);
                            read += got; compressed += Math.Min(sink.Length, got);   // NTFS не зберігає блок більшим за оригінал
                        }
                    }
                }
                return read > 0;
            }
            catch (Exception) { return false; }
        }

        sealed class CountingStream : Stream
        {
            long len;
            public override bool CanRead { get { return false; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { return len; } }
            public override long Position { get { return len; } set { } }
            public override void Flush() { }
            public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
            public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
            public override void SetLength(long v) { }
            public override void Write(byte[] b, int o, int c) { len += c; }
        }

        // ───────────── Стиснення / розпакування через compact.exe ─────────────

        static string ExeSwitch(CompressionKind k)
        {
            switch (k)
            {
                case CompressionKind.Xpress4K: return " /exe:xpress4k";
                case CompressionKind.Xpress8K: return " /exe:xpress8k";
                case CompressionKind.Xpress16K: return " /exe:xpress16k";
                case CompressionKind.Lzx: return " /exe:lzx";
                default: return "";
            }
        }

        public static CompressResult Compress(string dir, CompressionKind kind, Func<bool> cancelled, Action<string> progress)
        {
            return Run(dir, kind, false, cancelled, progress);
        }

        /// <summary>Знімає стиснення: і класичне NTFS, і XPRESS/LZX (два проходи compact /u).</summary>
        public static CompressResult Decompress(string dir, Func<bool> cancelled, Action<string> progress)
        {
            return Run(dir, CompressionKind.Xpress8K, true, cancelled, progress);
        }

        static CompressResult Run(string dir, CompressionKind kind, bool decompress, Func<bool> cancelled, Action<string> progress)
        {
            if (cancelled == null) cancelled = delegate { return false; };
            if (progress == null) progress = delegate { };
            var res = new CompressResult();
            string reason;
            if (!CheckAllowed(dir, decompress ? CompressionKind.Xpress8K : kind, out reason))
            { res.Refused = true; res.Note = reason; return res; }

            string d = Norm(dir);   // без «\» наприкінці, інакше «"C:\x\"» екранує лапку
            long files;
            progress("Вимірювання розміру до операції");
            res.Before = MeasureAllocation(d, cancelled, out files);
            if (cancelled()) { res.Cancelled = true; res.Note = "Скасовано до початку."; return res; }

            string common = " /s:\"" + d + "\" /i /a /q";
            bool ok = true;
            if (decompress)
            {
                ok = RunCompact("/u" + common, cancelled, progress, "Розпакування", res);
                if (ok && !cancelled()) ok = RunCompact("/u" + common + " /exe", cancelled, progress, "Розпакування (XPRESS/LZX)", res);
            }
            else
                ok = RunCompact("/c" + common + ExeSwitch(kind), cancelled, progress, "Стиснення", res);

            res.Cancelled = cancelled();
            progress("Вимірювання розміру після операції");
            res.After = MeasureAllocation(d, delegate { return false; }, out files);

            var sb = new StringBuilder();
            sb.Append(decompress ? "Розпаковано. " : "Стиснення завершено. ");
            sb.Append("На диску було " + Display.Size(res.Before) + ", стало " + Display.Size(res.After) + ", ");
            sb.Append(res.Saved >= 0 ? "звільнено " + Display.Size(res.Saved) : "додатково зайнято " + Display.Size(-res.Saved));
            sb.Append(".");
            if (!ok) sb.Append(" compact.exe не вдалося запустити або він завершився з помилкою (код " + res.ExitCode + ").");
            if (res.Cancelled) sb.Append(" Скасовано: частину файлів уже оброблено.");
            if (!decompress && res.Saved <= 0 && !res.Cancelled) sb.Append(" Виграшу немає: дані, схоже, вже стиснені.");
            res.Note = sb.ToString();
            return res;
        }

        static bool RunCompact(string args, Func<bool> cancelled, Action<string> progress, string what, CompressResult res)
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "compact.exe"),
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            try
            {
                using (var p = new Process { StartInfo = psi })
                {
                    DataReceivedEventHandler drain = delegate { };   // вивід не розбираємо (локалізований), лише спорожнюємо канал
                    p.OutputDataReceived += drain; p.ErrorDataReceived += drain;
                    p.Start();
                    p.BeginOutputReadLine(); p.BeginErrorReadLine();
                    var sw = Stopwatch.StartNew();
                    while (!p.WaitForExit(250))
                    {
                        if (cancelled())
                        {
                            try { p.Kill(); } catch (Exception) { }
                            p.WaitForExit(5000);
                            return false;
                        }
                        progress(what + "… " + (int)sw.Elapsed.TotalSeconds + " с");
                    }
                    p.WaitForExit();   // дочекатися спорожнення потоків виводу
                    res.ExitCode = p.ExitCode;
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                res.Note = "Не вдалося запустити compact.exe: " + ex.Message;
                return false;
            }
        }
    }
}
