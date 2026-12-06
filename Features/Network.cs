// Мережеві шари (NAS, SMB): UNC-шляхи, відображені диски, історія шляхів, затримка до сервера.
// Лише читання: усе, що змінює файли (видалення, стиснення, дефрагментація, переміщення), на мережевих шляхах вимкнено.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DiskUsage
{
    static class NetworkPaths
    {
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);

        const int HistoryLimit = 12;
        static readonly string HistoryFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskUsage", "network-paths.txt");

        /// <summary>«Y:» → «\\сервер\шар» для відображеного диска; null, якщо диск не відображений (або відключений без запису).</summary>
        public static string MappedUnc(string driveRoot)
        {
            if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':') return null;
            var sb = new StringBuilder(512);
            int len = sb.Capacity;
            int rc = WNetGetConnectionW(driveRoot.Substring(0, 2), sb, ref len);
            return rc == 0 && sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>Єдиний вигляд шляху для знімків: відображений диск замінюється на UNC (Y:\Фото → \\nas\share\Фото),
        /// кінцеві «\» прибираються. Літера диска — лише для показу, тож знімки збігаються, звідки б шар не відкривали.</summary>
        public static string Canonical(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.TrimEnd('\\', '/');
            if (IsDriveLetterOnNetwork(p))
            {
                string unc = MappedUnc(p);
                if (unc != null) p = unc.TrimEnd('\\') + p.Substring(2);
            }
            return p;
        }

        /// <summary>Ім'я сервера зі шляху (UNC або відображений диск); null, якщо шлях не мережевий.</summary>
        public static string HostOf(string path)
        {
            string unc = path;
            if (!string.IsNullOrEmpty(path) && path.Length >= 2 && path[1] == ':') unc = MappedUnc(path);
            if (string.IsNullOrEmpty(unc) || !unc.StartsWith(@"\\")) return null;
            string rest = unc.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? unc.Substring(8) : unc.Substring(2);
            int i = rest.IndexOf('\\');
            string host = i < 0 ? rest : rest.Substring(0, i);
            return host.Length > 0 ? host : null;
        }

        const int SmbPort = 445, ProbeTimeoutMs = 1500;

        /// <summary>Затримка до сервера, мс; -1 — не відповідає. Спершу ICMP ping, а якщо його заборонено (NAS нерідко його
        /// блокує, а SMB працює), час TCP-з'єднання з портом SMB 445. Викликати не з UI-потоку.</summary>
        public static long PingMs(string host)
        {
            try
            {
                using (var p = new Ping())
                {
                    var r = p.Send(host, ProbeTimeoutMs);
                    if (r.Status == IPStatus.Success) return r.RoundtripTime;
                }
            }
            catch (PingException) { }
            catch (System.Net.Sockets.SocketException) { }
            return TcpConnectMs(host, SmbPort);
        }

        static long TcpConnectMs(string host, int port)
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using (var c = new System.Net.Sockets.TcpClient())
                {
                    var ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(ProbeTimeoutMs) || !c.Connected) return -1;
                    c.EndConnect(ar);
                    return sw.ElapsedMilliseconds;
                }
            }
            catch (System.Net.Sockets.SocketException) { return -1; }
            catch (ObjectDisposedException) { return -1; }
        }

        /// <summary>«Y:» або «Y:\папка» на відображеному мережевому диску.</summary>
        static bool IsDriveLetterOnNetwork(string p)
        {
            return p.Length >= 2 && p[1] == ':' && Native.IsRemotePath(p.Length == 2 ? p + "\\" : p);
        }

        /// <summary>Пояснює, чому шлях не відкрився: доступ заборонено (потрібен логін) чи сервер/шар недоступні.
        /// Причину дає справжній код Win32 від спроби відкрити шар, а не припущення.</summary>
        public static string DescribeOpenFailure(string path)
        {
            int err = Native.ReadDirectory(path.EndsWith("\\") ? path : path + "\\", new List<DirEntry>());
            string hint = "\n\nПідключіться до шару через Провідник (за потреби введіть логін): Windows запам'ятає облікові дані, і програма їх підхопить.";
            switch (err)
            {
                case Native.ERROR_ACCESS_DENIED:
                case 1326:   // ERROR_LOGON_FAILURE: невірний логін чи пароль
                case 1219:   // ERROR_SESSION_CREDENTIAL_CONFLICT: з цим сервером уже відкрито сеанс під іншим обліковим записом
                    return "Доступ заборонено (код " + err + "):\n" + path + hint;
                case Native.ERROR_FILE_NOT_FOUND:
                case Native.ERROR_PATH_NOT_FOUND:
                    return "Сервер відповів, але такого шляху на ньому немає (код " + err + "):\n" + path;
                case 0:
                    return "Шлях відкрився, але перевірка наявності не пройшла (можливо, сервер відповів із запізненням). Спробуйте ще раз:\n" + path;
                default:
                    return "Мережевий шлях недоступний (код " + err + "): сервер вимкнено, шлях невірний або немає мережі:\n" + path + hint;
            }
        }

        /// <summary>Останні введені мережеві шляхи (найновіші першими); порожній список, якщо файлу немає.</summary>
        public static List<string> LoadHistory()
        {
            try
            {
                if (File.Exists(HistoryFile))
                    return File.ReadAllLines(HistoryFile, Encoding.UTF8)
                               .Where(l => l.Trim().Length > 0).Take(HistoryLimit).ToList();
            }
            catch { }
            return new List<string>();
        }

        /// <summary>Додає шлях на початок історії (без дублікатів, не більше 12 записів).</summary>
        public static void AddToHistory(string path)
        {
            try
            {
                var list = LoadHistory();
                list.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                list.Insert(0, path);
                if (list.Count > HistoryLimit) list.RemoveRange(HistoryLimit, list.Count - HistoryLimit);
                Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile));
                File.WriteAllLines(HistoryFile, list, new UTF8Encoding(false));
            }
            catch { }   // історія — зручність, а не вимога
        }

        /// <summary>Діалог введення мережевого шляху з історією. Повертає null, якщо скасовано.</summary>
        public static string Prompt(IWin32Window owner, float dpiScale)
        {
            using (var f = new Form())
            {
                f.Text = "Сканувати мережевий шлях";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MaximizeBox = f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.ClientSize = new Size((int)(520 * dpiScale), (int)(130 * dpiScale));
                var lbl = new Label
                {
                    Left = (int)(12 * dpiScale), Top = (int)(12 * dpiScale), Width = f.ClientSize.Width - (int)(24 * dpiScale), Height = (int)(36 * dpiScale),
                    Text = "Шлях до шару, напр. \\\\nas\\share або \\\\192.168.1.10\\Фото.\nДоступ — з обліковими даними Windows; програма лише читає."
                };
                var box = new ComboBox
                {
                    Left = (int)(12 * dpiScale), Top = (int)(56 * dpiScale), Width = f.ClientSize.Width - (int)(24 * dpiScale),
                    DropDownStyle = ComboBoxStyle.DropDown
                };
                foreach (var h in LoadHistory()) box.Items.Add(h);
                if (box.Items.Count > 0) box.Text = (string)box.Items[0]; else box.Text = @"\\";
                var ok = new Button { Text = "Сканувати", DialogResult = DialogResult.OK, Width = (int)(100 * dpiScale), Left = f.ClientSize.Width - (int)(224 * dpiScale), Top = (int)(92 * dpiScale) };
                var cancel = new Button { Text = "Скасувати", DialogResult = DialogResult.Cancel, Width = (int)(100 * dpiScale), Left = f.ClientSize.Width - (int)(112 * dpiScale), Top = (int)(92 * dpiScale) };
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
                ThemeApply.Attach(f);
                while (f.ShowDialog(owner) == DialogResult.OK)
                {
                    string p = box.Text.Trim().Trim('"');
                    bool isUnc = p.StartsWith(@"\\") && p.TrimStart('\\').Contains("\\");
                    if (isUnc || IsDriveLetterOnNetwork(p))
                        return p;
                    MessageBox.Show(f, "Вкажіть шлях у вигляді \\\\сервер\\шар (або літеру відображеного мережевого диска).",
                                    "Мережевий шлях", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return null;
            }
        }
    }

    sealed partial class MainForm
    {
        const string NotConnectedText = "Не підключено";
        const string DisconnectedKey = "disconnected";   // ListViewItem.Name відключеного мережевого диска
        int pingGeneration;

        void ChooseNetworkPath()
        {
            if (scanning) return;
            string p = NetworkPaths.Prompt(this, dpiScale);
            if (p == null) return;
            NetworkPaths.AddToHistory(p);
            StartScan(p);
        }

        const double RecentSnapshotHours = 6;

        /// <summary>Сканування шару по мережі буває дуже довгим, а знімок «Зміни» від попереднього скану вже є. Якщо він свіжий
        /// (менш ніж 6 годин), перед повторним скануванням показує його дані й питає, чи справді сканувати знову.
        /// Показати сам знімок замість скану не можна: у ньому немає статистики типів і списку найбільших файлів.</summary>
        bool ConfirmRecentRemoteRescan(string path)
        {
            List<SnapshotInfo> list;
            try { list = Snapshots.List(path); } catch { return true; }
            if (list.Count == 0) return true;
            var last = list[0];
            TimeSpan age = DateTime.Now - last.Taken;
            if (age.TotalHours >= RecentSnapshotHours) return true;
            string ago = age.TotalMinutes < 1 ? "щойно" : age.TotalHours < 1 ? Math.Round(age.TotalMinutes) + " хв тому" : Math.Round(age.TotalHours, 1) + " год тому";
            return MessageBox.Show(this,
                "Цей шар уже скановано " + ago + " (" + last.Taken.ToString("dd.MM.yyyy HH:mm") + "): " + Display.Size(last.TotalSize) + " на диску, файлів: " + Display.Num(last.Files) +
                ".\nПовторне сканування по мережі може бути довгим і навантажить NAS.\n\nЗнімок збережено на вкладці «Зміни» — там видно, що змінилося відтоді.\n\nСканувати знову?",
                "Шар уже скановано нещодавно", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        /// <summary>Якщо шлях на мережевому шарі, показує пояснення і повертає true: виклик має перервати дію.</summary>
        bool BlockOnNetwork(string path, string title)
        {
            string note = NetworkReadOnlyNote(path);
            if (note == null) return false;
            MessageBox.Show(this, note, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }

        /// <summary>Пояснення, чому дію не можна виконати на мережевому шарі (null — шлях локальний).</summary>
        static string NetworkReadOnlyNote(string path)
        {
            return path != null && Native.IsRemotePath(path)
                ? "Це мережевий шар (NAS): програма лише читає його вміст. Видалення, переміщення, стиснення і дефрагментація на мережевих шляхах вимкнені — " +
                  "на NAS є свій кошик і знімки, а в Windows кошика для мережі немає. Робіть це засобами самого NAS або Провідника."
                : null;
        }

        /// <summary>Додає у список дисків відображені мережеві диски, які зараз не підключено (сервер вимкнено, сеанс скинуто):
        /// без цього вони взагалі не видно. Показуються сірими; сканування такого диска дасть зрозумілу помилку.</summary>
        void AddDisconnectedNetworkDrives()
        {
            foreach (var d in Drives.NotReadyNetwork())
            {
                string root = d.RootDirectory.FullName;
                var it = new ListViewItem(root) { Tag = d, ForeColor = Theme.P.Muted, Name = DisconnectedKey };
                it.SubItems.Add("");
                it.SubItems.Add("Мережевий / не підключено");
                it.SubItems.Add("NAS / мережа");
                it.SubItems.Add(""); it.SubItems.Add(""); it.SubItems.Add("");
                it.SubItems.Add("");
                it.SubItems.Add(NotConnectedText); it.SubItems.Add(""); it.SubItems.Add("");
                it.SubItems.Add(NetworkPaths.MappedUnc(root) ?? "");
                it.ToolTipText = "Диск відображено, але сервер зараз недоступний. Увімкніть NAS або відкрийте шар у Провіднику.";
                drivesList.Items.Add(it);
            }
        }

        /// <summary>Пінгує сервери мережевих дисків у фоні й пише в колонку «Стан»: «Доступний, N мс» або «Недоступний».</summary>
        void StartNetworkPings()
        {
            int gen = ++pingGeneration;
            var targets = new List<KeyValuePair<ListViewItem, string>>();
            foreach (ListViewItem it in drivesList.Items)
            {
                var d = it.Tag as DriveInfo;
                if (d == null || d.DriveType != DriveType.Network) continue;
                string host = NetworkPaths.HostOf(d.RootDirectory.FullName);
                if (host != null) targets.Add(new KeyValuePair<ListViewItem, string>(it, host));
            }
            if (targets.Count == 0) return;
            foreach (var t in targets) if (t.Key.Name != DisconnectedKey) t.Key.SubItems[DrvColHealth].Text = "Перевірка…";
            // Кожен сервер пінгується окремо: один мовчазний NAS не затримує відповіді решти
            foreach (var target in targets)
            {
                var t = target;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    long ms = NetworkPaths.PingMs(t.Value);
                    var item = t.Key;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (gen != pingGeneration || item.ListView == null) return;
                            if (item.Name == DisconnectedKey)
                                item.ToolTipText = "Диск відображено, але зараз не підключено. Сервер " + (ms >= 0 ? "відповідає (" + ms + " мс): відкрийте шар у Провіднику, щоб відновити з'єднання." : "не відповідає ні на ping, ні на порт SMB 445: перевірте, чи ввімкнено NAS.");
                            else
                                item.SubItems[DrvColHealth].Text = ms >= 0 ? "Доступний, " + ms + " мс" : "Недоступний (ні ping, ні SMB)";
                            drivesList.Invalidate();
                        });
                    }
                    catch (InvalidOperationException) { }   // вікно закрито, поки йшов ping
                });
            }
        }
    }
}
