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
            if (p.Length >= 2 && p[1] == ':' && Native.IsRemotePath(p.Length == 2 ? p + "\\" : p))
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

        /// <summary>Затримка ICMP до сервера, мс; -1 — не відповідає (або ping заборонено). Викликати не з UI-потоку.</summary>
        public static long PingMs(string host)
        {
            try
            {
                using (var p = new Ping())
                {
                    var r = p.Send(host, 1500);
                    return r.Status == IPStatus.Success ? r.RoundtripTime : -1;
                }
            }
            catch { return -1; }
        }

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
                while (f.ShowDialog(owner) == DialogResult.OK)
                {
                    string p = box.Text.Trim().Trim('"');
                    if (p.StartsWith(@"\\") && p.TrimStart('\\').Contains("\\") || (p.Length >= 2 && p[1] == ':' && Native.IsRemotePath(p.Length == 2 ? p + "\\" : p)))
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
        const int DrvColStatus = DrvColHealth;
        const string NotConnectedText = "Не підключено";
        int pingGeneration;

        void ChooseNetworkPath()
        {
            if (scanning) return;
            string p = NetworkPaths.Prompt(this, dpiScale);
            if (p == null) return;
            NetworkPaths.AddToHistory(p);
            StartScan(p);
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
            DriveInfo[] all;
            try { all = DriveInfo.GetDrives(); } catch { return; }
            foreach (var d in all)
            {
                if (d.DriveType != DriveType.Network) continue;
                bool ready;
                try { ready = d.IsReady; } catch { ready = false; }
                if (ready) continue;
                string root = d.RootDirectory.FullName;
                var it = new ListViewItem(root) { Tag = d, ForeColor = Color.Gray };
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
            foreach (var t in targets) if (t.Key.SubItems[DrvColStatus].Text != NotConnectedText) t.Key.SubItems[DrvColStatus].Text = "Перевірка…";
            var thread = new Thread(() =>
            {
                foreach (var t in targets)
                {
                    long ms = NetworkPaths.PingMs(t.Value);
                    var item = t.Key;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (gen != pingGeneration || item.ListView == null) return;
                            if (item.SubItems[DrvColStatus].Text == NotConnectedText)
                                item.ToolTipText = "Диск відображено, але зараз не підключено. Сервер " + (ms >= 0 ? "відповідає (" + ms + " мс): відкрийте шар у Провіднику, щоб відновити з'єднання." : "не відповідає на ping: перевірте, чи ввімкнено NAS.");
                            else
                                item.SubItems[DrvColStatus].Text = ms >= 0 ? "Доступний, " + ms + " мс" : "Не відповідає на ping";
                            drivesList.Invalidate();
                        });
                    }
                    catch { return; }
                }
            }) { IsBackground = true };
            thread.Start();
        }
    }
}
