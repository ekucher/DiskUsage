using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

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
        /// <summary>Об'єкти, що через підміну шляху опинилися поза коренем категорії (не чіпали).</summary>
        public long Escaped;
        /// <summary>Корінь відхилено (корінь диска, системна папка…) — чому; null — гаразд.</summary>
        public string Refused;
    }

    static class Cleanup
    {
        public const string DeniedText = "немає доступу — потрібні права адміністратора";

        /// <summary>Прапорці SHEmptyRecycleBin. 0 — оболонка сама спитає підтвердження; UI може додати
        /// SHERB_NOCONFIRMATION (1), SHERB_NOPROGRESSUI (2), SHERB_NOSOUND (4).</summary>
        public static uint RecycleBinFlags = 0;
        public static IntPtr RecycleBinOwner = IntPtr.Zero;

        const uint ATTR_COMPRESSED = 0x800;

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

            // Перевірка шляхів: змінні середовища можуть вказувати на корінь диска (TMP=D:\), профіль чи системну папку,
            // а порожній GetFolderPath дає відносний шлях (після перезапуску з правами адміністратора поточна папка — System32)
            foreach (var it in list)
            {
                foreach (string p in it.Paths)
                {
                    string why = PathProblem(p);
                    if (why != null) { Disable(it, why); break; }
                }
            }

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
                if (st.Refused != null) { Disable(it, st.Refused); continue; }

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

            foreach (string p in item.Paths)
            {
                string why = PathProblem(p);
                if (why != null)
                {
                    res.Blocked = true;
                    res.Note = "Відмовлено з міркувань безпеки: " + why + ". Нічого не видалено.";
                    return res;
                }
            }

            long cutoff = item.MinAge == TimeSpan.Zero ? long.MaxValue : DateTime.UtcNow.ToFileTimeUtc() - item.MinAge.Ticks;
            var before = new SweepStats();
            foreach (string p in item.Paths) Sweep(p, false, long.MaxValue, cancelled, progress, before, null);
            if (before.Refused != null)
            {
                res.Blocked = true;
                res.Note = "Відмовлено з міркувань безпеки: " + before.Refused + ". Нічого не видалено.";
                return res;
            }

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
            if (st.Escaped > 0) sb.Append(" Не чіпали через підміну шляху (об'єкт опинився поза категорією): " + Display.Num(st.Escaped) + ".");
            if (st.Refused != null) sb.Append(" Відмовлено з міркувань безпеки: " + st.Refused + ".");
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

        /// <summary>Обходить target (папку або окремий файл). У режимі delete видаляє файли, старші за cutoff (FILETIME UTC;
        /// вік — за найновішим із часів створення, запису й зміни), потім прибирає порожні підпапки. Усе — через перевірені
        /// дескриптори (GuardedFs): у посилання не заходить і не видаляє їх, а файл чи папку, що через підміну шляху
        /// опинилися поза коренем категорії, не чіпає.</summary>
        internal static void Sweep(string target, bool delete, long cutoff, Func<bool> cancelled, Action<string> progress,
                                   SweepStats st, HashSet<long> seen)
        {
            if (!GuardedFs.IsAbsolute(target)) { st.Refused = "шлях не абсолютний (" + target + ")"; return; }
            bool isDir = Directory.Exists(target);
            if (!isDir)
            {
                if (File.Exists(target)) SweepFile(target, delete, cutoff, st, seen);
                return;
            }
            st.AnyRoot = true;

            string rootFinal; int err;
            using (var root = GuardedFs.OpenRoot(target, out rootFinal, out err))
            {
                if (root == null)
                {
                    if (err == Native.ERROR_ACCESS_DENIED) st.RootDenied = true;
                    else if (err != Native.ERROR_FILE_NOT_FOUND && err != Native.ERROR_PATH_NOT_FOUND) st.Errors++;
                    return;
                }
                // Корінь міг виявитися junction'ом на диск чи системну папку — перевіряємо справжній шлях
                string why = RootProblem(rootFinal);
                if (why != null) { st.Refused = why; return; }

                var wc = new WalkCounters();
                var dirs = new List<GuardedEntry>();
                var dirPaths = new List<string>();
                long tick = 0;
                Action<string, GuardedEntry> onFile = delegate(string dir, GuardedEntry e)
                {
                    if (seen != null && e.E.FileId > 0 && !seen.Add(e.E.FileId)) return;   // жорстке посилання вже пораховано
                    string full = GuardedFs.Join(dir, e.E.Name);
                    long alloc = Compression.OnDisk(full, e.E);
                    st.Total += alloc; st.TotalCount++;
                    if (!GuardedFs.IsOld(e.Creation, e.Change, e.E.LastWrite, cutoff)) { st.Recent++; return; }
                    st.Cleanable += alloc; st.CleanableCount++;
                    if (!delete || cancelled()) return;
                    Count(GuardedFs.DeleteFile(full, rootFinal, null, cutoff), st);
                    if (progress != null && (++tick % 500) == 0) progress("Видалено файлів: " + Display.Num(st.Deleted));
                };
                Action<string, GuardedEntry> onSubdir = null;
                if (delete)
                    onSubdir = delegate(string dir, GuardedEntry e) { dirs.Add(e); dirPaths.Add(GuardedFs.Join(dir, e.E.Name)); };

                err = GuardedFs.Walk(root, rootFinal, cancelled, wc, onFile, onSubdir);
                if (err == Native.ERROR_ACCESS_DENIED) st.RootDenied = true;
                else if (err != 0 && err != Native.ERROR_FILE_NOT_FOUND) st.Errors++;
                st.Links += wc.Links; st.Escaped += wc.Escaped; st.UnreadableDirs += wc.UnreadableDirs; st.Errors += wc.Errors;

                if (delete && !cancelled())
                {
                    // Батьківські папки записано раніше за вкладені, тож з кінця — спершу найглибші.
                    // Вік — за часами з переліку (до видалення файлів): свіжу папку (її може використовувати програма) не чіпаємо.
                    for (int i = dirs.Count - 1; i >= 0; i--)
                    {
                        var d = dirs[i];
                        if (!GuardedFs.IsOld(d.Creation, 0, d.E.LastWrite, cutoff)) continue;
                        GuardedFs.RemoveEmptyDir(dirPaths[i], rootFinal, d.Creation);   // непорожня лишиться — і добре
                    }
                }
            }
        }

        static void Count(GuardedFs.Outcome o, SweepStats st)
        {
            switch (o)
            {
                case GuardedFs.Outcome.Deleted: st.Deleted++; break;
                case GuardedFs.Outcome.Busy: st.Skipped++; break;
                case GuardedFs.Outcome.Recent: st.Recent++; break;   // поки обходили, файл оновився
                case GuardedFs.Outcome.Link: st.Links++; break;
                case GuardedFs.Outcome.Escaped: st.Escaped++; break;
                case GuardedFs.Outcome.Error: st.Errors++; break;
            }
        }

        /// <summary>Окремий файл (MEMORY.DMP, hiberfil.sys): розмір — з переліку батьківської папки, видалення — через дескриптор
        /// з перевіркою, що відкрито саме цей файл (справжній шлях збігається), а не щось за підміненою папкою.</summary>
        static void SweepFile(string target, bool delete, long cutoff, SweepStats st, HashSet<long> seen)
        {
            string full;
            try { full = Path.GetFullPath(target); } catch (Exception) { st.Errors++; return; }
            string parent = Path.GetDirectoryName(full), name = Path.GetFileName(full);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)) return;
            var entries = new List<DirEntry>();
            int err = Native.ReadDirectory(parent.EndsWith("\\") ? parent : parent + "\\", entries);
            st.AnyRoot = true;
            DirEntry e = default(DirEntry);
            bool found = false;
            foreach (var x in entries)
                if (string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) { e = x; found = true; break; }
            if (!found)
            {
                if (err == Native.ERROR_ACCESS_DENIED) st.RootDenied = true;
                return;
            }
            if ((e.Attributes & Native.ATTR_DIRECTORY) != 0) return;
            if ((e.Attributes & Native.ATTR_REPARSE) != 0 && e.ReparseTag != Native.TAG_WOF) { st.Links++; return; }
            if (seen != null && e.FileId > 0 && !seen.Add(e.FileId)) return;
            long alloc = Compression.OnDisk(full, e);
            st.Total += alloc; st.TotalCount++;

            // Час створення й зміни — з дескриптора (у переліку FindFirstFile його немає); не вдалося — лише час запису
            long creation = 0, change = 0;
            using (var h = GuardedFs.Open(full, GuardedFs.READ_ATTRIBUTES, GuardedFs.SHARE_ALL, false, out err))
            {
                long w; uint a;
                if (h != null) GuardedFs.Basic(h, out creation, out w, out change, out a);
            }
            if (!GuardedFs.IsOld(creation, change, e.LastWrite, cutoff)) { st.Recent++; return; }
            st.Cleanable += alloc; st.CleanableCount++;
            if (!delete) return;

            // Справжній шлях батьківської папки: файл має лежати саме в ній
            string parentFinal = null;
            using (var ph = GuardedFs.Open(parent, GuardedFs.READ_ATTRIBUTES, GuardedFs.SHARE_ALL, true, out err))
                if (ph != null) parentFinal = GuardedFs.FinalPath(ph);
            if (parentFinal == null) { st.Errors++; return; }
            Count(GuardedFs.DeleteFile(full, null, GuardedFs.Join(parentFinal, name), cutoff), st);
        }

        // ───────────── Перевірка коренів категорій ─────────────

        /// <summary>Чому шлях не годиться як корінь очищення (null — годиться): відносний шлях, корінь диска, а також
        /// профіль користувача, Windows, Program Files, ProgramData, AppData, «Документи» та інші відомі папки
        /// чи будь-який їхній предок. Захищає від TMP=D:\, порожнього %LOCALAPPDATA% тощо.</summary>
        internal static string RootProblem(string path)
        {
            if (string.IsNullOrEmpty(path)) return "шлях порожній";
            if (!GuardedFs.IsAbsolute(path)) return "шлях не абсолютний (" + path + ")";
            string p;
            try { p = Path.GetFullPath(path); } catch (Exception) { return "некоректний шлях (" + path + ")"; }
            if (p.Length > 3) p = p.TrimEnd('\\');
            string root = null;
            try { root = Path.GetPathRoot(p); } catch (Exception) { }
            if (string.IsNullOrEmpty(root) || string.Equals(root.Length > 3 ? root.TrimEnd('\\') : root, p, StringComparison.OrdinalIgnoreCase))
                return "це корінь диска (" + p + ")";
            foreach (string k in KnownFolders())
                if (string.Equals(p, k, StringComparison.OrdinalIgnoreCase) || GuardedFs.IsUnder(k, p))
                    return "це системна чи особиста папка або папка, що її містить (" + p + ")";
            return null;
        }

        static List<string> KnownFolders()
        {
            var raw = new List<string>();
            Environment.SpecialFolder[] sf =
            {
                Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Windows, Environment.SpecialFolder.System,
                Environment.SpecialFolder.SystemX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.Desktop, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
                Environment.SpecialFolder.Favorites, Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.Fonts,
                Environment.SpecialFolder.CommonDocuments, Environment.SpecialFolder.CommonDesktopDirectory
            };
            foreach (var f in sf)
            {
                try { raw.Add(Environment.GetFolderPath(f)); } catch (Exception) { }
            }
            string[] vars = { "SystemRoot", "windir", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData",
                              "ALLUSERSPROFILE", "USERPROFILE", "PUBLIC", "OneDrive", "OneDriveConsumer", "OneDriveCommercial" };
            foreach (string v in vars) raw.Add(Environment.GetEnvironmentVariable(v));
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (GuardedFs.IsAbsolute(profile))
            {
                raw.Add(Path.Combine(profile, "Downloads"));
                raw.Add(Path.GetDirectoryName(profile.TrimEnd('\\')));   // C:\Users
            }
            var list = new List<string>();
            foreach (string s in raw)
            {
                if (!GuardedFs.IsAbsolute(s)) continue;
                try
                {
                    string f = Path.GetFullPath(s);
                    list.Add(f.Length > 3 ? f.TrimEnd('\\') : f);
                }
                catch (Exception) { }
            }
            return list;
        }

        /// <summary>Чи годиться шлях категорії: папка — RootProblem; окремий файл — лише абсолютний шлях.</summary>
        static string PathProblem(string p)
        {
            if (!GuardedFs.IsAbsolute(p)) return "шлях не абсолютний (" + (string.IsNullOrEmpty(p) ? "порожній" : p) + ")";
            if (File.Exists(p) && !Directory.Exists(p)) return null;
            return RootProblem(p);
        }

        /// <summary>Вимикає категорію з видимим поясненням: замість очищення — лише інформація.</summary>
        static void Disable(CleanupItem it, string why)
        {
            if (it.Action == CleanupAction.DeleteContents) it.Action = CleanupAction.Info;
            it.Paths.Clear();
            it.Exists = true;
            it.SizeKnown = false;
            it.Status = "вимкнено з міркувань безпеки: " + why;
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

        /// <summary>true — папку можна стискати; інакше reason пояснює чому ні. Перевіряє і вказаний, і справжній шлях
        /// (папка може бути junction'ом на системну).</summary>
        public static bool CheckAllowed(string dir, CompressionKind kind, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(dir)) { reason = "Папку не вказано."; return false; }
            string d;
            try { d = Norm(dir); } catch (Exception) { reason = "Некоректний шлях."; return false; }
            if (!GuardedFs.IsAbsolute(d)) { reason = "Некоректний шлях."; return false; }
            if (!Directory.Exists(d)) { reason = "Папку не знайдено."; return false; }
            string fin;
            int err;
            using (var h = GuardedFs.OpenRoot(d, out fin, out err)) { }
            if (fin == null) { reason = "Не вдалося відкрити папку (код " + err + ")."; return false; }

            string fs = Storage.FileSystemName(fin);   // справжній шлях: junction міг вести на інший том
            if (!string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Стиснення підтримує лише NTFS; файлова система цього тому: " + (fs.Length == 0 ? "невідома" : fs) + ".";
                return false;
            }
            foreach (string p in ProtectedDirs())
            {
                if (Under(d, p) || Under(p, d) || Under(fin, p) || Under(p, fin))
                {
                    reason = "Системні папки (Windows, Program Files) і корінь системного диска стискати не можна: " +
                             "це уповільнить систему й може зламати оновлення. Для системних файлів є штатний CompactOS (compact /compactOS:always).";
                    return false;
                }
            }
            if (kind == CompressionKind.Ntfs)
            {
                long cl; double free;
                if (Storage.ClusterInfo(fin, out cl, out free) && cl > 4096)
                {
                    reason = "Класичне стиснення NTFS не працює на томах із кластером більшим за 4 КБ (тут " + Display.Size(cl) +
                             "). Оберіть XPRESS або LZX.";
                    return false;
                }
            }
            return true;
        }

        // ───────────── Вимірювання розміру на диску ─────────────

        /// <summary>Розмір файлу на диску з урахуванням стиснення WOF (XPRESS/LZX, CompactOS): див. Native.OnDiskSize.</summary>
        internal static long OnDisk(string fullPath, DirEntry e)
        {
            return Native.OnDiskSize(fullPath, e);
        }

        /// <summary>Обходить файли папки тим самим перевіреним обходом, що й стиснення (GuardedFs.Walk): без посилань
        /// і без того, що через підміну опинилося поза папкою. false — корінь не вдалося відкрити.</summary>
        static bool WalkFiles(string dir, Func<bool> cancelled, WalkCounters wc, Action<string, GuardedEntry> onFile,
                              Action<string, GuardedEntry> onSubdir, out string rootFinal)
        {
            int err;
            using (var root = GuardedFs.OpenRoot(dir, out rootFinal, out err))
            {
                if (root == null) return false;
                GuardedFs.Walk(root, rootFinal, cancelled, wc, onFile, onSubdir);
                return true;
            }
        }

        /// <summary>Сума розміру на диску (Allocated) усіх файлів папки — того самого набору, який обробляє стиснення.</summary>
        public static long MeasureAllocation(string dir, Func<bool> cancelled, out long files)
        {
            long total = 0, count = 0;
            string fin;
            WalkFiles(dir, cancelled, new WalkCounters(), delegate(string d, GuardedEntry e)
            {
                total += OnDisk(GuardedFs.Join(d, e.E.Name), e.E);
                count++;
            }, null, out fin);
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
            long tick = 0;
            string rootFinal;
            WalkFiles(dir, cancelled, new WalkCounters(), delegate(string path, GuardedEntry ge)
            {
                DirEntry e = ge.E;
                string full = GuardedFs.Join(path, e.Name);
                long onDisk = OnDisk(full, e);
                est.Files++; est.TotalLogical += e.Logical; est.TotalAllocated += onDisk;
                string ext = ExtOfName(e.Name);

                ExtEstimate x;
                if (!est.ByExt.TryGetValue(ext, out x))
                {
                    x = new ExtEstimate { Ext = ext, KnownIncompressible = Incompressible.Contains(ext) };
                    est.ByExt[ext] = x;
                }
                x.Count++; x.Logical += e.Logical; x.Allocated += onDisk;
                if ((++tick % 2000) == 0) progress("Аналіз: " + Display.Num(est.Files) + " файлів");
                bool compressed = (e.Attributes & ATTR_COMPRESSED) != 0;
                if (compressed || (e.Allocated == 0 && onDisk > 0 && onDisk < e.Logical)) { est.AlreadyCompressedAllocated += onDisk; return; }
                if (onDisk <= cluster || e.Logical < 4096) return;   // менше кластера — нема що вигравати
                x.EligibleCount++; x.EligibleLogical += e.Logical; x.EligibleAllocated += onDisk;
                if (x.KnownIncompressible) return;
                List<string> l;
                if (!cand.TryGetValue(ext, out l)) { l = new List<string>(); cand[ext] = l; seenEligible[ext] = 0; }
                int n = ++seenEligible[ext];
                if (l.Count < CandidatesPerExt) l.Add(full);
                else { int j = rnd.Next(n); if (j < CandidatesPerExt) l[j] = full; }
            }, null, out rootFinal);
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

        // ───────────── Стиснення / розпакування (FSCTL через перевірені дескриптори) ─────────────
        // Раніше тут був compact.exe /s: він сам обходить дерево й заходить у junction (перевірявся лише корінь), а корінь
        // диска в /s:"Q:\" ламав лапки. Тепер обходимо самі (GuardedFs.Walk) і стискаємо кожен файл через його дескриптор,
        // відкритий без переходу за посиланням і перевірений на розташування під коренем.

        const uint FSCTL_SET_COMPRESSION = 0x9C040, FSCTL_SET_EXTERNAL_BACKING = 0x9030C, FSCTL_DELETE_EXTERNAL_BACKING = 0x90314;
        const int ERROR_OBJECT_NOT_EXTERNALLY_BACKED = 342, ERROR_COMPRESSION_NOT_BENEFICIAL = 344;
        const int RESULT_LINK = -2, RESULT_ESCAPED = -3, RESULT_NOT_BENEFICIAL = -4, RESULT_ALREADY = -5;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, IntPtr outBuf, int outSize,
                                           out int returned, IntPtr overlapped);

        static int Ioctl(SafeFileHandle h, uint code, byte[] input)
        {
            int ret;
            if (DeviceIoControl(h, code, input, input == null ? 0 : input.Length, IntPtr.Zero, 0, out ret, IntPtr.Zero)) return 0;
            return Marshal.GetLastWin32Error();
        }

        /// <summary>COMPRESSION_FORMAT_NONE (0) або COMPRESSION_FORMAT_DEFAULT (1).</summary>
        static int SetNtfsCompression(SafeFileHandle h, bool on)
        {
            return Ioctl(h, FSCTL_SET_COMPRESSION, new byte[] { (byte)(on ? 1 : 0), 0 });
        }

        /// <summary>WOF_EXTERNAL_INFO {Version 1, Provider 2 = FILE} + FILE_PROVIDER_EXTERNAL_INFO_V1 {Version 1, Algorithm, Flags 0}.</summary>
        static int SetWof(SafeFileHandle h, CompressionKind k)
        {
            int algo = k == CompressionKind.Xpress4K ? 0 : k == CompressionKind.Lzx ? 1 : k == CompressionKind.Xpress8K ? 2 : 3;
            var b = new byte[20];
            b[0] = 1; b[4] = 2; b[8] = 1; b[12] = (byte)algo;
            return Ioctl(h, FSCTL_SET_EXTERNAL_BACKING, b);
        }

        /// <summary>Стискає або розпаковує один файл. 0 — гаразд; RESULT_* або код Win32.</summary>
        static int ProcessFile(string path, string rootFinal, CompressionKind kind, bool decompress)
        {
            // Спершу дескриптор лише для атрибутів (не конфліктує з чужими відкриттями): перевіряємо, що це не посилання
            // і що файл під коренем. Робочий дескриптор — ReOpenFile того самого об'єкта.
            int err;
            SafeFileHandle hv = GuardedFs.Open(path, GuardedFs.READ_ATTRIBUTES, GuardedFs.SHARE_ALL, false, out err);
            if (hv == null) return err;
            using (hv)
            {
                uint a, t;
                if (!GuardedFs.TagInfo(hv, out a, out t)) return Marshal.GetLastWin32Error();
                if ((a & Native.ATTR_DIRECTORY) != 0) return RESULT_LINK;
                if ((a & Native.ATTR_REPARSE) != 0 && t != Native.TAG_WOF) return RESULT_LINK;
                if (!GuardedFs.IsUnder(GuardedFs.FinalPath(hv), rootFinal)) return RESULT_ESCAPED;
                bool ntfsCompressed = (a & ATTR_COMPRESSED) != 0;
                if (!decompress && kind == CompressionKind.Ntfs && ntfsCompressed) return RESULT_ALREADY;

                // FSCTL_SET_COMPRESSION вимагає запису даних; WOF і його зняття обходяться читанням.
                // Атрибут «тільки читання» на час операції знімаємо й потім повертаємо (як compact).
                bool ntfsOp = decompress ? ntfsCompressed : (kind == CompressionKind.Ntfs || ntfsCompressed);
                SafeFileHandle wa = null;
                try
                {
                    if (ntfsOp && (a & 0x1) != 0)
                    {
                        wa = GuardedFs.ReOpen(hv, GuardedFs.READ_ATTRIBUTES | GuardedFs.WRITE_ATTRIBUTES, GuardedFs.SHARE_ALL, out err);
                        if (wa == null) return err;
                        if (!GuardedFs.SetAttributes(wa, a & ~0x1u)) return Marshal.GetLastWin32Error();
                    }
                    // Чужий запис під час стиснення не допускаємо: спільний доступ — лише читання й видалення
                    uint access = GuardedFs.READ_DATA | GuardedFs.READ_ATTRIBUTES | (ntfsOp ? GuardedFs.WRITE_DATA : 0);
                    SafeFileHandle h = GuardedFs.ReOpen(hv, access, GuardedFs.SHARE_READ | GuardedFs.SHARE_DELETE, out err);
                    if (h == null && !ntfsOp)
                        h = GuardedFs.ReOpen(hv, access | GuardedFs.WRITE_DATA, GuardedFs.SHARE_READ | GuardedFs.SHARE_DELETE, out err);
                    if (h == null) return err;
                    using (h) return Apply(h, kind, decompress, ntfsCompressed);
                }
                finally
                {
                    if (wa != null) { GuardedFs.SetAttributes(wa, a); wa.Dispose(); }
                }
            }
        }

        static int Apply(SafeFileHandle h, CompressionKind kind, bool decompress, bool ntfsCompressed)
        {
            if (decompress)
            {
                int r = Ioctl(h, FSCTL_DELETE_EXTERNAL_BACKING, null);
                if (r != 0 && r != ERROR_OBJECT_NOT_EXTERNALLY_BACKED) return r;
                return ntfsCompressed ? SetNtfsCompression(h, false) : 0;
            }
            if (kind == CompressionKind.Ntfs)
            {
                Ioctl(h, FSCTL_DELETE_EXTERNAL_BACKING, null);   // файл міг бути стиснений WOF; не був — байдуже
                return SetNtfsCompression(h, true);
            }
            if (ntfsCompressed)
            {
                int r = SetNtfsCompression(h, false);
                if (r != 0) return r;
            }
            int w = SetWof(h, kind);
            return w == ERROR_COMPRESSION_NOT_BENEFICIAL ? RESULT_NOT_BENEFICIAL : w;
        }

        /// <summary>Атрибут «стискати нові файли» для папки (лише класичне NTFS; так робив і compact /s).</summary>
        static void ProcessDir(string path, string rootFinal, bool allowRoot, bool on)
        {
            int err;
            using (SafeFileHandle h = GuardedFs.Open(path, GuardedFs.READ_DATA | GuardedFs.WRITE_DATA | GuardedFs.READ_ATTRIBUTES,
                                                     GuardedFs.SHARE_ALL, false, out err))
            {
                if (h == null) return;
                uint a, t;
                if (!GuardedFs.TagInfo(h, out a, out t) || (a & Native.ATTR_DIRECTORY) == 0 || (a & Native.ATTR_REPARSE) != 0) return;
                string fin = GuardedFs.FinalPath(h);
                bool inside = GuardedFs.IsUnder(fin, rootFinal) || (allowRoot && string.Equals(fin, rootFinal, StringComparison.OrdinalIgnoreCase));
                if (!inside) return;
                if (((a & ATTR_COMPRESSED) != 0) != on) SetNtfsCompression(h, on);
            }
        }

        public static CompressResult Compress(string dir, CompressionKind kind, Func<bool> cancelled, Action<string> progress)
        {
            return Run(dir, kind, false, cancelled, progress);
        }

        /// <summary>Знімає стиснення: і класичне NTFS, і XPRESS/LZX.</summary>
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

            string d = Norm(dir);
            long files;
            progress("Вимірювання розміру до операції");
            res.Before = MeasureAllocation(d, cancelled, out files);
            if (cancelled()) { res.Cancelled = true; res.Note = "Скасовано до початку."; return res; }

            string what = decompress ? "Розпакування" : "Стиснення";
            bool dirAttr = decompress || kind == CompressionKind.Ntfs;
            long done = 0, busy = 0, notBeneficial = 0, already = 0, errors = 0, escaped = 0;
            int lastError = 0;
            var wc = new WalkCounters();
            string rootFinal = null;
            var sw = Stopwatch.StartNew();
            int lastTick = Environment.TickCount - 1000;
            bool opened;
            {
                int err;
                using (var root = GuardedFs.OpenRoot(d, out rootFinal, out err))
                {
                    opened = root != null;
                    if (opened)
                    {
                        string rf = rootFinal;
                        GuardedFs.Walk(root, rf, cancelled, wc, delegate(string path, GuardedEntry e)
                        {
                            if (cancelled()) return;
                            int r = ProcessFile(GuardedFs.Join(path, e.E.Name), rf, kind, decompress);
                            if (r == 0) done++;
                            else if (r == RESULT_NOT_BENEFICIAL) notBeneficial++;
                            else if (r == RESULT_ALREADY) already++;
                            else if (r == RESULT_LINK) wc.Links++;
                            else if (r == RESULT_ESCAPED) escaped++;
                            else if (r == Native.ERROR_FILE_NOT_FOUND || r == Native.ERROR_PATH_NOT_FOUND) { }
                            else if (r == Native.ERROR_ACCESS_DENIED || r == GuardedFs.ERROR_SHARING_VIOLATION || r == GuardedFs.ERROR_LOCK_VIOLATION) busy++;
                            else { errors++; lastError = r; }
                            int now = Environment.TickCount;
                            if (unchecked(now - lastTick) >= 250)
                            {
                                lastTick = now;
                                progress(what + "… " + Display.Num(done + notBeneficial + already) + " файлів, " + (int)sw.Elapsed.TotalSeconds + " с");
                            }
                        }, dirAttr ? (Action<string, GuardedEntry>)delegate(string path, GuardedEntry e)
                        {
                            if (!cancelled()) ProcessDir(GuardedFs.Join(path, e.E.Name), rf, false, !decompress);
                        } : null);
                        if (dirAttr && !cancelled()) ProcessDir(rf, rf, true, !decompress);
                    }
                }
            }

            res.Cancelled = cancelled();
            progress("Вимірювання розміру після операції");
            res.After = MeasureAllocation(d, delegate { return false; }, out files);

            var sb = new StringBuilder();
            sb.Append(decompress ? "Розпаковано. " : "Стиснення завершено. ");
            sb.Append("На диску було " + Display.Size(res.Before) + ", стало " + Display.Size(res.After) + ", ");
            sb.Append(res.Saved >= 0 ? "звільнено " + Display.Size(res.Saved) : "додатково зайнято " + Display.Size(-res.Saved));
            sb.Append(".");
            if (!opened) sb.Append(" Не вдалося відкрити папку.");
            sb.Append(" Оброблено файлів: " + Display.Num(done) + ".");
            if (already > 0) sb.Append(" Уже стиснені: " + Display.Num(already) + ".");
            if (notBeneficial > 0) sb.Append(" Без виграшу (лишено як є): " + Display.Num(notBeneficial) + ".");
            if (busy > 0) sb.Append(" Пропущено (зайняті або немає доступу): " + Display.Num(busy) + ".");
            if (wc.Links > 0) sb.Append(" Посилань (junction/symlink) не чіпали: " + Display.Num(wc.Links) + ".");
            if (escaped + wc.Escaped > 0) sb.Append(" Не чіпали через підміну шляху (об'єкт опинився поза папкою): " + Display.Num(escaped + wc.Escaped) + ".");
            if (wc.UnreadableDirs > 0) sb.Append(" Папок без доступу: " + Display.Num(wc.UnreadableDirs) + ".");
            if (errors + wc.Errors > 0) sb.Append(" Помилок: " + Display.Num(errors + wc.Errors) + (lastError != 0 ? " (остання — код " + lastError + ")" : "") + ".");
            if (res.Cancelled) sb.Append(" Скасовано: частину файлів уже оброблено.");
            if (!decompress && res.Saved <= 0 && !res.Cancelled) sb.Append(" Виграшу немає: дані, схоже, вже стиснені.");
            res.Note = sb.ToString();
            return res;
        }
    }

    // ───────────────────────────── Обхід і зміни лише через перевірені дескриптори ─────────────────────────────

    /// <summary>Запис папки, прочитаний через дескриптор: поля DirEntry плюс час створення й зміни метаданих.</summary>
    struct GuardedEntry
    {
        public DirEntry E;
        public long Creation, Change;

        public bool IsDir { get { return (E.Attributes & Native.ATTR_DIRECTORY) != 0; } }

        /// <summary>Reparse point (junction, symlink, точка монтування тощо). Файл, стиснений WOF, — звичайний файл.</summary>
        public bool IsLink
        {
            get
            {
                if ((E.Attributes & Native.ATTR_REPARSE) == 0) return false;
                return IsDir || E.ReparseTag != Native.TAG_WOF;
            }
        }
    }

    sealed class WalkCounters
    {
        /// <summary>Посилання (junction/symlink), у які не заходили й яких не чіпали.</summary>
        public long Links;
        /// <summary>Об'єкти, що на момент відкриття опинилися поза коренем (підміна шляху посиланням).</summary>
        public long Escaped;
        public long UnreadableDirs, Errors;
    }

    /// <summary>Обхід дерева і зміни файлів без TOCTOU: кожну папку й кожен файл відкриваємо без переходу за reparse point
    /// (FILE_FLAG_OPEN_REPARSE_POINT), перевіряємо через дескриптор, що це не посилання і що справжній шлях
    /// (GetFinalPathNameByHandle) усе ще лежить під коренем, і лише тоді читаємо чи змінюємо — через той самий дескриптор.
    /// Підміна папки на junction між переліком і дією дає або посилання (не чіпаємо), або шлях поза коренем (не чіпаємо).</summary>
    static class GuardedFs
    {
        public const uint READ_DATA = 0x1, WRITE_DATA = 0x2, READ_ATTRIBUTES = 0x80, WRITE_ATTRIBUTES = 0x100, DELETE = 0x10000;
        const uint SYNCHRONIZE = 0x100000;
        public const uint SHARE_READ = 0x1, SHARE_DELETE = 0x4, SHARE_ALL = 0x7;
        const uint OPEN_REPARSE_POINT = 0x00200000, BACKUP_SEMANTICS = 0x02000000;
        const int FileBasicInfo = 0, FileDispositionInfo = 4, FileAttributeTagInfo = 9,
                  FileIdBothDirectoryInfo = 10, FileFullDirectoryInfo = 14, FileDispositionInfoEx = 21;
        const int BufSize = 64 * 1024;
        public const int ERROR_SHARING_VIOLATION = 32, ERROR_LOCK_VIOLATION = 33;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, IntPtr buffer, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, IntPtr buffer, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint size, uint flags);

        /// <summary>Повний шлях з літерою диска або UNC (а не «C:x» чи відносний).</summary>
        public static bool IsAbsolute(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            if (p.StartsWith(@"\\")) return p.Length > 2;
            return p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && p[2] == '\\';
        }

        /// <summary>child лежить усередині root (строго, не збігається з ним); без урахування регістру.</summary>
        public static bool IsUnder(string child, string root)
        {
            if (child == null || root == null) return false;
            string r = root.TrimEnd('\\') + "\\";
            return child.Length > r.Length && child.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        public static string Join(string dir, string name)
        {
            return dir.EndsWith("\\") ? dir + name : dir + "\\" + name;
        }

        /// <summary>Відкриває файл чи папку. follow = false — не переходити за reparse point останньої ланки шляху.
        /// null — не вдалося, err — код Win32.</summary>
        public static SafeFileHandle Open(string path, uint access, uint share, bool follow, out int err)
        {
            SafeFileHandle h = Native.CreateFileW(Native.LongPath(path), access | SYNCHRONIZE, share, IntPtr.Zero, Native.OPEN_EXISTING,
                                                  BACKUP_SEMANTICS | (follow ? 0 : OPEN_REPARSE_POINT), IntPtr.Zero);
            if (!h.IsInvalid) { err = 0; return h; }
            err = Marshal.GetLastWin32Error();
            h.Dispose();
            return null;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern SafeFileHandle ReOpenFile(SafeFileHandle h, uint access, uint share, uint flags);

        /// <summary>Ще один дескриптор того самого вже відкритого (і перевіреного) об'єкта — шлях повторно не розбирається.</summary>
        public static SafeFileHandle ReOpen(SafeFileHandle h, uint access, uint share, out int err)
        {
            SafeFileHandle r = ReOpenFile(h, access | SYNCHRONIZE, share, BACKUP_SEMANTICS | OPEN_REPARSE_POINT);
            if (!r.IsInvalid) { err = 0; return r; }
            err = Marshal.GetLastWin32Error();
            r.Dispose();
            return null;
        }

        /// <summary>Змінює звичайні атрибути (тільки читання, прихований…) через дескриптор із WRITE_ATTRIBUTES; часи не чіпає.</summary>
        public static bool SetAttributes(SafeFileHandle h, uint attrs)
        {
            const uint Settable = 0x1 | 0x2 | 0x4 | 0x20 | 0x100 | 0x1000 | 0x2000;   // READONLY HIDDEN SYSTEM ARCHIVE TEMPORARY OFFLINE NOT_CONTENT_INDEXED
            attrs &= Settable;
            if (attrs == 0) attrs = Native.ATTR_NORMAL;
            IntPtr b = Marshal.AllocHGlobal(40);
            try
            {
                for (int i = 0; i < 40; i += 4) Marshal.WriteInt32(b, i, 0);   // нульові часи — «не змінювати»
                Marshal.WriteInt32(b, 32, (int)attrs);
                return SetFileInformationByHandle(h, FileBasicInfo, b, 40);
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        public static bool TagInfo(SafeFileHandle h, out uint attrs, out uint tag)
        {
            attrs = 0; tag = 0;
            IntPtr b = Marshal.AllocHGlobal(8);
            try
            {
                if (!GetFileInformationByHandleEx(h, FileAttributeTagInfo, b, 8)) return false;
                attrs = (uint)Marshal.ReadInt32(b, 0);
                tag = (uint)Marshal.ReadInt32(b, 4);
                return true;
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        /// <summary>Час створення, запису, зміни метаданих (FILETIME UTC) і атрибути — з дескриптора.</summary>
        public static bool Basic(SafeFileHandle h, out long creation, out long write, out long change, out uint attrs)
        {
            creation = write = change = 0; attrs = 0;
            IntPtr b = Marshal.AllocHGlobal(40);
            try
            {
                if (!GetFileInformationByHandleEx(h, FileBasicInfo, b, 40)) return false;
                creation = Marshal.ReadInt64(b, 0);
                write = Marshal.ReadInt64(b, 16);
                change = Marshal.ReadInt64(b, 24);
                attrs = (uint)Marshal.ReadInt32(b, 32);
                return true;
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        /// <summary>Справжній шлях відкритого об'єкта (посилання розкрито) без префікса \\?\ і без «\» наприкінці; null — не вдалося.</summary>
        public static string FinalPath(SafeFileHandle h)
        {
            var sb = new StringBuilder(520);
            uint n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
            if (n == 0) return null;
            if (n >= sb.Capacity)
            {
                sb = new StringBuilder((int)n + 2);
                n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                if (n == 0 || n >= sb.Capacity) return null;
            }
            string p = sb.ToString(0, (int)n);
            if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p.Substring(8);
            else if (p.StartsWith(@"\\?\") && p.Length >= 6 && p[5] == ':') p = p.Substring(4);
            if (p.Length > 3) p = p.TrimEnd('\\');
            return p;
        }

        /// <summary>Читає вміст папки через уже відкритий дескриптор. 0 або код Win32.</summary>
        public static int List(SafeFileHandle h, List<GuardedEntry> entries)
        {
            IntPtr buf = Marshal.AllocHGlobal(BufSize);
            try
            {
                int cls = FileIdBothDirectoryInfo;
                bool first = true;
                while (true)
                {
                    if (!GetFileInformationByHandleEx(h, cls, buf, BufSize))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == Native.ERROR_NO_MORE_FILES) return 0;
                        // ФС не знає FileIdBothDirectoryInfo — беремо клас без FileId
                        if (first && cls == FileIdBothDirectoryInfo && (err == 1 || err == 50 || err == 87 || err == 124))
                        {
                            cls = FileFullDirectoryInfo;
                            continue;
                        }
                        return err;
                    }
                    first = false;
                    Parse(buf, cls == FileIdBothDirectoryInfo, entries);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // FILE_ID_BOTH_DIR_INFO і FILE_FULL_DIR_INFO збігаються до EaSize; ім'я — з 104 і з 68 відповідно
        static void Parse(IntPtr buf, bool idBoth, List<GuardedEntry> entries)
        {
            int offset = 0;
            while (true)
            {
                IntPtr p = buf + offset;
                int next = Marshal.ReadInt32(p, 0);
                int nameBytes = Marshal.ReadInt32(p, 60);
                string name = Marshal.PtrToStringUni(p + (idBoth ? 104 : 68), nameBytes / 2);
                if (name != "." && name != "..")
                {
                    var e = new GuardedEntry
                    {
                        Creation = Marshal.ReadInt64(p, 8),
                        Change = Marshal.ReadInt64(p, 32)
                    };
                    e.E = new DirEntry
                    {
                        Name = name,
                        LastWrite = Marshal.ReadInt64(p, 24),
                        Logical = Marshal.ReadInt64(p, 40),
                        Allocated = Marshal.ReadInt64(p, 48),
                        Attributes = (uint)Marshal.ReadInt32(p, 56),
                        ReparseTag = (uint)Marshal.ReadInt32(p, 64),
                        FileId = idBoth ? Marshal.ReadInt64(p, 96) : 0
                    };
                    entries.Add(e);
                }
                if (next == 0) return;
                offset += next;
            }
        }

        /// <summary>Відкриває корінь обходу (з переходом за посиланням: саму папку могли перенести junction'ом)
        /// і повертає його справжній шлях. null — не вдалося (err — код Win32; ERROR_DIRECTORY, якщо це не папка).</summary>
        public static SafeFileHandle OpenRoot(string dir, out string rootFinal, out int err)
        {
            rootFinal = null;
            SafeFileHandle h = Open(dir, READ_DATA | READ_ATTRIBUTES, SHARE_ALL, true, out err);
            if (h == null) return null;
            uint a, t;
            if (!TagInfo(h, out a, out t) || (a & Native.ATTR_DIRECTORY) == 0) { h.Dispose(); err = 267; return null; }
            rootFinal = FinalPath(h);
            if (rootFinal == null) { err = Marshal.GetLastWin32Error(); if (err == 0) err = 1; h.Dispose(); return null; }
            return h;
        }

        /// <summary>Обходить дерево під уже відкритим коренем. onFile(папка, запис) — для файлів (разом зі стисненими WOF),
        /// onSubdir(папка, запис) — для підпапок, які буде прочитано. Посилань не обходить і не передає.
        /// Повертає код помилки читання самого кореня (0 — гаразд).</summary>
        public static int Walk(SafeFileHandle rootHandle, string rootFinal, Func<bool> cancelled, WalkCounters wc,
                               Action<string, GuardedEntry> onFile, Action<string, GuardedEntry> onSubdir)
        {
            var stack = new Stack<string>();
            var entries = new List<GuardedEntry>();
            int rootErr = List(rootHandle, entries);
            Dispatch(rootFinal, entries, stack, wc, onFile, onSubdir);
            while (stack.Count > 0 && !cancelled())
            {
                string dir = stack.Pop();
                int err;
                using (SafeFileHandle h = Open(dir, READ_DATA | READ_ATTRIBUTES, SHARE_ALL, false, out err))
                {
                    if (h == null)
                    {
                        if (err == Native.ERROR_ACCESS_DENIED) wc.UnreadableDirs++;
                        else if (err != Native.ERROR_FILE_NOT_FOUND && err != Native.ERROR_PATH_NOT_FOUND) wc.Errors++;
                        continue;
                    }
                    uint a, t;
                    if (!TagInfo(h, out a, out t)) { wc.Errors++; continue; }
                    if ((a & Native.ATTR_DIRECTORY) == 0 || (a & Native.ATTR_REPARSE) != 0) { wc.Links++; continue; }   // підмінили
                    string fin = FinalPath(h);
                    if (fin == null || !IsUnder(fin, rootFinal)) { wc.Escaped++; continue; }
                    entries.Clear();
                    err = List(h, entries);
                    if (err != 0) { if (err == Native.ERROR_ACCESS_DENIED) wc.UnreadableDirs++; else wc.Errors++; }
                    Dispatch(fin, entries, stack, wc, onFile, onSubdir);
                }
            }
            return rootErr;
        }

        static void Dispatch(string dir, List<GuardedEntry> entries, Stack<string> stack, WalkCounters wc,
                             Action<string, GuardedEntry> onFile, Action<string, GuardedEntry> onSubdir)
        {
            foreach (var e in entries)
            {
                if (e.IsLink) { wc.Links++; continue; }
                if (e.IsDir)
                {
                    if (onSubdir != null) onSubdir(dir, e);
                    stack.Push(Join(dir, e.E.Name));
                    continue;
                }
                if (onFile != null) onFile(dir, e);
            }
        }

        /// <summary>Файл «старий»: найновіший із часів створення, запису й зміни метаданих не пізніший за cutoff.
        /// Невідомий час (0) — не старий. cutoff = long.MaxValue — вік не перевіряється.</summary>
        public static bool IsOld(long creation, long change, long write, long cutoff)
        {
            if (cutoff == long.MaxValue) return true;
            long newest = Math.Max(creation, Math.Max(change, write));
            return newest > 0 && newest <= cutoff;
        }

        public enum Outcome { Deleted, Gone, Busy, Recent, Link, Escaped, Error }

        /// <summary>Видаляє файл, лише якщо відкритий об'єкт — не посилання, лежить під rootFinal (або точно
        /// дорівнює exactFinal, коли той заданий) і досі старий. Видаляє через той самий дескриптор.</summary>
        public static Outcome DeleteFile(string path, string rootFinal, string exactFinal, long cutoff)
        {
            int err;
            SafeFileHandle h = Open(path, DELETE | READ_ATTRIBUTES, SHARE_ALL, false, out err);
            if (h == null)
            {
                if (err == Native.ERROR_FILE_NOT_FOUND || err == Native.ERROR_PATH_NOT_FOUND) return Outcome.Gone;
                return IsBusy(err) ? Outcome.Busy : Outcome.Error;
            }
            using (h)
            {
                uint a, t;
                if (!TagInfo(h, out a, out t)) return Outcome.Error;
                if ((a & Native.ATTR_DIRECTORY) != 0) return Outcome.Link;
                if ((a & Native.ATTR_REPARSE) != 0 && t != Native.TAG_WOF) return Outcome.Link;
                string fin = FinalPath(h);
                bool inside = exactFinal != null ? string.Equals(fin, exactFinal, StringComparison.OrdinalIgnoreCase) : IsUnder(fin, rootFinal);
                if (fin == null || !inside) return Outcome.Escaped;
                long c, w, ch; uint ba;
                if (!Basic(h, out c, out w, out ch, out ba)) return Outcome.Error;
                if (!IsOld(c, ch, w, cutoff)) return Outcome.Recent;
                err = MarkForDelete(h);
                if (err == 0) return Outcome.Deleted;
                return IsBusy(err) ? Outcome.Busy : Outcome.Error;
            }
        }

        /// <summary>Видаляє порожню папку, якщо це та сама папка (той самий час створення), не посилання і лежить під rootFinal.
        /// Непорожня папка лишається (ERROR_DIR_NOT_EMPTY) — так і задумано.</summary>
        public static bool RemoveEmptyDir(string path, string rootFinal, long expectedCreation)
        {
            int err;
            using (SafeFileHandle h = Open(path, DELETE | READ_ATTRIBUTES, SHARE_ALL, false, out err))
            {
                if (h == null) return false;
                uint a, t;
                if (!TagInfo(h, out a, out t) || (a & Native.ATTR_DIRECTORY) == 0 || (a & Native.ATTR_REPARSE) != 0) return false;
                if (!IsUnder(FinalPath(h), rootFinal)) return false;
                long c, w, ch; uint ba;
                if (!Basic(h, out c, out w, out ch, out ba)) return false;
                if (expectedCreation != 0 && c != expectedCreation) return false;
                return MarkForDelete(h) == 0;
            }
        }

        static bool IsBusy(int err)
        {
            return err == Native.ERROR_ACCESS_DENIED || err == ERROR_SHARING_VIOLATION || err == ERROR_LOCK_VIOLATION;
        }

        /// <summary>Позначає відкритий об'єкт на видалення (зникне, коли закриється дескриптор). 0 або код Win32.
        /// Спершу FileDispositionInfoEx (Windows 10 1809+): видалення в стилі POSIX і без огляду на «тільки читання»;
        /// на старіших системах і ФС без підтримки — звичайний FileDispositionInfo.</summary>
        static int MarkForDelete(SafeFileHandle h)
        {
            IntPtr b = Marshal.AllocHGlobal(4);
            try
            {
                const int DISP_DELETE = 0x1, DISP_POSIX = 0x2, DISP_IGNORE_READONLY = 0x10;
                int[] flagSets = { DISP_DELETE | DISP_POSIX | DISP_IGNORE_READONLY, DISP_DELETE | DISP_IGNORE_READONLY };
                int err = 0;
                foreach (int flags in flagSets)
                {
                    Marshal.WriteInt32(b, 0, flags);
                    if (SetFileInformationByHandle(h, FileDispositionInfoEx, b, 4)) return 0;
                    err = Marshal.GetLastWin32Error();
                    if (err != 1 && err != 50 && err != 87 && err != 124) return err;   // справжня помилка, а не «клас не підтримується»
                }
                Marshal.WriteInt32(b, 0, 1);   // FILE_DISPOSITION_INFO { BOOLEAN DeleteFile = TRUE }
                if (SetFileInformationByHandle(h, FileDispositionInfo, b, 1)) return 0;
                return Marshal.GetLastWin32Error();
            }
            finally { Marshal.FreeHGlobal(b); }
        }
    }
}
