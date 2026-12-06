// Стиснення папки засобами NTFS (Compression): оцінка виграшу для кожного алгоритму, стиснення й розпакування.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace DiskUsage
{
    /// <summary>Діалог вибору алгоритму стиснення: перевіряє, чи можна стискати папку, у фоні оцінює виграш
    /// і повертає вибір користувача (стиснути обраним алгоритмом або розпакувати).</summary>
    sealed class CompressDialog : Form
    {
        static readonly CompressionKind[] Kinds = { CompressionKind.Lzx, CompressionKind.Xpress16K, CompressionKind.Xpress8K, CompressionKind.Xpress4K, CompressionKind.Ntfs };

        readonly string dir;
        readonly Label status, info;
        readonly RadioButton[] radios = new RadioButton[Kinds.Length];
        readonly Button compressButton, decompressButton, cancelButton;
        readonly ProgressBar bar;
        volatile bool cancel;
        bool allowed, estimating;

        public CompressionKind Kind { get; private set; }
        public bool Decompress { get; private set; }

        public static string KindName(CompressionKind k)
        {
            switch (k)
            {
                case CompressionKind.Lzx: return "LZX";
                case CompressionKind.Xpress16K: return "XPRESS 16K";
                case CompressionKind.Xpress8K: return "XPRESS 8K";
                case CompressionKind.Xpress4K: return "XPRESS 4K";
                default: return "класичне NTFS";
            }
        }

        static string KindNote(CompressionKind k)
        {
            switch (k)
            {
                case CompressionKind.Lzx: return "найсильніше, найповільніше стискає";
                case CompressionKind.Xpress16K: return "сильніше за 8K";
                case CompressionKind.Xpress8K: return "рекомендовано: баланс";
                case CompressionKind.Xpress4K: return "найшвидше читання";
                default: return "прозоре й для файлів, що змінюються";
            }
        }

        public CompressDialog(Form owner, string dir, long currentSize)
        {
            this.dir = dir;
            Text = "Стиснення NTFS — " + dir;
            Icon = owner.Icon;
            Font = owner.Font;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            int u = Font.Height;
            int w = u * 46;

            var layout = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = false,
                Padding = new Padding(u, u * 2 / 3, u, 0)
            };
            var title = new Label { AutoSize = true, MaximumSize = new Size(w, 0), Font = new Font(Font, FontStyle.Bold),
                                    Text = dir + "\nНа диску зараз: " + Display.Size(currentSize) };
            status = new Label { AutoSize = true, MaximumSize = new Size(w, 0), Margin = new Padding(0, u / 2, 0, u / 3), Text = "Перевіряю папку…" };
            bar = new ProgressBar { Style = ProgressBarStyle.Marquee, Width = w, Height = u * 2 / 3 };
            var group = new GroupBox { Text = "Алгоритм і орієнтовна економія", Width = w, Height = u * (Kinds.Length * 2 + 2) };
            for (int i = 0; i < Kinds.Length; i++)
            {
                radios[i] = new RadioButton
                {
                    AutoSize = false, Width = w - u * 2, Height = u * 2 - 2, Location = new Point(u, u * 3 / 2 + i * (u * 2 - 2)),
                    Text = KindName(Kinds[i]) + " — " + KindNote(Kinds[i]), Enabled = false
                };
                group.Controls.Add(radios[i]);
            }
            radios[Array.IndexOf(Kinds, CompressionKind.Xpress8K)].Checked = true;
            info = new Label
            {
                AutoSize = true, MaximumSize = new Size(w, 0), ForeColor = Color.DimGray, Margin = new Padding(0, u / 2, 0, 0),
                Text = "XPRESS і LZX (як CompactOS) підходять для файлів, які лише читаються: програм, ігор, архівів документів. " +
                       "Файл, у який пишуть, Windows розпаковує. Класичне NTFS стискає прозоро й для змінюваних файлів, але слабше. " +
                       "Уже стиснені формати (zip, jpg, mp4, docx…) не виграють."
            };
            layout.Controls.AddRange(new Control[] { title, status, bar, group, info });

            compressButton = new Button { Text = "Стиснути", AutoSize = true, Enabled = false };
            compressButton.Click += (s, e) => Finish(false);
            decompressButton = new Button { Text = "Розпакувати", AutoSize = true, Enabled = false };
            decompressButton.Click += (s, e) => Finish(true);
            cancelButton = new Button { Text = "Скасувати", AutoSize = true, DialogResult = DialogResult.Cancel };
            CancelButton = cancelButton;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(u / 2) };
            buttons.Controls.AddRange(new Control[] { cancelButton, compressButton, decompressButton });

            Controls.Add(layout);
            Controls.Add(buttons);
            ClientSize = new Size(w + u * 2, u * 30);

            Shown += (s, e) => Start();
            FormClosing += (s, e) => cancel = true;
        }

        void Finish(bool decompress)
        {
            Decompress = decompress;
            for (int i = 0; i < Kinds.Length; i++) if (radios[i].Checked) Kind = Kinds[i];
            DialogResult = DialogResult.OK;
        }

        void Ui(MethodInvoker a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void Start()
        {
            estimating = true;
            var t = new Thread(() =>
            {
                string reason, ntfsReason;
                bool ok = Compression.CheckAllowed(dir, CompressionKind.Xpress8K, out reason);
                bool ntfsOk = ok && Compression.CheckAllowed(dir, CompressionKind.Ntfs, out ntfsReason);
                if (!ok) { Ui(() => Refused(reason)); return; }
                Ui(() => { allowed = true; decompressButton.Enabled = true; status.Text = "Оцінюю, скільки дасть стиснення (читаю зразки файлів)…"; });
                CompressionEstimate est = null; string error = null;
                try { est = Compression.Estimate(dir, () => cancel, p => Ui(() => { if (estimating) status.Text = p; })); }
                catch (Exception ex) { error = ex.Message; }
                Ui(() => Estimated(est, error, ntfsOk));
            }) { IsBackground = true };
            t.Start();
        }

        void Refused(string reason)
        {
            estimating = false;
            bar.Visible = false;
            status.ForeColor = Color.Firebrick;
            status.Text = "Цю папку стискати не можна. " + reason;
        }

        void Estimated(CompressionEstimate est, string error, bool ntfsOk)
        {
            estimating = false;
            bar.Visible = false;
            if (error != null || est == null || est.Refused || est.Cancelled)
            {
                status.ForeColor = Color.Firebrick;
                status.Text = error ?? (est != null && est.Note.Length > 0 ? est.Note : "Оцінку не завершено.");
                return;
            }
            status.Text = "Файлів: " + Display.Num(est.Files) + ", на диску " + Display.Size(est.TotalAllocated) +
                          (est.AlreadyCompressedAllocated > 0 ? " (з них уже стиснено: " + Display.Size(est.AlreadyCompressedAllocated) + ")" : "") +
                          ".\n" + est.Note;
            long best = 0;
            for (int i = 0; i < Kinds.Length; i++)
            {
                long saving = est.Saving(Kinds[i]);
                best = Math.Max(best, saving);
                bool enabled = Kinds[i] != CompressionKind.Ntfs || ntfsOk;
                radios[i].Enabled = enabled;
                radios[i].Text = KindName(Kinds[i]) + " — " + KindNote(Kinds[i]) + ":   ≈ " + Display.Size(saving) + " (приблизно)" +
                                 (enabled ? "" : "   — недоступно: кластер тому більший за 4 КБ");
                if (!enabled && radios[i].Checked) radios[Array.IndexOf(Kinds, CompressionKind.Xpress8K)].Checked = true;
            }
            compressButton.Enabled = allowed;
            if (best <= 0) status.Text += "\n\nВиграшу майже не буде: дані вже стиснені або файли дрібні.";
        }
    }

    sealed partial class MainForm
    {
        /// <summary>«Стиснути (NTFS)…»: діалог з оцінкою, потім стиснення чи розпакування з прогресом і справжнім підсумком.</summary>
        void CompressNode(Node n)
        {
            if (n == null || !n.IsDir || scanning) return;
            string dir = n.FullPath;
            string nasNote = NetworkReadOnlyNote(dir);
            if (nasNote != null) { MessageBox.Show(this, nasNote, "Стиснення вимкнено", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            CompressionKind kind;
            bool decompress;
            using (var dlg = new CompressDialog(this, dir, n.Size))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                kind = dlg.Kind;
                decompress = dlg.Decompress;
            }
            if (decompress && MessageBox.Show(this, "Розпакувати всі файли в папці?\n\n" + dir + "\n\nФайли займуть повний розмір. Перевірте, чи вистачить вільного місця.",
                                              "Розпакування", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            CompressResult result = null;
            string what = decompress ? "Розпакування" : "Стиснення (" + CompressDialog.KindName(kind) + ")";
            new JobDialog(this, what + " — " + dir).Run(job =>
            {
                job.Log("Папка: " + dir);
                job.Log(decompress ? "Розпакування: класичне NTFS і XPRESS/LZX" : "Алгоритм: " + CompressDialog.KindName(kind));
                job.Log("Посилання (junction/symlink) пропускаються: стискається лише вміст самої папки.");
                job.Log("");
                var r = decompress ? Compression.Decompress(dir, () => job.Cancelled, s => job.Progress(s, 0, 0))
                                   : Compression.Compress(dir, kind, () => job.Cancelled, s => job.Progress(s, 0, 0));
                result = r;
                if (r.Refused) { job.Log("Відмовлено: " + r.Note); job.Progress("Відмовлено", 0, 1); return; }
                job.Log("На диску було:   " + Display.Size(r.Before));
                job.Log("На диску стало:  " + Display.Size(r.After));
                job.Log(r.Saved >= 0 ? "Звільнено:       " + Display.Size(r.Saved) : "Додатково зайнято: " + Display.Size(-r.Saved));
                job.Log("");
                job.Log(r.Note);
                job.Progress(r.Cancelled ? "Зупинено" : "Готово", 1, 1);
            });
            if (result == null || result.Refused) return;
            statusLabel.Text = what + ": " + dir + " — було " + Display.Size(result.Before) + ", стало " + Display.Size(result.After);
            if (rootNode != null && !scanning &&
                MessageBox.Show(this, "Розміри файлів на диску змінилися, а дерево й карта показують старі цифри.\n\nПересканувати " + rootNode.Name + "?",
                                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                StartScan(rootNode.Name);
        }
    }
}
