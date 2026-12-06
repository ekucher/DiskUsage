// Вкладка «Дублікати»: пошук файлів з однаковим вмістом (DuplicateFinder) і видалення зайвих копій у кошик.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace DiskUsage
{
    sealed partial class MainForm
    {
        /// <summary>Рядок списку дублікатів: заголовок групи (File == null) або один файл групи.</summary>
        sealed class DupRow
        {
            public DuplicateGroup Group;
            public DuplicateFile File;
        }

        static readonly long[] DupMinSizes = { 100L << 10, 1L << 20, 10L << 20, 100L << 20 };

        ToolStripTextBox dupFolder;
        ToolStripComboBox dupMinSize;
        ToolStripButton dupFind, dupStop, dupBrowse;
        ToolStripLabel dupSummary;
        BufferedListView dupList;
        ContextMenuStrip dupCtx;
        ToolStripMenuItem miDupOpen, miDupExplorer, miDupCopy, miDupDelete;
        List<DupRow> dupRows = new List<DupRow>();
        DuplicateResult dupResult;
        bool dupRunning;
        volatile bool dupCancel;
        string dupSearchFolder = "";   // де шукали (шляхи в списку показано відносно неї)
        string dupAutoFolder = "";   // папка, підставлена автоматично (корінь скану); якщо користувач її не міняв — оновлюємо після нового скану
        Font dupHeaderFont;

        void BuildDupsTab()
        {
            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Padding = new Padding(Dpi(6), Dpi(2), Dpi(6), Dpi(2)) };
            dupFolder = new ToolStripTextBox { AutoSize = false, Width = Dpi(320), ToolTipText = "Папка, у якій шукати дублікати (разом з усіма вкладеними)" };
            dupBrowse = new ToolStripButton("Огляд…");
            dupBrowse.Click += (s, e) => BrowseDupFolder();
            dupMinSize = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = Dpi(80) };
            foreach (var size in DupMinSizes) dupMinSize.Items.Add(Display.Size(size));
            dupMinSize.SelectedIndex = 1;
            dupFind = new ToolStripButton("🔍 Знайти") { ToolTipText = "Шукати файли з однаковим вмістом" };
            dupFind.Click += (s, e) => StartDupSearch();
            dupStop = new ToolStripButton("■ Стоп") { Enabled = false };
            dupStop.Click += (s, e) => { dupCancel = true; dupStop.Enabled = false; };
            dupSummary = new ToolStripLabel { Alignment = ToolStripItemAlignment.Right, ForeColor = Color.DimGray };
            dupFolder.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { StartDupSearch(); e.SuppressKeyPress = true; } };
            bar.Items.AddRange(new ToolStripItem[]
            {
                new ToolStripLabel("Папка:"), dupFolder, dupBrowse, new ToolStripSeparator(),
                new ToolStripLabel("Від:"), dupMinSize, new ToolStripSeparator(), dupFind, dupStop, dupSummary
            });

            dupList = new BufferedListView { VirtualMode = true, SmallImageList = icons, MultiSelect = true, ShowItemToolTips = true };
            dupList.Columns.Add("Файл", Dpi(760));
            dupList.Columns.Add("Розмір", Dpi(90), HorizontalAlignment.Right);
            dupList.Columns.Add("Змінено", Dpi(130));
            dupHeaderFont = new Font(Font, FontStyle.Bold);
            dupList.RetrieveVirtualItem += (s, e) => e.Item = e.ItemIndex < dupRows.Count ? MakeDupItem(dupRows[e.ItemIndex]) : dupList.BlankItem();
            dupList.DoubleClick += (s, e) => { var f = SelectedDupFiles().FirstOrDefault(); if (f != null) ShowPathInExplorer(f.Path); };
            dupList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Delete) DeleteDuplicates();
                else if (e.KeyCode == Keys.Enter) { var f = SelectedDupFiles().FirstOrDefault(); if (f != null) ShowPathInExplorer(f.Path); }
                else if (e.KeyCode == Keys.A && e.Control) { for (int i = 0; i < dupRows.Count; i++) dupList.SelectedIndices.Add(i); }
            };

            dupCtx = new ContextMenuStrip();
            miDupOpen = new ToolStripMenuItem("Відкрити", null, (s, e) => { var f = SelectedDupFiles().FirstOrDefault(); if (f != null && ShellCanHandle(f.Path)) ShellStart(f.Path, null); });
            miDupExplorer = new ToolStripMenuItem("Показати в Провіднику", null, (s, e) => { var f = SelectedDupFiles().FirstOrDefault(); if (f != null) ShowPathInExplorer(f.Path); });
            miDupCopy = new ToolStripMenuItem("Копіювати шлях", null, (s, e) =>
            {
                var paths = SelectedDupFiles().Select(f => f.Path).ToArray();
                if (paths.Length > 0) try { Clipboard.SetText(string.Join(Environment.NewLine, paths)); } catch { }
            });
            miDupDelete = new ToolStripMenuItem("Видалити в кошик…", null, (s, e) => DeleteDuplicates());
            dupCtx.Items.AddRange(new ToolStripItem[] { miDupOpen, miDupExplorer, miDupCopy, new ToolStripSeparator(), miDupDelete });
            dupCtx.Opening += (s, e) =>
            {
                int n = SelectedDupFiles().Count;
                if (n == 0) { e.Cancel = true; return; }
                miDupOpen.Enabled = miDupExplorer.Enabled = n == 1;
                miDupDelete.Enabled = !dupRunning && !scanning;
                miDupDelete.Text = n == 1 ? "Видалити в кошик…" : "Видалити в кошик (" + n + " " + Plural(n, "файл", "файли", "файлів") + ")…";
            };
            dupList.ContextMenuStrip = dupCtx;

            tabDups.Controls.Add(dupList);
            tabDups.Controls.Add(MakeHint("Порівнюється вміст (SHA-256), а не імена; жорсткі посилання на один файл дублікатами не вважаються. " +
                                          "Виділіть зайві копії (Ctrl/Shift + клік) → Delete або правий клік. Подвійний клік — показати в Провіднику."));
            tabDups.Controls.Add(bar);
            // Поки вкладка була прихована, файли могли видалити в дереві чи іншою програмою — прибираємо їх зі списку
            tabDups.VisibleChanged += (s, e) => { if (tabDups.Visible) PruneVanishedDups(); };
            UpdateDupsUi();
        }

        ListViewItem MakeDupItem(DupRow r)
        {
            if (r.File == null)
            {
                var g = r.Group;
                var head = new ListViewItem(Display.Size(g.Size) + " × " + g.Files.Count + " " + Plural(g.Files.Count, "копія", "копії", "копій") +
                                            "   —   зайве: " + Display.Size(g.Wasted))
                {
                    Tag = r, Font = dupHeaderFont, BackColor = Color.FromArgb(240, 243, 248), ImageIndex = -1
                };
                head.SubItems.Add(Display.Size(g.Size));
                head.SubItems.Add("");
                return head;
            }
            var f = r.File;
            // Шлях відносно папки пошуку, щоб ім'я файлу не обрізалося; повний — у підказці
            var it = new ListViewItem("    " + RelativePath(f.Path, dupSearchFolder), IconForExt(Scanner.ExtOf(f.Path))) { Tag = r, ToolTipText = f.Path };
            it.SubItems.Add(Display.Size(f.Size));
            it.SubItems.Add(f.Modified == DateTime.MinValue ? "" : f.Modified.ToString("yyyy-MM-dd HH:mm"));
            return it;
        }

        /// <summary>Українська форма слова для числа: 1 файл, 2 файли, 5 файлів.</summary>
        static string Plural(long n, string one, string few, string many)
        {
            long t = Math.Abs(n) % 100, u = t % 10;
            if (t >= 11 && t <= 14) return many;
            if (u == 1) return one;
            if (u >= 2 && u <= 4) return few;
            return many;
        }

        void UpdateDupsUi()
        {
            if (dupFind == null) return;
            dupFind.Enabled = !dupRunning && !scanning;
            dupFind.ToolTipText = scanning ? "Дочекайтеся кінця сканування" : "Шукати файли з однаковим вмістом";
            dupStop.Enabled = dupRunning && !dupCancel;
            dupFolder.Enabled = dupBrowse.Enabled = dupMinSize.Enabled = !dupRunning;
        }

        void BrowseDupFolder()
        {
            using (var dlg = new FolderBrowserDialog { Description = "Де шукати дублікати", ShowNewFolderButton = false })
            {
                string cur = dupFolder.Text.Trim();
                if (Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) == DialogResult.OK) dupFolder.Text = dlg.SelectedPath;
            }
        }

        /// <summary>Після нового скану підставляє його корінь, якщо користувач не вписав свою папку.</summary>
        void SetDefaultDupFolder(string root)
        {
            if (dupFolder == null || dupRunning) return;
            string cur = dupFolder.Text.Trim();
            if (cur.Length == 0 || string.Equals(cur, dupAutoFolder, StringComparison.OrdinalIgnoreCase))
            {
                dupFolder.Text = root;
                dupAutoFolder = root;
            }
        }

        void StartDupSearch()
        {
            if (dupRunning || scanning) return;
            string folder = dupFolder.Text.Trim().Trim('"');
            if (folder.Length == 0 && rootNode != null) folder = rootNode.Name;
            try { folder = Path.GetFullPath(folder); } catch { }
            if (folder.Length == 0 || !Directory.Exists(folder))
            {
                MessageBox.Show(this, "Папку не знайдено:\n" + folder, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (Native.IsRemotePath(folder) &&
                MessageBox.Show(this, "Це мережевий шар (NAS). Щоб знайти дублікати, програма має ПРОЧИТАТИ по мережі вміст кожного файлу з однаковим розміром — " +
                                      "для великих шарів це може тривати години й навантажить NAS і мережу.\n\nВидаляти файли на NAS ця програма не вміє: результат лише для перегляду.\n\nПродовжити пошук?",
                                "Пошук дублікатів на NAS", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            dupFolder.Text = folder;
            long minSize = DupMinSizes[Math.Max(0, dupMinSize.SelectedIndex)];

            dupRunning = true;
            dupCancel = false;
            dupResult = null;
            dupList.ReplaceRows(() => dupRows = new List<DupRow>(), 0);
            dupSummary.Text = "";
            progress.Visible = true;
            progress.Style = ProgressBarStyle.Marquee;
            statusLabel.Text = "Дублікати: збір файлів…";
            UpdateDupsUi();

            var t = new Thread(() =>
            {
                DuplicateResult res;
                try { res = DuplicateFinder.Run(folder, minSize, () => dupCancel, p => DupProgress(p)); }
                catch (Exception ex) { res = null; Ui(() => DupFailed(ex)); return; }
                Ui(() => DupDone(res, folder, minSize));
            }) { IsBackground = true };
            t.Start();
        }

        /// <summary>BeginInvoke, що не падає, коли вікно вже закривається.</summary>
        void Ui(MethodInvoker a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void DupProgress(DuplicateProgress p)
        {
            Ui(() =>
            {
                if (!dupRunning || scanning) return;
                string text = "Дублікати — " + p.Phase;
                if (p.Total > 0)
                {
                    bool bytes = p.Phase.StartsWith("Повне");
                    text += ": " + Display.Pct((double)p.Done / p.Total) + " (" +
                            (bytes ? Display.Size(p.Done) + " з " + Display.Size(p.Total) : Display.Num(p.Done) + " з " + Display.Num(p.Total) + " файлів") + ")";
                    progress.Style = ProgressBarStyle.Continuous;
                    progress.Maximum = 1000;
                    progress.Value = (int)Math.Max(0, Math.Min(1000, p.Done * 1000 / p.Total));
                }
                else
                {
                    text += ": знайдено файлів " + Display.Num(p.Done);
                    progress.Style = ProgressBarStyle.Marquee;
                }
                string cur = p.Current ?? "";
                if (cur.Length > 80) cur = "…" + cur.Substring(cur.Length - 79);
                statusLabel.Text = text + "   " + cur;
            });
        }

        void DupFinished()
        {
            dupRunning = false;
            if (!scanning) progress.Visible = false;
            UpdateDupsUi();
        }

        void DupFailed(Exception ex)
        {
            DupFinished();
            statusLabel.Text = "Дублікати: помилка";
            MessageBox.Show(this, "Помилка пошуку дублікатів:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        void DupDone(DuplicateResult res, string folder, long minSize)
        {
            DupFinished();
            if (res.Cancelled)
            {
                dupSummary.Text = "зупинено";
                if (!scanning) statusLabel.Text = "Пошук дублікатів зупинено: " + folder;
                return;
            }
            dupResult = res;
            dupSearchFolder = folder;
            ShowDupGroups();
            if (!scanning)
                statusLabel.Text = "Дублікати в " + folder + " (від " + Display.Size(minSize) + "): " + dupSummary.Text +
                                   "   •   перевірено файлів: " + Display.Num(res.FilesScanned);
        }

        /// <summary>Перебудовує рядки списку й підсумок з dupResult.</summary>
        void ShowDupGroups()
        {
            var rows = new List<DupRow>();
            long wasted = 0;
            foreach (var g in dupResult.Groups)
            {
                rows.Add(new DupRow { Group = g });
                foreach (var f in g.Files) rows.Add(new DupRow { Group = g, File = f });
                wasted += g.Wasted;
            }
            dupResult.TotalWasted = wasted;
            dupList.ReplaceRows(() => dupRows = rows, rows.Count);
            int n = dupResult.Groups.Count;
            string summary = n == 0 ? "дублікатів не знайдено"
                           : n + " " + Plural(n, "група", "групи", "груп") + ", зайве " + Display.Size(wasted);
            string note = dupResult.Note();
            dupSummary.Text = note.Length > 0 ? summary + "   (" + note + ")" : summary;
        }

        List<DuplicateFile> SelectedDupFiles()
        {
            var list = new List<DuplicateFile>();
            foreach (int i in dupList.SelectedIndices)
                if (i < dupRows.Count && dupRows[i].File != null) list.Add(dupRows[i].File);
            return list;
        }

        void ShowPathInExplorer(string path)
        {
            if (!ShellCanHandle(path)) return;
            if (File.Exists(path)) ShellStart("explorer.exe", "/select,\"" + path + "\"");
            else if (Directory.Exists(path)) ShellStart("explorer.exe", "\"" + path + "\"");
            else MessageBox.Show(this, "Файлу вже немає на місці:\n" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>Видаляє в кошик виділені файли груп. Не дає прибрати всі копії групи; перед видаленням перевіряє,
        /// що дані пошуку ще правдиві (див. DuplicateFinder.VerifyBeforeDelete).</summary>
        void DeleteDuplicates()
        {
            if (dupRunning || scanning || dupResult == null) return;
            var files = SelectedDupFiles();
            if (files.Count == 0) return;
            var selected = new HashSet<DuplicateFile>(files);

            // Хоча б одна копія кожної групи має лишитися
            var touched = new List<DuplicateGroup>();
            int volatileOnly = 0;
            string volatileExample = null;
            foreach (var g in dupResult.Groups)
            {
                int picked = g.Files.Count(f => selected.Contains(f));
                if (picked == 0) continue;
                if (picked == g.Files.Count)
                {
                    MessageBox.Show(this, "Виділено всі копії файлу:\n" + g.Files[0].Path + "\n\nЛиште невиділеною хоча б одну копію — " +
                                          "інакше вміст зникне повністю.", "Видалення дублікатів", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                touched.Add(g);
                var keptCopies = g.Files.Where(f => !selected.Contains(f)).ToList();
                if (keptCopies.All(f => DuplicateFinder.IsTempOrCache(f.Path)))
                {
                    volatileOnly++;
                    if (volatileExample == null) volatileExample = keptCopies[0].Path;
                }
            }
            foreach (var f in files) if (!ShellCanHandle(f.Path)) return;
            var onNas = files.FirstOrDefault(f => Native.IsRemotePath(f.Path));
            if (onNas != null)
            {
                MessageBox.Show(this, NetworkReadOnlyNote(onNas.Path) + "\n\nФайл на шарі:\n" + onNas.Path, "Видалення вимкнено",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            long total = files.Sum(f => f.Allocated);
            var noBin = files.Where(f => !Drives.HasRecycleBin(f.Path)).ToList();
            var sb = new System.Text.StringBuilder();
            foreach (var f in files.Take(12)) sb.Append(f.Path).Append('\n');
            if (files.Count > 12) sb.Append("… і ще ").Append(files.Count - 12).Append('\n');
            string what = sb + "\nФайлів: " + files.Count + ", на диску: " + Display.Size(total);
            string volatileNote = volatileOnly == 0 ? "" :
                "\n\n⚠ У " + volatileOnly + " " + Plural(volatileOnly, "групі", "групах", "групах") +
                " єдина копія, що лишиться, лежить у тимчасовій папці чи кеші — її можуть автоматично видалити програми або очищення диска. " +
                "Краще лишити копію в постійній папці. Наприклад:\n" + volatileExample;
            string question = noBin.Count == 0
                ? "Перемістити в кошик зайві копії?\n\n" + what + "\n\nУ кожній групі лишиться щонайменше одна копія." + volatileNote
                : "⚠ " + noBin.Count + " з цих файлів " + (noBin.Count == 1 ? "лежить" : "лежать") +
                  " на диску без кошика (мережевому або знімному) — їх буде видалено НАЗАВЖДИ.\n\n" + what + volatileNote + "\n\nПродовжити?";
            if (MessageBox.Show(this, question, noBin.Count == 0 ? "Видалення в кошик" : "Безповоротне видалення",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            // Дані пошуку могли застаріти: файли змінили, перемістили чи видалили (зокрема в дереві або іншою програмою)
            string problem = VerifyDupsBeforeDelete(touched, selected);
            if (problem != null)
            {
                statusLabel.Text = "Дублікати: видалення скасовано — дані пошуку застаріли";
                MessageBox.Show(this, "Нічого не видалено: результати пошуку застаріли.\n\n" + problem +
                                      "\n\nЗапустіть пошук дублікатів ще раз.", "Видалення дублікатів", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int toBin = 0, permanent = 0, staleTotals = 0;
            long binBytes = 0, permanentBytes = 0;
            var failed = new List<string>();
            var gone = new HashSet<DuplicateFile>();
            var nodes = new List<Node>();
            bool aborted = false;
            Cursor = Cursors.WaitCursor;
            try
            {
                foreach (var f in files)
                {
                    var r = Recycle(f.Path, Drives.HasRecycleBin(f.Path));
                    if (!r.Gone)
                    {
                        if (r.Aborted) { aborted = true; break; }
                        failed.Add(f.Path + " — " + r.Failure);
                        continue;
                    }
                    if (r.InRecycleBin) { toBin++; binBytes += f.Allocated; } else { permanent++; permanentBytes += f.Allocated; }
                    gone.Add(f);
                    // Файл у дереві скану: вузол приберемо разом з усіма, щоб підсумки папок одразу зменшились
                    var node = FindNode(f.Path);
                    if (node != null && node.Kind == NodeKind.File && node.Parent != null)
                    {
                        nodes.Add(node);
                        if (r.InRecycleBin) recycledBytes += node.Size;
                    }
                    else if (rootNode != null && IsUnderPath(f.Path, rootNode.Name)) staleTotals++;
                }
                RemoveFilesFromTree(nodes);
            }
            finally { Cursor = Cursors.Default; }

            foreach (var g in dupResult.Groups) g.Files.RemoveAll(f => gone.Contains(f));
            RecountDupGroups();
            if (rootNode != null) UpdatePathLabel();

            var parts = new List<string>();
            if (toBin > 0) parts.Add("у кошик: " + toBin + " " + Plural(toBin, "файл", "файли", "файлів") + " (" + Display.Size(binBytes) + ")");
            if (permanent > 0) parts.Add("видалено назавжди: " + permanent + " (" + Display.Size(permanentBytes) + ")");
            if (aborted) parts.Add("решту скасовано");
            if (failed.Count > 0) parts.Add("не вдалося: " + failed.Count);
            if (staleTotals > 0) parts.Add(staleTotals + " з них — серед дрібних файлів дерева: підсумки папок оновляться після пересканування");
            statusLabel.Text = "Дублікати: " + (parts.Count > 0 ? string.Join("   •   ", parts) : "нічого не видалено");
            if (failed.Count > 0)
                MessageBox.Show(this, "Не вдалося видалити:\n\n" + string.Join("\n", failed.Take(15)) + (failed.Count > 15 ? "\n…" : ""),
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>Скільки байтів можна перехешувати без окремого вікна (на потоці інтерфейсу).</summary>
        const long DupVerifyInlineBytes = 256L << 20;

        /// <summary>Повторна перевірка перед видаленням. Невеликий обсяг — одразу, великий — у вікні з прогресом і «Зупинити».</summary>
        string VerifyDupsBeforeDelete(List<DuplicateGroup> touched, HashSet<DuplicateFile> selected)
        {
            long bytes = touched.Sum(g => g.Size);
            if (bytes <= DupVerifyInlineBytes)
            {
                Cursor = Cursors.WaitCursor;
                try { return DuplicateFinder.VerifyBeforeDelete(touched, selected, null, null); }
                finally { Cursor = Cursors.Default; }
            }
            string problem = "Перевірку не завершено.";
            using (var dlg = new JobDialog(this, "Перевірка копій перед видаленням"))
            {
                dlg.Run(job =>
                {
                    job.Log("Перевіряю, що файли не змінилися, і перечитую копії, які лишаться (" + Display.Size(bytes) + ")…");
                    problem = DuplicateFinder.VerifyBeforeDelete(touched, selected, () => job.Cancelled,
                        (path, done, total) => job.Progress("Перевірка: " + path, done, total));
                    // Вікно закриється саме, щойно JobDialog позначить завдання завершеним (його «завершено» йде слідом у черзі)
                    job.BeginInvoke((MethodInvoker)(() => job.BeginInvoke((MethodInvoker)job.Close)));
                });
            }
            return problem;
        }

        /// <summary>Перераховує «зайве» груп, прибирає групи з однією копією й оновлює список.</summary>
        void RecountDupGroups()
        {
            foreach (var g in dupResult.Groups)
            {
                long sum = 0, max = 0;
                foreach (var f in g.Files) { sum += f.Allocated; if (f.Allocated > max) max = f.Allocated; }
                g.Wasted = sum - max;
            }
            dupResult.Groups.RemoveAll(g => g.Files.Count < 2);
            ShowDupGroups();
        }

        /// <summary>Прибирає з результатів файли, яких уже немає (видалені в дереві, іншою програмою тощо).
        /// Викликається, коли вкладка «Дублікати» стає видимою.</summary>
        void PruneVanishedDups()
        {
            if (dupResult == null || dupRunning) return;
            bool changed = false;
            foreach (var g in dupResult.Groups)
                if (g.Files.RemoveAll(f => !File.Exists(f.Path)) > 0) changed = true;
            if (changed) RecountDupGroups();
        }

        /// <summary>Вилучає з дерева кілька файлів за раз: віднімає розміри від предків, сортує кожного зачепленого предка
        /// й оновлює вигляд, підсумок диска та список найбільших файлів по одному разу (RemoveFromTree робить це на кожен файл).</summary>
        void RemoveFilesFromTree(List<Node> nodes)
        {
            if (nodes.Count == 0) return;
            var removed = new HashSet<Node>(nodes);
            var touched = new HashSet<Node>();
            var emptyGroups = new List<Node>();
            Node show = current;
            // Замок treeLock: фоновий потік може саме серіалізувати це дерево у знімок
            lock (treeLock)
            {
            foreach (var byParent in nodes.Distinct().GroupBy(n => n.Parent))
            {
                Node parent = byParent.Key;
                bool isGroup = parent.IsGroup;
                long size = 0, logical = 0, count = 0, unread = 0;
                foreach (var n in byParent)
                {
                    if (isGroup)
                    {
                        // Як у RemoveFromTree: не віднімаємо більше, ніж є в групі (жорсткі посилання)
                        n.Size = Math.Min(n.Size, Math.Max(0, parent.Size - size));
                        n.Logical = Math.Min(n.Logical, Math.Max(0, parent.Logical - logical));
                    }
                    size += n.Size; logical += n.Logical; count += n.Files; unread += n.UnreadDirs;
                }
                parent.Children = parent.Children.Where(c => !removed.Contains(c)).ToArray();
                for (Node a = parent; a != null; a = a.Parent)
                {
                    a.Size -= size; a.Logical -= logical; a.Files -= count; a.UnreadDirs -= unread;
                    touched.Add(a);
                }
                if (isGroup)
                {
                    if (parent.Children.Length == 0) emptyGroups.Add(parent);
                    else parent.Name = Scanner.SmallFilesGroupName(Math.Max(0, parent.Files));
                }
            }
            foreach (var a in touched) if (a.Children != null) Array.Sort(a.Children, Node.BySizeDesc);

            if (show != null)
                foreach (var n in nodes)
                    if (show.IsUnder(n)) { show = n.Parent; break; }
            foreach (var grp in emptyGroups)
            {
                grp.Files = Math.Max(0, grp.Files);
                grp.Detach();
                if (show == grp) show = grp.Parent;
            }
            }
            RefreshDriveUsed();
            allTopFiles = allTopFiles.Where(f => !removed.Contains(f)).ToArray();
            ApplyFilesFilter();
            ShowNode(show);
        }

        /// <summary>Шлях відносно папки dir («…\a\b.txt»); якщо він не всередині dir — повний шлях.</summary>
        static string RelativePath(string path, string dir)
        {
            if (string.IsNullOrEmpty(dir) || !IsUnderPath(path, dir)) return path;
            return "…\\" + path.Substring(dir.TrimEnd('\\').Length + 1);
        }

        static bool IsUnderPath(string path, string dir)
        {
            string d = dir.TrimEnd('\\') + "\\";
            return path.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }
    }
}
