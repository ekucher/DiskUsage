// Стан фізичних дисків (DiskHealth) на вкладці «Диски»: колонки «Стан», «Темп.», «Знос» і вікно з подробицями.

using System;
using System.Collections.Generic;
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
        // Колонки списку дисків зі станом
        const int DrvColHealth = 8, DrvColTemp = 9, DrvColWear = 10;

        // Результати DiskHealth.Query за коренем тому; запит повільний (WMI, IOCTL), тож кешуємо до F5
        readonly Dictionary<string, List<HealthInfo>> driveHealth = new Dictionary<string, List<HealthInfo>>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> healthPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Queue<string> healthQueue = new Queue<string>();
        bool healthWorker;
        int healthGeneration;   // F5 скидає кеш; результати старих запитів відкидаються
        Font healthFont;

        static bool HealthQueryable(DriveInfo d)
        {
            // Мережеві й оптичні диски не опитуємо: фізичного диска там немає, а запит може зависнути
            return d != null && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable);
        }

        void ClearHealthCache()
        {
            healthGeneration++;
            driveHealth.Clear();
            healthPending.Clear();
            healthQueue.Clear();
        }

        /// <summary>Малює колонку «Стан» кольором: увага — помаранчевий, погано — червоний.</summary>
        void SetupHealthColumn()
        {
            healthFont = new Font(Font, FontStyle.Bold);
            drivesList.ShowItemToolTips = true;
            // Обробник SetupShareBar уже відпрацював (DrawDefault = true); для колонки стану малюємо самі
            drivesList.DrawSubItem += (s, e) =>
            {
                if (e.ColumnIndex != DrvColHealth) return;
                e.DrawDefault = false;
                var d = e.Item.Tag as DriveInfo;
                HealthLevel level = HealthLevel.Unknown;
                List<HealthInfo> list;
                if (d != null && driveHealth.TryGetValue(d.RootDirectory.FullName, out list) && list.Count > 0) level = Worst(list).Level;
                bool sel = e.Item.Selected;
                using (var bg = new SolidBrush(sel ? SystemColors.Highlight : SystemColors.Window)) e.Graphics.FillRectangle(bg, e.Bounds);
                Color fg = sel ? SystemColors.HighlightText
                         : level == HealthLevel.Bad ? Color.FromArgb(200, 30, 30)
                         : level == HealthLevel.Warning ? Color.FromArgb(220, 110, 0)
                         : level == HealthLevel.Good ? Color.FromArgb(20, 130, 50) : Color.DimGray;
                var r = new Rectangle(e.Bounds.X + Dpi(4), e.Bounds.Y, e.Bounds.Width - Dpi(6), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, level >= HealthLevel.Warning ? healthFont : drivesList.Font, r, fg,
                                      TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            };
        }

        static HealthInfo Worst(List<HealthInfo> list)
        {
            // Unknown < Good < Warning < Bad; невідомий стан поступається будь-якому відомому
            return list.OrderByDescending(h => h.Level == HealthLevel.Unknown ? 0 : (int)h.Level).First();
        }

        static string ShortState(HealthLevel l)
        {
            switch (l)
            {
                case HealthLevel.Good: return "Добре";
                case HealthLevel.Warning: return "Увага";
                case HealthLevel.Bad: return "Погано";
                default: return "невідомо";
            }
        }

        /// <summary>Заповнює колонки стану з кешу; для дисків без даних ставить запит у фонову чергу.</summary>
        void FillHealthColumns()
        {
            foreach (ListViewItem it in drivesList.Items)
            {
                var d = it.Tag as DriveInfo;
                if (d != null && d.DriveType == DriveType.Network) continue;   // колонку «Стан» мережевих дисків веде StartNetworkPings
                if (!HealthQueryable(d)) { SetHealthCells(it, null); continue; }
                string root = d.RootDirectory.FullName;
                List<HealthInfo> list;
                if (driveHealth.TryGetValue(root, out list)) { SetHealthCells(it, list); continue; }
                it.SubItems[DrvColHealth].Text = "читаю…";
                if (healthPending.Add(root)) healthQueue.Enqueue(root);
            }
            if (!healthWorker && healthQueue.Count > 0) StartHealthWorker();
        }

        void SetHealthCells(ListViewItem it, List<HealthInfo> list)
        {
            if (list == null) { it.SubItems[DrvColHealth].Text = "—"; it.SubItems[DrvColTemp].Text = ""; it.SubItems[DrvColWear].Text = ""; it.ToolTipText = ""; return; }
            if (list.Count == 0)
            {
                it.SubItems[DrvColHealth].Text = "—";
                it.ToolTipText = "Під цим томом немає локального фізичного диска (віртуальний або мережевий том).";
                return;
            }
            var worst = Worst(list);
            it.SubItems[DrvColHealth].Text = worst.Level == HealthLevel.Unknown ? "невідомо" : worst.Summary;
            var temps = list.Where(h => h.TemperatureC.HasValue).Select(h => h.TemperatureC.Value).ToList();
            it.SubItems[DrvColTemp].Text = temps.Count > 0 ? temps.Max() + " °C" : "";
            var wear = list.Where(h => h.PercentUsed.HasValue).Select(h => h.PercentUsed.Value).ToList();
            it.SubItems[DrvColWear].Text = wear.Count > 0 ? wear.Max() + "%" : "";
            it.ToolTipText = string.Join("\n", list.Select(h => (h.Model.Length > 0 ? h.Model + ": " : "") + h.Summary +
                                                                 (h.Level == HealthLevel.Unknown && h.Note.Length > 0 ? " — " + h.Note : "")).ToArray()) +
                             "\nПравий клік → «Стан диска…» — подробиці.";
        }

        void StartHealthWorker()
        {
            healthWorker = true;
            int generation = healthGeneration;
            var roots = healthQueue.ToList();
            healthQueue.Clear();
            var t = new Thread(() =>
            {
                foreach (var root in roots)
                {
                    List<HealthInfo> list;
                    try { list = DiskHealth.Query(root); } catch (Exception) { list = new List<HealthInfo>(); }
                    string r = root;
                    Ui(() => HealthArrived(generation, r, list));
                }
                Ui(() =>
                {
                    healthWorker = false;
                    if (healthQueue.Count > 0) StartHealthWorker();
                });
            }) { IsBackground = true };
            t.Start();
        }

        void HealthArrived(int generation, string root, List<HealthInfo> list)
        {
            if (generation != healthGeneration) return;
            healthPending.Remove(root);
            driveHealth[root] = list;
            foreach (ListViewItem it in drivesList.Items)
            {
                var d = it.Tag as DriveInfo;
                if (d != null && string.Equals(d.RootDirectory.FullName, root, StringComparison.OrdinalIgnoreCase)) SetHealthCells(it, list);
            }
            drivesList.Invalidate();
            if (healthDialog != null && !healthDialog.IsDisposed && string.Equals(healthDialogRoot, root, StringComparison.OrdinalIgnoreCase))
                healthDialogText.Text = HealthReport(root, list);
        }

        Form healthDialog;
        TextBox healthDialogText;
        string healthDialogRoot;

        /// <summary>Вікно «Стан диска»: усі дані DiskHealth для кожного фізичного диска під томом.</summary>
        void ShowDriveHealth(string root)
        {
            if (root == null) return;
            List<HealthInfo> list;
            bool known = driveHealth.TryGetValue(root, out list);
            if (!known && healthPending.Add(root))
            {
                healthQueue.Enqueue(root);
                if (!healthWorker) StartHealthWorker();
            }

            using (var dlg = new Form
            {
                Text = "Стан диска " + root.TrimEnd('\\'), Icon = Icon, Font = Font, StartPosition = FormStartPosition.CenterParent,
                Size = new Size(Dpi(620), Dpi(560)), MinimizeBox = false, ShowInTaskbar = false
            })
            {
                var text = new TextBox
                {
                    Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                    Font = new Font("Consolas", 9.5f), BackColor = SystemColors.Window,
                    Text = known ? HealthReport(root, list) : "Читаю стан диска (SMART, Windows)… це може тривати кілька секунд."
                };
                var close = new Button { Text = "Закрити", AutoSize = true, DialogResult = DialogResult.Cancel };
                var copy = new Button { Text = "Копіювати", AutoSize = true };
                copy.Click += (s, e) => { try { Clipboard.SetText(text.Text); } catch { } };
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(Dpi(4)) };
                bottom.Controls.Add(close);
                bottom.Controls.Add(copy);
                dlg.Controls.Add(text);
                dlg.Controls.Add(bottom);
                dlg.CancelButton = close;
                dlg.Padding = new Padding(Dpi(6));
                healthDialog = dlg; healthDialogText = text; healthDialogRoot = root;
                text.Select(0, 0);
                dlg.ShowDialog(this);
                healthDialog = null; healthDialogText = null;
            }
        }

        static string HealthReport(string root, List<HealthInfo> list)
        {
            var sb = new StringBuilder();
            sb.Append("Том ").Append(root).Append("\r\n\r\n");
            if (list.Count == 0)
            {
                sb.Append("Під цим томом немає локального фізичного диска (віртуальний або мережевий том) — стан не визначається.\r\n");
                return sb.ToString();
            }
            foreach (var h in list)
            {
                sb.Append(h.DiskNumber >= 0 ? "Фізичний диск " + h.DiskNumber : "Фізичний диск").Append(h.Model.Length > 0 ? ": " + h.Model : "").Append("\r\n");
                sb.Append("Стан: ").Append(h.Summary).Append("\r\n");
                int width = h.Details.Count == 0 ? 0 : h.Details.Max(kv => kv.Key.Length);
                foreach (var kv in h.Details) sb.Append("  ").Append(kv.Key.PadRight(width)).Append("  ").Append(kv.Value).Append("\r\n");
                sb.Append("Джерело: ").Append(h.Source.Length > 0 ? h.Source : "немає даних").Append("\r\n");
                if (h.Note.Length > 0) sb.Append("Примітка: ").Append(h.Note).Append("\r\n");
                sb.Append("\r\n");
            }
            sb.Append("Лише читання: програма не надсилає дискам жодних команд запису.");
            return sb.ToString();
        }
    }
}
