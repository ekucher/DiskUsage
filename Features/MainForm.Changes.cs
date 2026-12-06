// Вкладка «Зміни»: знімки дерева після кожного сканування (Snapshots) і порівняння їх між собою або з поточним сканом.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace DiskUsage
{
    /// <summary>Невеликі налаштування програми: файл «ключ=значення» у %LOCALAPPDATA%\DiskUsage.</summary>
    static class AppSettings
    {
        /// <summary>Каталог налаштувань; для тестів можна перевизначити.</summary>
        public static string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskUsage");

        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        static Dictionary<string, string> Read()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath)) return d;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return d;
        }

        public static string GetString(string key, string fallback)
        {
            string v;
            return Read().TryGetValue(key, out v) ? v : fallback;
        }

        public static string SetString(string key, string value)
        {
            try
            {
                var d = Read();
                d[key] = value;
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, d.Select(kv => kv.Key + "=" + kv.Value).ToArray());
                return null;
            }
            catch (IOException ex) { return ex.Message; }
            catch (UnauthorizedAccessException ex) { return ex.Message; }
        }

        public static bool GetBool(string key, bool fallback)
        {
            string v;
            if (!Read().TryGetValue(key, out v)) return fallback;
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Записує значення; помилку запису повертає текстом (null — гаразд).</summary>
        public static string SetBool(string key, bool value)
        {
            try
            {
                var d = Read();
                d[key] = value ? "1" : "0";
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, d.Select(kv => kv.Key + "=" + kv.Value).ToArray());
                return null;
            }
            catch (IOException ex) { return ex.Message; }
            catch (UnauthorizedAccessException ex) { return ex.Message; }
        }
    }

    sealed partial class MainForm
    {
        const int SnapshotsKept = 10;
        const string SaveSnapshotsKey = "SaveSnapshots";
        const string SnapshotGroupLabel = "[дрібні файли]";   // як Snapshots позначає групу дрібних файлів у шляху
        static readonly long[] DiffMinDeltas = { 1L << 20, 10L << 20, 100L << 20, 1L << 30 };
        // Колонки списку змін
        const int DColPath = 0, DColOld = 1, DColNew = 2, DColDelta = 3, DColKind = 4;

        CheckBox snapAutoSave;
        ToolStripButton snapCompareCurrent, snapCompareTwo, snapDelete;
        ToolStripComboBox diffMinDelta;
        BufferedListView snapList, diffList;
        Label diffHeader;
        DiffRow[] diffRows = new DiffRow[0];
        int diffSortColumn = -1;    // -1 — порядок Compare (за |зміною|)
        bool diffSortAscending;
        Node diffOld, diffNew;      // останні порівняні дерева (для перерахунку з іншим порогом)
        string diffTitle = "";
        string diffRootName = "";   // корінь порівняних дерев (шляхи в списку — відносно нього)
        int snapListVersion;        // щоб застарілий фоновий перелік не перезаписав новіший
        int diffVersion;            // щоб застарілий результат порівняння не перезаписав новіший або очищений
        readonly object treeLock = new object();   // живе дерево змінюють лише під цим замком; фонові читачі (знімок, копія для порівняння) беруть його на час обходу

        void BuildChangesTab()
        {
            snapAutoSave = new CheckBox
            {
                Text = "Зберігати знімок після сканування", AutoSize = true, BackColor = Color.Transparent,
                Checked = AppSettings.GetBool(SaveSnapshotsKey, true)
            };
            snapAutoSave.CheckedChanged += (s, e) =>
            {
                string err = AppSettings.SetBool(SaveSnapshotsKey, snapAutoSave.Checked);
                if (err != null) statusLabel.Text = "Не вдалося зберегти налаштування: " + err;
            };
            snapCompareCurrent = new ToolStripButton("Порівняти з поточним") { ToolTipText = "Що змінилося від вибраного знімка до останнього сканування" };
            snapCompareCurrent.Click += (s, e) => CompareWithCurrent();
            snapCompareTwo = new ToolStripButton("Порівняти два вибрані") { ToolTipText = "Виділіть два знімки (Ctrl + клік)" };
            snapCompareTwo.Click += (s, e) => CompareTwoSnapshots();
            snapDelete = new ToolStripButton("Видалити") { ToolTipText = "Видалити вибрані знімки" };
            snapDelete.Click += (s, e) => DeleteSnapshots();
            diffMinDelta = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = Dpi(80) };
            foreach (var d in DiffMinDeltas) diffMinDelta.Items.Add(Display.Size(d));
            diffMinDelta.SelectedIndex = 0;
            diffMinDelta.SelectedIndexChanged += (s, e) => RecomputeDiff();

            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Padding = new Padding(Dpi(6), Dpi(2), Dpi(6), Dpi(2)) };
            bar.Items.AddRange(new ToolStripItem[]
            {
                new ToolStripControlHost(snapAutoSave), new ToolStripSeparator(),
                snapCompareCurrent, snapCompareTwo, snapDelete, new ToolStripSeparator(),
                new ToolStripLabel("Зміни від:"), diffMinDelta
            });

            snapList = new BufferedListView { MultiSelect = true };
            snapList.Columns.Add("Знімок", Dpi(170));
            snapList.Columns.Add("На диску", Dpi(100), HorizontalAlignment.Right);
            snapList.Columns.Add("Файлів", Dpi(110), HorizontalAlignment.Right);
            snapList.Columns.Add("Папок", Dpi(100), HorizontalAlignment.Right);
            snapList.Columns.Add("Корінь", Dpi(400));
            snapList.SelectedIndexChanged += (s, e) => UpdateSnapshotButtons();
            snapList.DoubleClick += (s, e) => CompareWithCurrent();
            snapList.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) DeleteSnapshots(); };

            diffList = new BufferedListView { VirtualMode = true, ShowItemToolTips = true };
            diffList.Columns.Add("Шлях (відносно кореня скану)", Dpi(640));
            diffList.Columns.Add("Було", Dpi(90), HorizontalAlignment.Right);
            diffList.Columns.Add("Стало", Dpi(90), HorizontalAlignment.Right);
            diffList.Columns.Add("Зміна", Dpi(100), HorizontalAlignment.Right);
            diffList.Columns.Add("Тип зміни", Dpi(180));
            diffList.RetrieveVirtualItem += (s, e) => e.Item = e.ItemIndex < diffRows.Length ? MakeDiffItem(diffRows[e.ItemIndex]) : diffList.BlankItem();
            diffList.ColumnClick += (s, e) =>
            {
                if (diffSortColumn == e.Column) diffSortAscending = !diffSortAscending;
                else { diffSortColumn = e.Column; diffSortAscending = e.Column == DColPath || e.Column == DColKind; }
                SortDiff();
            };
            diffList.DoubleClick += (s, e) => GoToDiffRow();
            diffList.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) GoToDiffRow(); };
            diffHeader = new Label
            {
                Dock = DockStyle.Top, Height = Dpi(26), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
                Padding = new Padding(Dpi(8), 0, Dpi(8), 0), BackColor = Theme.P.Band,
                Text = "Виберіть знімок і натисніть «Порівняти з поточним» (або подвійний клік), або виділіть два знімки."
            };
            Theme.Back(diffHeader, BackRole.Band);

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = Dpi(5) };
            split.Panel1.Controls.Add(snapList);
            split.Panel2.Controls.Add(diffList);
            split.Panel2.Controls.Add(diffHeader);
            tabChanges.Controls.Add(split);
            tabChanges.Controls.Add(MakeHint("Знімок зберігається після кожного повного сканування, до " + SnapshotsKept +
                                             " на папку. Зелене — місце звільнилося, червоне — зросло. Подвійний клік по зміні — перейти до папки в дереві."));
            tabChanges.Controls.Add(bar);
            split.SplitterDistance = Dpi(150);
            UpdateSnapshotButtons();
        }

        void UpdateSnapshotButtons()
        {
            if (snapList == null) return;
            int n = snapList.SelectedItems.Count;
            snapCompareCurrent.Enabled = n == 1 && rootNode != null && !scanning;
            snapCompareTwo.Enabled = n == 2;
            snapDelete.Enabled = n > 0;
        }

        // ─── Збереження після сканування ───

        /// <summary>Викликається наприкінці ScanDone: знімок, тека за замовчуванням для дублікатів, перелік знімків.</summary>
        void OnScanCompleted(Node previousRoot, bool completed)
        {
            SetDefaultDupFolder(rootNode.Name);
            diffVersion++;   // порівняння, розпочате до цього скану, застаріло
            if (previousRoot == null || !string.Equals(previousRoot.Name, rootNode.Name, StringComparison.OrdinalIgnoreCase))
                ClearDiff("Виберіть знімок і натисніть «Порівняти з поточним» (або подвійний клік), або виділіть два знімки.");
            if (completed && snapAutoSave.Checked) SaveSnapshotInBackground();
            else RefreshSnapshotList();
        }

        void SaveSnapshotInBackground()
        {
            // Копію дерева не робимо (вона подвоює пам'ять і заморожує інтерфейс на великих деревах): фоновий потік
            // серіалізує живе дерево в компактний буфер під treeLock — видалення й розгортання груп чекають цей
            // короткий обхід без диска, а стиснення й запис на диск уже йдуть без замка.
            var tree = rootNode;
            DateTime taken = scanTime;
            var t = new Thread(() =>
            {
                string error = null;
                try
                {
                    Snapshots.Captured captured;
                    lock (treeLock) captured = Snapshots.Capture(tree, taken);
                    Snapshots.Save(captured);
                    Snapshots.Prune(captured.Root, SnapshotsKept);
                }
                catch (Exception ex) { error = ex.Message; }
                Ui(() =>
                {
                    if (error != null) statusLabel.Text += "   •   ⚠ знімок не збережено: " + error;
                    else if (!scanning && statusLabel.Text.Length > 0 && rootNode != null && rootNode.Name == tree.Name &&
                             (statusLabel.Text.StartsWith("Готово") || statusLabel.Text.StartsWith("Перервано")))
                        statusLabel.Text += "   •   знімок збережено";
                    RefreshSnapshotList();
                });
            }) { IsBackground = false };   // не фоновий: закриття вікна одразу після скану не губить знімок і не лишає *.tmp
            t.Start();
        }

        /// <summary>Перечитує список знімків поточного кореня у фоновому потоці.</summary>
        void RefreshSnapshotList()
        {
            if (snapList == null) return;
            int version = ++snapListVersion;
            if (rootNode == null)
            {
                snapList.Items.Clear();
                UpdateSnapshotButtons();
                return;
            }
            string root = rootNode.Name;
            var t = new Thread(() =>
            {
                List<SnapshotInfo> list;
                try { list = Snapshots.List(root); } catch (Exception) { list = new List<SnapshotInfo>(); }
                Ui(() => { if (version == snapListVersion) FillSnapshotList(list); });
            }) { IsBackground = true };
            t.Start();
        }

        void FillSnapshotList(List<SnapshotInfo> list)
        {
            var selected = new HashSet<string>(snapList.SelectedItems.Cast<ListViewItem>().Select(i => ((SnapshotInfo)i.Tag).File),
                                               StringComparer.OrdinalIgnoreCase);
            snapList.BeginUpdate();
            snapList.Items.Clear();
            foreach (var s in list)
            {
                var it = new ListViewItem(s.Taken.ToString("yyyy-MM-dd  HH:mm:ss")) { Tag = s };
                it.SubItems.Add(Display.Size(s.TotalSize));
                it.SubItems.Add(Display.Num(s.Files));
                it.SubItems.Add(Display.Num(s.Dirs));
                it.SubItems.Add(s.Root);
                if (selected.Contains(s.File)) it.Selected = true;
                snapList.Items.Add(it);
            }
            snapList.EndUpdate();
            UpdateSnapshotButtons();
        }

        List<SnapshotInfo> SelectedSnapshots()
        {
            return snapList.SelectedItems.Cast<ListViewItem>().Select(i => (SnapshotInfo)i.Tag).ToList();
        }

        void DeleteSnapshots()
        {
            var sel = SelectedSnapshots();
            if (sel.Count == 0) return;
            if (MessageBox.Show(this, "Видалити " + (sel.Count == 1 ? "знімок від " + sel[0].Taken.ToString("yyyy-MM-dd HH:mm") : sel.Count + " знімки(-ів)") + "?\n\n" +
                                      "Це лише записи для порівняння; файли на диску не зачіпаються.",
                                "Видалення знімків", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            var errors = new List<string>();
            foreach (var s in sel)
            {
                try { Snapshots.Delete(s.File); }
                catch (IOException ex) { errors.Add(ex.Message); }
                catch (UnauthorizedAccessException ex) { errors.Add(ex.Message); }
            }
            if (errors.Count > 0) MessageBox.Show(this, "Не вдалося видалити:\n" + string.Join("\n", errors), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshSnapshotList();
        }

        // ─── Порівняння ───

        void CompareWithCurrent()
        {
            var sel = SelectedSnapshots();
            if (sel.Count != 1 || rootNode == null || scanning) return;
            var snap = sel[0];
            var current = rootNode;   // копію робить фоновий потік під treeLock
            string title = "Знімок " + snap.Taken.ToString("yyyy-MM-dd HH:mm") + "  →  поточний скан " +
                           (scanTime == DateTime.MinValue ? "" : scanTime.ToString("yyyy-MM-dd HH:mm"));
            LoadAndCompare(new[] { snap.File }, current, title);
        }

        void CompareTwoSnapshots()
        {
            var sel = SelectedSnapshots();
            if (sel.Count != 2) return;
            sel.Sort((a, b) => a.Taken.CompareTo(b.Taken));
            string title = "Знімок " + sel[0].Taken.ToString("yyyy-MM-dd HH:mm") + "  →  знімок " + sel[1].Taken.ToString("yyyy-MM-dd HH:mm");
            LoadAndCompare(new[] { sel[0].File, sel[1].File }, null, title);
        }

        /// <summary>Читає знімки у фоновому потоці й порівнює: старіший — files[0], новіший — files[1] або current.</summary>
        void LoadAndCompare(string[] files, Node current, string title)
        {
            ClearDiff("Читаю знімок…");   // збільшує diffVersion
            int version = diffVersion;
            Cursor = Cursors.AppStarting;
            long minDelta = DiffMinDeltas[Math.Max(0, diffMinDelta.SelectedIndex)];
            var t = new Thread(() =>
            {
                Node older = null, newer = null;
                List<DiffRow> rows = null;
                string error = null;
                try
                {
                    older = Snapshots.Load(files[0]);
                    if (current != null)
                    {
                        // Незалежна копія поточного дерева: порівняння тримає її, поки користувач видаляє файли в живому
                        lock (treeLock) newer = CloneTree(current, null);
                    }
                    else newer = Snapshots.Load(files[1]);
                    rows = Snapshots.Compare(older, newer, minDelta);
                }
                catch (Exception ex) { error = ex.Message; }
                Ui(() =>
                {
                    if (version != diffVersion) return;   // тим часом почали інше порівняння, очистили результат або пересканували
                    Cursor = Cursors.Default;
                    if (error != null) { ClearDiff("⚠ " + error); return; }
                    diffOld = older; diffNew = newer; diffTitle = title;
                    ShowDiff(rows);
                });
            }) { IsBackground = true };
            t.Start();
        }

        /// <summary>Перераховує порівняння тих самих дерев з новим порогом (дерева вже в пам'яті).</summary>
        void RecomputeDiff()
        {
            if (diffOld == null || diffNew == null) return;
            long minDelta = DiffMinDeltas[Math.Max(0, diffMinDelta.SelectedIndex)];
            Node older = diffOld, newer = diffNew;
            int version = ++diffVersion;
            Cursor = Cursors.AppStarting;
            var t = new Thread(() =>
            {
                List<DiffRow> rows = null; string error = null;
                try { rows = Snapshots.Compare(older, newer, minDelta); } catch (Exception ex) { error = ex.Message; }
                Ui(() =>
                {
                    if (version != diffVersion) return;   // тим часом порівняли інше або очистили результат
                    Cursor = Cursors.Default;
                    if (error != null) ClearDiff("⚠ " + error); else ShowDiff(rows);
                });
            }) { IsBackground = true };
            t.Start();
        }

        void ClearDiff(string message)
        {
            diffVersion++;
            Cursor = Cursors.Default;
            diffOld = diffNew = null;
            if (diffList == null) { diffRows = new DiffRow[0]; return; }
            diffList.ReplaceRows(() => diffRows = new DiffRow[0], 0);
            diffHeader.Text = message;
            diffHeader.ForeColor = Theme.P.SurfaceText;
        }

        void ShowDiff(List<DiffRow> rows)
        {
            var shown = rows.ToArray();
            diffSortColumn = -1;
            diffRootName = diffNew.Name;
            diffList.ReplaceRows(() => diffRows = shown, shown.Length);
            long delta = diffNew.Size - diffOld.Size;
            bool incomplete = Snapshots.IsIncomplete(diffOld) || Snapshots.IsIncomplete(diffNew);
            diffHeader.Text = diffTitle + "     було " + Display.Size(diffOld.Size) + ", стало " + Display.Size(diffNew.Size) +
                              ", зміна " + SignedSize(delta) + "   •   змін: " + Display.Num(diffRows.Length) +
                              (incomplete ? "   •   ⚠ дані неповні (скан перервано або є недоступні папки) — цифри приблизні" : "");
            diffHeader.ForeColor = incomplete ? Theme.P.Warning : Theme.P.SurfaceText;
        }

        static string SignedSize(long delta)
        {
            return delta > 0 ? "+" + Display.Size(delta) : delta < 0 ? "−" + Display.Size(-delta) : "0";
        }

        ListViewItem MakeDiffItem(DiffRow r)
        {
            var it = new ListViewItem(RelativePath(r.Path, diffRootName)) { Tag = r, UseItemStyleForSubItems = false, ToolTipText = r.Path };
            it.SubItems.Add(r.OldSize > 0 || r.Change != "нове" ? Display.Size(r.OldSize) : "—");
            it.SubItems.Add(r.NewSize > 0 || r.Change != "видалено" ? Display.Size(r.NewSize) : "—");
            var d = it.SubItems.Add(SignedSize(r.Delta));
            d.ForeColor = r.Delta > 0 ? Theme.P.Error : r.Delta < 0 ? Theme.P.Good : Theme.P.WindowText;
            var k = it.SubItems.Add(r.Change + (r.Incomplete ? ", дані неповні" : ""));
            if (r.Incomplete) k.ForeColor = Theme.P.Warning;
            return it;
        }

        void SortDiff()
        {
            Comparison<DiffRow> cmp;
            switch (diffSortColumn)
            {
                case DColPath: cmp = (a, b) => string.Compare(a.Path, b.Path, StringComparison.CurrentCultureIgnoreCase); break;
                case DColOld: cmp = (a, b) => a.OldSize.CompareTo(b.OldSize); break;
                case DColNew: cmp = (a, b) => a.NewSize.CompareTo(b.NewSize); break;
                case DColKind: cmp = (a, b) => string.Compare(a.Change, b.Change, StringComparison.CurrentCulture); break;
                default: cmp = (a, b) => a.Delta.CompareTo(b.Delta); break;
            }
            bool asc = diffSortAscending;
            // Стабільно: за рівних значень — за розміром зміни
            var order = diffRows.Select((r, i) => new KeyValuePair<DiffRow, int>(r, i)).ToList();
            order.Sort((x, y) =>
            {
                int c = asc ? cmp(x.Key, y.Key) : cmp(y.Key, x.Key);
                return c != 0 ? c : x.Value.CompareTo(y.Value);
            });
            var sorted = order.Select(kv => kv.Key).ToArray();
            diffList.ReplaceRows(() => diffRows = sorted, sorted.Length);
        }

        /// <summary>Переходить до папки (файлу) рядка змін у дереві поточного скану, якщо вона там є.</summary>
        void GoToDiffRow()
        {
            if (diffList.SelectedIndices.Count == 0) return;
            int index = diffList.SelectedIndices[0];
            if (index >= diffRows.Length) return;
            var r = diffRows[index];
            string path = r.Path;
            bool group = path.EndsWith("\\" + SnapshotGroupLabel);
            if (group) path = path.Substring(0, path.Length - SnapshotGroupLabel.Length - 1);
            var n = FindNode(path);
            if (n == null)
            {
                statusLabel.Text = rootNode == null ? "Немає поточного скану" : "У поточному дереві цього немає (видалено або не скановано): " + r.Path;
                return;
            }
            if (group && n.IsDir)
            {
                var g = (n.Children ?? Node.None).FirstOrDefault(c => c.IsGroup);
                tabs.SelectedTab = tabFolders;
                ShowNode(n, g);
                return;
            }
            GoToNode(n);
        }
    }
}
