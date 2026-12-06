// Вкладка «Очищення»: безпечне очищення тимчасових файлів і кешів (Cleanup), кошик і штатні засоби Windows.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DiskUsage
{
    sealed partial class MainForm
    {
        BufferedListView cleanList;
        TextBox cleanDetails;
        ToolStripButton cleanRefresh, cleanStop, cleanRun, cleanExternal;
        ToolStripLabel cleanSummary;
        List<CleanupItem> cleanItems;
        bool cleanDiscovering;
        volatile bool cleanCancel;
        bool cleanRefreshing;   // програмне оновлення позначок, ItemCheck не перевіряємо
        string cleanStatusAfter;   // що лишити в рядку стану після переміряння (підсумок очищення)

        void BuildCleanupTab()
        {
            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Padding = new Padding(Dpi(6), Dpi(2), Dpi(6), Dpi(2)) };
            cleanRefresh = new ToolStripButton("⟳ Оновити") { ToolTipText = "Заново виміряти категорії" };
            cleanRefresh.Click += (s, e) => StartCleanupDiscover();
            cleanStop = new ToolStripButton("■ Стоп") { Enabled = false };
            cleanStop.Click += (s, e) => { cleanCancel = true; cleanStop.Enabled = false; };
            cleanRun = new ToolStripButton("🧹 Очистити вибране…") { Enabled = false };
            cleanRun.Click += (s, e) => CleanSelected();
            cleanExternal = new ToolStripButton("Запустити засіб Windows…") { Enabled = false, ToolTipText = "Для категорій, які очищує сама Windows (DISM, «Очищення диска», powercfg)" };
            cleanExternal.Click += (s, e) => RunExternalCleanup(SelectedCleanupItem());
            cleanSummary = Theme.Role(new ToolStripLabel { Alignment = ToolStripItemAlignment.Right }, ThemeRole.Muted);
            bar.Items.AddRange(new ToolStripItem[] { cleanRefresh, cleanStop, new ToolStripSeparator(), cleanRun, cleanExternal, cleanSummary });

            cleanList = new BufferedListView { CheckBoxes = true, MultiSelect = false, ShowItemToolTips = true };
            cleanList.Columns.Add("Категорія", Dpi(300));
            cleanList.Columns.Add("Можна звільнити", Dpi(115), HorizontalAlignment.Right);
            cleanList.Columns.Add("Усього", Dpi(90), HorizontalAlignment.Right);
            cleanList.Columns.Add("Стан", Dpi(260));
            cleanList.ItemCheck += (s, e) =>
            {
                if (cleanRefreshing) return;
                var it = cleanList.Items[e.Index].Tag as CleanupItem;
                if (it == null || !Checkable(it)) e.NewValue = CheckState.Unchecked;   // засоби Windows і довідкові пункти не позначаються
            };
            cleanList.ItemChecked += (s, e) => UpdateCleanupSummary();
            cleanList.SelectedIndexChanged += (s, e) => ShowCleanupDetails(SelectedCleanupItem());
            cleanList.DoubleClick += (s, e) => { var it = SelectedCleanupItem(); if (it != null && HasExternalTool(it)) RunExternalCleanup(it); };

            cleanDetails = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                BackColor = Theme.P.Window, Font = Font
            };
            var detailsPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Dpi(10)), BackColor = Theme.P.Window };
            Theme.Back(cleanDetails, BackRole.Window);
            Theme.Back(detailsPanel, BackRole.Window);
            detailsPanel.Controls.Add(cleanDetails);

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = Dpi(5) };
            split.Panel1.Controls.Add(cleanList);
            split.Panel2.Controls.Add(detailsPanel);
            tabCleanup.Controls.Add(split);
            tabCleanup.Controls.Add(MakeHint("Позначте категорії → «Очистити вибране». Видаляються лише файли, старші за 24 год (кеш закритого браузера — увесь); " +
                                             "зайняті пропускаються."));
            tabCleanup.Controls.Add(bar);
            split.FixedPanel = FixedPanel.Panel2;
            split.SplitterDistance = Math.Max(split.Panel1MinSize, split.Width - Dpi(420));
            tabCleanup.Layout += (s, e) => { if (split.Width > Dpi(900) && split.Panel2.Width < Dpi(300)) split.SplitterDistance = split.Width - Dpi(420); };
            ShowCleanupDetails(null);
        }

        static bool Checkable(CleanupItem it)
        {
            return it.Exists && (it.Action == CleanupAction.DeleteContents || it.Action == CleanupAction.EmptyRecycleBin);
        }

        static bool HasExternalTool(CleanupItem it)
        {
            return (it.Action == CleanupAction.External || it.Action == CleanupAction.Info) && it.Command.Length > 0;
        }

        CleanupItem SelectedCleanupItem()
        {
            return cleanList.SelectedItems.Count == 0 ? null : cleanList.SelectedItems[0].Tag as CleanupItem;
        }

        List<CleanupItem> CheckedCleanupItems()
        {
            return cleanList.CheckedItems.Cast<ListViewItem>().Select(i => i.Tag as CleanupItem).Where(i => i != null && Checkable(i)).ToList();
        }

        void EnsureCleanupDiscovered()
        {
            if (cleanItems == null && !cleanDiscovering) StartCleanupDiscover();
        }

        void StartCleanupDiscover()
        {
            if (cleanDiscovering) return;
            cleanDiscovering = true;
            cleanCancel = false;
            UpdateCleanupButtons();
            cleanSummary.Text = "вимірюю…";
            if (!scanning) statusLabel.Text = "Очищення: вимірювання категорій…";
            var t = new Thread(() =>
            {
                List<CleanupItem> items = null; string error = null;
                int last = Environment.TickCount;
                try
                {
                    items = Cleanup.Discover(() => cleanCancel, s =>
                    {
                        int now = Environment.TickCount;
                        if (unchecked(now - last) < 150) return;
                        last = now;
                        Ui(() => { if (!scanning && cleanDiscovering) statusLabel.Text = "Очищення — " + s; });
                    });
                }
                catch (Exception ex) { error = ex.Message; }
                Ui(() => CleanupDiscovered(items, error));
            }) { IsBackground = true };
            t.Start();
        }

        void CleanupDiscovered(List<CleanupItem> items, string error)
        {
            bool cancelled = cleanCancel;
            cleanDiscovering = false;
            if (error != null)
            {
                cleanSummary.Text = "";
                statusLabel.Text = "Очищення: помилка вимірювання — " + error;
            }
            else
            {
                cleanItems = items.Where(i => i.Exists).ToList();
                FillCleanupList();
                if (!scanning)
                    statusLabel.Text = cancelled ? "Очищення: вимірювання зупинено — цифри неповні"
                                     : cleanStatusAfter ?? "Очищення: категорії виміряно";
            }
            cleanStatusAfter = null;
            UpdateCleanupButtons();
        }

        void FillCleanupList()
        {
            var wasChecked = new HashSet<string>(CheckedCleanupItems().Select(i => i.Id));
            string selectedId = SelectedCleanupItem() != null ? SelectedCleanupItem().Id : null;
            cleanRefreshing = true;
            cleanList.BeginUpdate();
            cleanList.Items.Clear();
            foreach (var it in cleanItems)
            {
                var row = new ListViewItem(it.Title) { Tag = it, UseItemStyleForSubItems = false, ToolTipText = it.Description };
                bool tool = !Checkable(it);
                if (tool) row.ForeColor = Theme.P.Muted;
                row.SubItems.Add(CleanableText(it));
                row.SubItems.Add(it.SizeKnown && it.Action != CleanupAction.EmptyRecycleBin && it.Paths.Count > 0 ? (it.Approximate ? "≈ " : "") + Display.Size(it.Size) : "");
                var st = row.SubItems.Add(CleanupStateText(it));
                if (it.Warning.Length > 0) st.ForeColor = Theme.P.Warning;
                else if (it.Status.Length > 0) st.ForeColor = Theme.P.Error;
                else if (tool) st.ForeColor = Theme.P.Muted;
                row.Checked = !tool && wasChecked.Contains(it.Id);
                row.Selected = it.Id == selectedId;
                cleanList.Items.Add(row);
            }
            cleanList.EndUpdate();
            cleanRefreshing = false;
            UpdateCleanupSummary();
            ShowCleanupDetails(SelectedCleanupItem());
        }

        static string CleanableText(CleanupItem it)
        {
            bool own = it.Action == CleanupAction.DeleteContents || it.Action == CleanupAction.EmptyRecycleBin;
            if (!own && it.Paths.Count == 0) return "";   // засіб Windows без власних папок («Очищення диска»): розмір покаже сам засіб
            if (!it.SizeKnown) return "?";
            if (own) return Display.Size(it.CleanableSize);
            return (it.Approximate ? "≈ " : "") + Display.Size(it.Size);
        }

        static string CleanupStateText(CleanupItem it)
        {
            if (it.Warning.Length > 0) return "⚠ " + it.Warning;
            if (it.Status.Length > 0) return it.Status;
            switch (it.Action)
            {
                case CleanupAction.External: return "очищує Windows: " + it.Command + " " + it.Arguments;
                case CleanupAction.Info: return "лише довідка" + (it.Command.Length > 0 ? " — через «Очищення диска»" : "");
                case CleanupAction.EmptyRecycleBin: return it.CleanableCount > 0 ? "об'єктів: " + Display.Num(it.CleanableCount) : "порожній";
            }
            if (it.CleanableCount == 0) return it.Count > 0 ? "лише свіжі файли (молодші за " + (int)it.MinAge.TotalHours + " год)" : "порожньо";
            string s = "файлів: " + Display.Num(it.CleanableCount);
            if (it.Count > it.CleanableCount) s += " (ще " + Display.Num(it.Count - it.CleanableCount) + " свіжих лишаться)";
            return s;
        }

        void UpdateCleanupSummary()
        {
            if (cleanItems == null) return;
            long all = cleanItems.Where(i => Checkable(i) && i.SizeKnown).Sum(i => i.CleanableSize);
            var sel = CheckedCleanupItems();
            long chosen = sel.Where(i => i.SizeKnown).Sum(i => i.CleanableSize);
            cleanSummary.Text = "можна звільнити: " + Display.Size(all) + "   •   вибрано: " + Display.Size(chosen);
            UpdateCleanupButtons();
        }

        void UpdateCleanupButtons()
        {
            if (cleanRefresh == null) return;
            cleanRefresh.Enabled = !cleanDiscovering;
            cleanStop.Enabled = cleanDiscovering && !cleanCancel;
            cleanRun.Enabled = !cleanDiscovering && cleanItems != null && CheckedCleanupItems().Count > 0;
            var sel = SelectedCleanupItem();
            cleanExternal.Enabled = !cleanDiscovering && sel != null && HasExternalTool(sel);
            cleanExternal.Text = sel != null && sel.Command.StartsWith("cleanmgr", StringComparison.OrdinalIgnoreCase)
                ? "Відкрити «Очищення диска»…" : "Запустити засіб Windows…";
        }

        void ShowCleanupDetails(CleanupItem it)
        {
            UpdateCleanupButtons();
            if (cleanDetails == null) return;
            if (it == null)
            {
                cleanDetails.Text = cleanItems == null
                    ? "Вимірюю, скільки місця займають тимчасові файли, кеші й кошик…"
                    : "Виберіть категорію, щоб побачити подробиці.";
                return;
            }
            var sb = new StringBuilder();
            sb.Append(it.Title).Append("\r\n\r\n").Append(it.Description).Append("\r\n\r\n");
            if (it.Warning.Length > 0) sb.Append("⚠ ").Append(it.Warning).Append("\r\n\r\n");
            if (it.Status.Length > 0) sb.Append("Стан: ").Append(it.Status).Append("\r\n\r\n");
            if (it.SizeKnown && (it.Action == CleanupAction.DeleteContents || it.Action == CleanupAction.EmptyRecycleBin))
            {
                sb.Append("Можна звільнити: ").Append(Display.Size(it.CleanableSize)).Append(" (файлів: ").Append(Display.Num(it.CleanableCount)).Append(")\r\n");
                if (it.Action == CleanupAction.DeleteContents)
                    sb.Append("Усього: ").Append(Display.Size(it.Size)).Append(" (файлів: ").Append(Display.Num(it.Count)).Append(")\r\n");
                if (it.MinAge > TimeSpan.Zero) sb.Append("Видаляються лише файли, старші за ").Append((int)it.MinAge.TotalHours).Append(" год.\r\n");
                sb.Append("\r\n");
            }
            else if (it.SizeKnown && it.Paths.Count > 0)
                sb.Append("Займає: ").Append(it.Approximate ? "≈ " : "").Append(Display.Size(it.Size)).Append("\r\n\r\n");
            if (it.NeedsAdmin) sb.Append("Потрібні права адміністратора").Append(IsAdmin() ? " (є)." : " — програму буде запропоновано перезапустити.").Append("\r\n\r\n");
            if (HasExternalTool(it))
            {
                sb.Append("Очищує сама Windows: ").Append(it.Command).Append(' ').Append(it.Arguments).Append("\r\n");
                foreach (var alt in it.Alternatives) sb.Append("Або: ").Append(alt).Append("\r\n");
                sb.Append("Кнопка «").Append(cleanExternal.Text.TrimEnd('…')).Append("» вгорі (або подвійний клік) — запуск з підтвердженням.\r\n\r\n");
            }
            if (it.Paths.Count > 0)
            {
                sb.Append("Розташування:\r\n");
                foreach (var p in it.Paths.Take(12)) sb.Append("  ").Append(p).Append("\r\n");
                if (it.Paths.Count > 12) sb.Append("  … і ще ").Append(it.Paths.Count - 12).Append("\r\n");
            }
            cleanDetails.Text = sb.ToString();
        }

        void CleanSelected()
        {
            var items = CheckedCleanupItems();
            if (items.Count == 0 || cleanDiscovering) return;

            // Права адміністратора
            if (!IsAdmin())
            {
                var admin = items.Where(i => i.NeedsAdmin).ToList();
                if (admin.Count > 0)
                {
                    var answer = MessageBox.Show(this, "Потрібні права адміністратора для:\n" + string.Join("\n", admin.Select(i => "• " + i.Title)) +
                                                       "\n\nТак — перезапустити програму як адміністратор.\nНі — очистити решту без цих категорій.",
                                                 "Очищення", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Yes) { RestartAsAdmin(); return; }
                    if (answer != DialogResult.No) return;
                    items = items.Except(admin).ToList();
                    if (items.Count == 0) return;
                }
            }

            var sb = new StringBuilder("Буде очищено:\n\n");
            foreach (var it in items)
                sb.Append("• ").Append(it.Title).Append(" — ").Append(it.SizeKnown ? Display.Size(it.CleanableSize) : "розмір невідомий")
                  .Append(it.Warning.Length > 0 ? "  (⚠ буде пропущено: " + it.Warning + ")" : "").Append('\n');
            sb.Append("\nРазом: ").Append(Display.Size(items.Where(i => i.SizeKnown).Sum(i => i.CleanableSize))).Append("\n\n");
            sb.Append("Видаляються лише файли, старші за 24 години (кеш браузерів — увесь); зайняті пропускаються. Це безповоротно — не в кошик.");
            if (items.Any(i => i.Action == CleanupAction.EmptyRecycleBin)) sb.Append("\nПеред очищенням кошика Windows ще раз спитає підтвердження.");
            sb.Append("\n\nПродовжити?");
            if (MessageBox.Show(this, sb.ToString(), "Очищення", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            var results = new List<CleanResult>();
            // Кошик — на потоці інтерфейсу: оболонка показує власне підтвердження й прогрес, прив'язані до нашого вікна
            var bin = items.FirstOrDefault(i => i.Action == CleanupAction.EmptyRecycleBin);
            if (bin != null)
            {
                Cleanup.RecycleBinOwner = Handle;
                Cleanup.RecycleBinFlags = 0;
                Cursor = Cursors.WaitCursor;
                try { results.Add(Cleanup.Clean(bin, null, null)); }
                finally { Cursor = Cursors.Default; }
            }
            var rest = items.Where(i => i != bin).ToList();
            if (rest.Count > 0)
            {
                new JobDialog(this, "Очищення").Run(job =>
                {
                    for (int i = 0; i < rest.Count && !job.Cancelled; i++)
                    {
                        var it = rest[i];
                        job.Log("▶ " + it.Title);
                        job.Progress(it.Title, i, rest.Count);
                        int k = i;
                        var res = Cleanup.Clean(it, () => job.Cancelled, s => job.Progress(it.Title + ": " + s, k, rest.Count));
                        lock (results) results.Add(res);
                        job.Log("   " + res.Note);
                    }
                    job.Log("");
                    LogCleanReport(job, results);
                    job.Progress(job.Cancelled ? "Зупинено" : "Готово", 1, 1);
                });
            }
            else if (results.Count > 0)
            {
                MessageBox.Show(this, results[0].Note, "Очищення", MessageBoxButtons.OK, results[0].Errors > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }

            long freed;
            lock (results) freed = results.Sum(r => r.Freed);
            statusLabel.Text = "Очищення: звільнено " + Display.Size(freed) +
                               (rootNode != null && freed > 0 ? "   •   цифри дерева й карти оновляться після пересканування" : "");
            cleanStatusAfter = statusLabel.Text;   // переміряння не має затерти підсумок
            StartCleanupDiscover();
        }

        static void LogCleanReport(JobDialog job, List<CleanResult> results)
        {
            List<CleanResult> copy;
            lock (results) copy = results.ToList();
            job.Log("Звіт (звільнене місце виміряно до й після очищення):");
            foreach (var r in copy)
                job.Log(string.Format("{0,12}  {1}{2}", Display.Size(r.Freed), r.Item.Title,
                                      r.Blocked ? " — пропущено (програма запущена)" : r.Cancelled ? " — зупинено" : ""));
            job.Log(string.Format("{0,12}  разом", Display.Size(copy.Sum(r => r.Freed))));
        }

        /// <summary>Запускає штатний засіб Windows для категорії (DISM, «Очищення диска», powercfg, кеш оптимізації доставки)
        /// після підтвердження з поясненням. Консольні команди — в окремому вікні з підвищеними правами, як «Оптимізувати диск».</summary>
        void RunExternalCleanup(CleanupItem it)
        {
            if (it == null || !HasExternalTool(it)) return;
            string command = it.Command, args = it.Arguments;
            string explain;
            bool gui = command.StartsWith("cleanmgr", StringComparison.OrdinalIgnoreCase);
            switch (it.Id)
            {
                case "hiberfil":
                {
                    var answer = MessageBox.Show(this,
                        "Файл гібернації займає " + (it.SizeKnown ? Display.Size(it.Size) : "невідомо скільки") + ".\n\n" +
                        "Так — вимкнути гібернацію (powercfg /h off): файл зникне, разом з ним зникнуть режим гібернації та «швидкий запуск» Windows.\n" +
                        "Ні — зменшити файл (powercfg /h /type reduced): «швидкий запуск» лишиться, гібернація — ні.\n\n" +
                        "Повернути: powercfg /h on.\nВідкриється окреме вікно консолі (Windows попросить підтвердити права адміністратора).",
                        it.Title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button3);
                    if (answer == DialogResult.Cancel) return;
                    if (answer == DialogResult.No) args = "/h /type reduced";
                    LaunchConsoleTool(command, args, it.NeedsAdmin);
                    return;
                }
                case "winsxs":
                    explain = "DISM очистить сховище компонентів Windows (WinSxS) від заміщених версій компонентів — ту саму штатну " +
                              "процедуру Windows періодично виконує сама. Це безпечно, але може тривати від кількох хвилин до пів години.";
                    break;
                case "delivery-opt":
                    explain = "PowerShell виконає Delete-DeliveryOptimizationCache: Windows видалить кеш оптимізації доставки " +
                              "(оновлення, якими комп'ютер ділився з іншими). Безпечно: потрібне завантажиться знову.";
                    break;
                default:
                    explain = gui
                        ? "Відкриється штатне «Очищення диска» Windows для диска " + args.Replace("/d ", "") + ". Щоб побачити файли оновлень і " +
                          "попередні версії Windows (Windows.old), натисніть там «Очистити системні файли». Що видаляти — обираєте у вікні Windows."
                        : "Буде виконано: " + command + " " + args;
                    break;
            }
            string tail = gui ? "" : "\n\nВідкриється окреме вікно консолі (Windows попросить підтвердити права адміністратора). Зупинити — Ctrl+C у тому вікні.";
            if (MessageBox.Show(this, explain + tail + "\n\nПродовжити?", it.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            if (gui) StartSystemTool(command, args);
            else LaunchConsoleTool(command, args, it.NeedsAdmin);
        }

        static string SystemDir()
        {
            string sysDir = IntPtr.Size == 4 && Environment.Is64BitOperatingSystem ? "Sysnative" : "System32";
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), sysDir);
        }

        /// <summary>Команда в окремому вікні консолі (cmd /k — вікно лишається з результатом), за потреби з UAC.</summary>
        void LaunchConsoleTool(string command, string args, bool elevated)
        {
            string cmd = Path.Combine(SystemDir(), "cmd.exe");
            var psi = new ProcessStartInfo(cmd, "/k \"" + command + " " + args + "\"") { UseShellExecute = true, WorkingDirectory = SystemDir() };
            if (elevated) psi.Verb = "runas";
            try { Process.Start(psi); statusLabel.Text = "Запущено: " + command + " " + args; }
            catch (Win32Exception) { /* користувач відхилив UAC */ }
        }

        void StartSystemTool(string command, string args)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(SystemDir(), command), args) { UseShellExecute = true });
                statusLabel.Text = "Запущено: " + command + " " + args;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        /// <summary>Зупиняє фонові пошук дублікатів і вимірювання очищення (при закритті вікна).</summary>
        void CancelBackgroundTools()
        {
            dupCancel = true;
            cleanCancel = true;
        }
    }
}
