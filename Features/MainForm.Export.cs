// Кнопка «Експорт ▾»: звіт HTML і CSV (ReportExport) для останнього скану.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DiskUsage
{
    sealed partial class MainForm
    {
        const int ExportHtmlDepth = 3, ExportHtmlTop = 100, ExportCsvDepth = 8;

        enum ExportKind { Html, TreeCsv, FilesCsv, ExtCsv }

        ToolStripDropDownButton btnExport;
        bool exportRunning;

        ToolStripDropDownButton BuildExportButton()
        {
            btnExport = ThemeIcons.Set(new ToolStripDropDownButton("Експорт") { Enabled = false, ToolTipText = "Зберегти результати останнього сканування у файл" }, ThemeIcons.Export);
            btnExport.DropDownItems.Add(new ToolStripMenuItem("Звіт HTML…", null, (s, e) => Export(ExportKind.Html)));
            btnExport.DropDownItems.Add(new ToolStripSeparator());
            btnExport.DropDownItems.Add(new ToolStripMenuItem("Дерево папок (CSV)…", null, (s, e) => Export(ExportKind.TreeCsv)));
            btnExport.DropDownItems.Add(new ToolStripMenuItem("Найбільші файли (CSV)…", null, (s, e) => Export(ExportKind.FilesCsv)));
            btnExport.DropDownItems.Add(new ToolStripMenuItem("Типи файлів (CSV)…", null, (s, e) => Export(ExportKind.ExtCsv)));
            return btnExport;
        }

        void UpdateExportEnabled()
        {
            if (btnExport != null) btnExport.Enabled = rootNode != null && !scanning && !exportRunning;
            UpdateSnapshotButtons();
        }

        /// <summary>Коротке ім'я кореня для назви файлу: «C» для диска, ім'я папки для папки.</summary>
        static string ExportBaseName(string root)
        {
            string name = root.Length <= 3 ? root.Substring(0, 1) : Path.GetFileName(root.TrimEnd('\\'));
            var sb = new StringBuilder();
            foreach (char c in name) sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            return "DiskUsage-" + (sb.Length > 0 ? sb.ToString() : "root") + "-" + scanTimeStamp();
        }

        static string scanTimeStamp() { return DateTime.Now.ToString("yyyyMMdd-HHmm"); }

        void Export(ExportKind kind)
        {
            if (rootNode == null || scanning || exportRunning) return;
            string ext = kind == ExportKind.Html ? "html" : "csv";
            string suffix = kind == ExportKind.TreeCsv ? "-tree" : kind == ExportKind.FilesCsv ? "-files" : kind == ExportKind.ExtCsv ? "-types" : "";
            string file;
            using (var dlg = new SaveFileDialog
            {
                Title = "Експорт", FileName = ExportBaseName(rootNode.Name) + suffix + "." + ext, DefaultExt = ext, AddExtension = true, OverwritePrompt = true,
                Filter = kind == ExportKind.Html ? "Сторінка HTML (*.html)|*.html" : "CSV для Excel (*.csv)|*.csv"
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                file = dlg.FileName;
            }

            // Фоновий потік працює з копіями: живе дерево й списки змінюють видалення й переміщення.
            // Копію дерева робить сам фоновий потік під treeLock, щоб не блокувати вікно на великих деревах.
            Node live = kind == ExportKind.Html || kind == ExportKind.TreeCsv ? rootNode : null;
            Node[] files = kind == ExportKind.FilesCsv ? topFiles.ToArray() : kind == ExportKind.Html ? allTopFiles.ToArray() : null;
            var exts = extRows.ToList();
            DateTime scanned = scanTime;

            exportRunning = true;
            UpdateExportEnabled();
            Cursor = Cursors.AppStarting;
            statusLabel.Text = "Експорт: " + file + "…";
            var t = new Thread(() =>
            {
                string error = null;
                try
                {
                    Node tree = null;
                    if (live != null) lock (treeLock) tree = CloneTree(live, null);
                    switch (kind)
                    {
                        case ExportKind.Html: ReportExport.Html(tree, files, exts, scanned, ExportHtmlDepth, ExportHtmlTop, file); break;
                        case ExportKind.TreeCsv: ReportExport.TreeCsv(tree, ExportCsvDepth, file); break;
                        case ExportKind.FilesCsv: ReportExport.FilesCsv(files, file); break;
                        default: ReportExport.ExtCsv(exts, file); break;
                    }
                }
                catch (Exception ex) { error = ex.Message; }
                Ui(() => ExportDone(file, error, kind == ExportKind.FilesCsv ? files.Length : -1));
            }) { IsBackground = true };
            t.Start();
        }

        void ExportDone(string file, string error, int fileRows)
        {
            exportRunning = false;
            Cursor = Cursors.Default;
            UpdateExportEnabled();
            if (error != null)
            {
                statusLabel.Text = "Експорт не вдався: " + error;
                MessageBox.Show(this, "Не вдалося зберегти файл:\n" + file + "\n\n" + error, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            long size = 0;
            try { size = new FileInfo(file).Length; } catch { }
            statusLabel.Text = "Збережено: " + file + " (" + Display.Size(size) + ")";
            string extra = fileRows >= 0 ? "\nФайлів у списку: " + Display.Num(fileRows) + (FilesFilterActive ? " (з урахуванням фільтрів)" : "") : "";
            if (MessageBox.Show(this, "Збережено:\n" + file + extra + "\n\nВідкрити?", "Експорт", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                ShellStart(file, null);
        }
    }
}
