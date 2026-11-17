using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DiskUsage
{
    /// <summary>
    /// Експорт звітів: дерево папок, список файлів і розширення у CSV (UTF-8 з BOM, роздільник «;»)
    /// та самодостатній HTML-файл (CSS вбудовано, скриптів і зовнішніх ресурсів немає).
    /// </summary>
    static class ReportExport
    {
        const string Separator = ";";
        const string NewLine = "\r\n";
        const string NoExtension = "(без розширення)";

        static readonly Encoding Utf8Bom = new UTF8Encoding(true);
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Десятковий розділювач — кома: так Excel в українській локалі читає дроби як числа
        static readonly NumberFormatInfo CsvNumbers = CreateCsvNumbers();

        static NumberFormatInfo CreateCsvNumbers()
        {
            var nf = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
            nf.NumberDecimalSeparator = ",";
            return nf;
        }

        /// <summary>Дерево папок до maxDepth рівнів (корінь — рівень 0).</summary>
        public static void TreeCsv(Node root, int maxDepth, string file)
        {
            if (root == null) throw new ArgumentNullException("root");
            if (maxDepth < 0) maxDepth = 0;
            using (var w = OpenCsv(file))
            {
                WriteRow(w, "Шлях", "Рівень", "Тип", "Розмір на диску (байти)", "Логічний розмір (байти)",
                    "Частка від кореня (%)", "Файлів", "Папок", "Проблема");
                WriteTreeRows(w, root, 0, maxDepth, root.Size);
            }
        }

        /// <summary>Список файлів: шлях, розмір, логічний розмір, дата зміни (ISO 8601), розширення.</summary>
        public static void FilesCsv(IEnumerable<Node> files, string file)
        {
            using (var w = OpenCsv(file))
            {
                WriteRow(w, "Шлях", "Розмір на диску (байти)", "Логічний розмір (байти)", "Змінено", "Розширення");
                if (files == null) return;
                foreach (Node f in files)
                {
                    if (f == null) continue;
                    WriteRow(w, NodePath(f), f.Size.ToString(Inv), f.Logical.ToString(Inv),
                        IsoTime(f.Modified), Scanner.ExtOf(f.Name));
                }
            }
        }

        /// <summary>Розширення: назва, розмір, кількість, середній розмір (байти), частка (%).</summary>
        public static void ExtCsv(IEnumerable<ExtRow> rows, string file)
        {
            using (var w = OpenCsv(file))
            {
                WriteRow(w, "Розширення", "Розмір (байти)", "Кількість", "Середній розмір (байти)", "Частка (%)");
                if (rows == null) return;
                foreach (ExtRow r in rows)
                {
                    if (r == null) continue;
                    long avg = r.Count > 0
                        ? (long)Math.Round((double)r.Size / r.Count, MidpointRounding.AwayFromZero)
                        : 0;
                    double share = Finite(r.Share) * 100;
                    WriteRow(w, ExtLabel(r.Ext), r.Size.ToString(Inv), r.Count.ToString(Inv),
                        avg.ToString(Inv), share.ToString("0.00", CsvNumbers));
                }
            }
        }

        /// <summary>
        /// Самодостатній HTML: заголовок (корінь, час скану, підсумки), дерево папок до maxDepth
        /// з горизонтальними смугами часток, топ-N найбільших файлів і топ-N розширень.
        /// </summary>
        public static void Html(Node root, IEnumerable<Node> bigFiles, IEnumerable<ExtRow> ext,
            DateTime scanned, int maxDepth, int topN, string file)
        {
            if (root == null) throw new ArgumentNullException("root");
            if (maxDepth < 0) maxDepth = 0;
            if (topN < 0) topN = 0;

            var sb = new StringBuilder(64 * 1024);
            sb.Append("<!DOCTYPE html>\n<html lang=\"uk\">\n<head>\n");
            sb.Append("<meta charset=\"utf-8\">\n");
            sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
            sb.Append("<title>Звіт про використання диска</title>\n");
            sb.Append("<style>\n").Append(Css).Append("</style>\n");
            sb.Append("</head>\n<body>\n");

            sb.Append("<h1>Звіт про використання диска</h1>\n");
            sb.Append("<section>\n<dl class=\"meta\">\n");
            Meta(sb, "Корінь", root.FullPath);
            Meta(sb, "Скановано", scanned == DateTime.MinValue ? "" : scanned.ToString("dd.MM.yyyy HH:mm:ss", Inv));
            Meta(sb, "Розмір на диску", Display.Size(root.Size));
            Meta(sb, "Логічний розмір", Display.Size(root.Logical));
            Meta(sb, "Файлів", Display.Num(root.Files));
            Meta(sb, "Папок", Display.Num(root.Dirs));
            if (root.Problem != null) Meta(sb, "Неповні дані", root.Problem, "warn");
            sb.Append("</dl>\n</section>\n");

            // Дерево папок
            sb.Append("<section>\n<h2>Папки (до рівня ").Append(maxDepth.ToString(Inv)).Append(")</h2>\n");
            sb.Append("<div class=\"scroll\"><table>\n<thead><tr>");
            sb.Append("<th>Папка / файл</th><th class=\"num\">Розмір на диску</th><th>Частка від кореня</th>");
            sb.Append("<th class=\"num\">Логічний розмір</th><th class=\"num\">Файлів</th><th class=\"num\">Папок</th>");
            sb.Append("<th>Проблема</th></tr></thead>\n<tbody>\n");
            AppendTreeRows(sb, root, 0, maxDepth, root.Size);
            sb.Append("</tbody>\n</table></div>\n</section>\n");

            // Найбільші файли
            var files = (bigFiles ?? Enumerable.Empty<Node>())
                .Where(f => f != null)
                .OrderByDescending(f => f.Size)
                .Take(topN)
                .ToList();
            sb.Append("<section>\n<h2>Найбільші файли (топ ").Append(topN.ToString(Inv)).Append(")</h2>\n");
            if (files.Count == 0)
            {
                sb.Append("<p class=\"muted\">Немає даних.</p>\n");
            }
            else
            {
                sb.Append("<div class=\"scroll\"><table>\n<thead><tr>");
                sb.Append("<th>Шлях</th><th class=\"num\">Розмір на диску</th><th class=\"num\">Логічний розмір</th><th>Змінено</th>");
                sb.Append("</tr></thead>\n<tbody>\n");
                foreach (Node f in files)
                {
                    sb.Append("<tr><td class=\"path\">").Append(Esc(NodePath(f))).Append("</td>");
                    sb.Append("<td class=\"num\">").Append(Display.Size(f.Size)).Append("</td>");
                    sb.Append("<td class=\"num\">").Append(Display.Size(f.Logical)).Append("</td>");
                    sb.Append("<td>").Append(Esc(HumanTime(f.Modified))).Append("</td></tr>\n");
                }
                sb.Append("</tbody>\n</table></div>\n");
            }
            sb.Append("</section>\n");

            // Розширення
            var exts = (ext ?? Enumerable.Empty<ExtRow>())
                .Where(r => r != null)
                .OrderByDescending(r => r.Size)
                .Take(topN)
                .ToList();
            sb.Append("<section>\n<h2>Розширення (топ ").Append(topN.ToString(Inv)).Append(")</h2>\n");
            if (exts.Count == 0)
            {
                sb.Append("<p class=\"muted\">Немає даних.</p>\n");
            }
            else
            {
                sb.Append("<div class=\"scroll\"><table>\n<thead><tr>");
                sb.Append("<th>Розширення</th><th class=\"num\">Розмір</th><th class=\"num\">Кількість</th>");
                sb.Append("<th class=\"num\">Середній розмір</th><th>Частка</th>");
                sb.Append("</tr></thead>\n<tbody>\n");
                foreach (ExtRow r in exts)
                {
                    long avg = r.Count > 0 ? (long)Math.Round((double)r.Size / r.Count, MidpointRounding.AwayFromZero) : 0;
                    double share = Finite(r.Share);
                    sb.Append("<tr><td>").Append(Esc(ExtLabel(r.Ext))).Append("</td>");
                    sb.Append("<td class=\"num\">").Append(Display.Size(r.Size)).Append("</td>");
                    sb.Append("<td class=\"num\">").Append(Display.Num(r.Count)).Append("</td>");
                    sb.Append("<td class=\"num\">").Append(Display.Size(avg)).Append("</td>");
                    sb.Append("<td class=\"share\">").Append(Bar(share)).Append(Display.Pct(share)).Append("</td></tr>\n");
                }
                sb.Append("</tbody>\n</table></div>\n");
            }
            sb.Append("</section>\n");

            sb.Append("</body>\n</html>\n");
            File.WriteAllText(file, sb.ToString(), Utf8Bom);
        }

        // ───────────────────────────── CSV ─────────────────────────────

        static StreamWriter OpenCsv(string file)
        {
            return new StreamWriter(file, false, Utf8Bom);
        }

        static void WriteRow(TextWriter w, params string[] cells)
        {
            for (int i = 0; i < cells.Length; i++)
            {
                if (i > 0) w.Write(Separator);
                w.Write(CsvField(cells[i]));
            }
            w.Write(NewLine);
        }

        /// <summary>RFC 4180: поле в лапках, якщо містить роздільник, лапки або перенос рядка; лапки подвоюються.
        /// Захист від формул: текст, що починається з = + - @ (або табуляції чи CR), Excel виконав би як формулу,
        /// тож перед ним ставиться апостроф. Числа (зокрема від'ємні) лишаються числами.</summary>
        static string CsvField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (LooksLikeFormula(s)) s = "'" + s;
            if (s.IndexOf(';') < 0 && s.IndexOf(',') < 0 && s.IndexOf('"') < 0 &&
                s.IndexOf('\r') < 0 && s.IndexOf('\n') < 0)
                return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        static bool LooksLikeFormula(string s)
        {
            char c = s[0];
            if (c != '=' && c != '+' && c != '-' && c != '@' && c != '\t' && c != '\r') return false;
            double number;
            return !double.TryParse(s, NumberStyles.Float, Inv, out number) && !double.TryParse(s, NumberStyles.Float, CsvNumbers, out number);
        }

        static void WriteTreeRows(TextWriter w, Node n, int depth, int maxDepth, long rootSize)
        {
            WriteRow(w, NodePath(n), depth.ToString(Inv), TypeName(n), n.Size.ToString(Inv),
                n.Logical.ToString(Inv), (Fraction(n.Size, rootSize) * 100).ToString("0.00", CsvNumbers),
                n.Files.ToString(Inv), n.Dirs.ToString(Inv), n.Problem ?? "");
            if (depth >= maxDepth) return;
            foreach (Node c in n.Children ?? Node.None)
                WriteTreeRows(w, c, depth + 1, maxDepth, rootSize);
        }

        // ───────────────────────────── HTML ─────────────────────────────

        static void AppendTreeRows(StringBuilder sb, Node n, int depth, int maxDepth, long rootSize)
        {
            int indent = 8 + Math.Min(depth, 30) * 16;
            double frac = Fraction(n.Size, rootSize);
            sb.Append("<tr><td class=\"path\" style=\"padding-left:").Append(indent.ToString(Inv)).Append("px\">");
            sb.Append(n.IsGroup ? "<span class=\"muted\">" + Esc(n.Name) + "</span>" : Esc(n.Name));
            sb.Append("</td>");
            sb.Append("<td class=\"num\">").Append(Display.Size(n.Size)).Append("</td>");
            sb.Append("<td class=\"share\">").Append(Bar(frac)).Append(Display.Pct(frac)).Append("</td>");
            sb.Append("<td class=\"num\">").Append(Display.Size(n.Logical)).Append("</td>");
            sb.Append("<td class=\"num\">").Append(Display.Num(n.Files)).Append("</td>");
            sb.Append("<td class=\"num\">").Append(Display.Num(n.Dirs)).Append("</td>");
            sb.Append("<td class=\"warn\">").Append(Esc(n.Problem ?? "")).Append("</td></tr>\n");
            if (depth >= maxDepth) return;
            foreach (Node c in n.Children ?? Node.None)
                AppendTreeRows(sb, c, depth + 1, maxDepth, rootSize);
        }

        /// <summary>Смуга частки: блок фіксованої ширини з заливкою у відсотках.</summary>
        static string Bar(double fraction)
        {
            double pct = Math.Min(100.0, Math.Max(0.0, fraction * 100));
            return "<span class=\"bar\"><span class=\"fill\" style=\"width:" + pct.ToString("0.00", Inv) + "%\"></span></span>";
        }

        static void Meta(StringBuilder sb, string label, string value)
        {
            Meta(sb, label, value, null);
        }

        static void Meta(StringBuilder sb, string label, string value, string cssClass)
        {
            sb.Append("<dt>").Append(Esc(label)).Append("</dt><dd");
            if (cssClass != null) sb.Append(" class=\"").Append(cssClass).Append('"');
            sb.Append('>').Append(Esc(value)).Append("</dd>\n");
        }

        /// <summary>Екранує HTML-спецсимволи; імена файлів можуть містити будь-що.</summary>
        static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&#39;"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        const string Css = @"
:root {
  color-scheme: light dark;
  --bg: #f5f6f8; --surface: #ffffff; --fg: #1c2430; --muted: #667085;
  --line: #e4e7ec; --track: #e4e7ec; --bar: #3b6fd8; --warn: #b54708;
}
@media (prefers-color-scheme: dark) {
  :root {
    --bg: #14171c; --surface: #1d2127; --fg: #e6e9ef; --muted: #9aa3b2;
    --line: #2c323b; --track: #2c323b; --bar: #5b8def; --warn: #f79009;
  }
}
* { box-sizing: border-box; }
body { margin: 0; padding: 24px; background: var(--bg); color: var(--fg);
  font: 14px/1.45 'Segoe UI', system-ui, sans-serif; }
h1 { font-size: 22px; margin: 0 0 16px; }
h2 { font-size: 16px; margin: 0 0 10px; }
section { background: var(--surface); border: 1px solid var(--line); border-radius: 8px;
  padding: 12px 16px; margin-bottom: 16px; }
.meta { display: grid; grid-template-columns: max-content 1fr; gap: 4px 16px; margin: 0; }
.meta dt { color: var(--muted); }
.meta dd { margin: 0; word-break: break-all; }
.scroll { overflow-x: auto; }
table { border-collapse: collapse; width: 100%; }
th, td { text-align: left; padding: 5px 8px; border-bottom: 1px solid var(--line); vertical-align: middle; }
th { color: var(--muted); font-weight: 600; white-space: nowrap; }
.num { text-align: right; white-space: nowrap; font-variant-numeric: tabular-nums; }
.path { word-break: break-all; }
.share { white-space: nowrap; }
.bar { display: inline-block; vertical-align: middle; width: 140px; max-width: 30vw; height: 10px;
  border-radius: 5px; background: var(--track); overflow: hidden; margin-right: 8px; }
.fill { display: block; height: 100%; background: var(--bar); }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
@media (max-width: 640px) { body { padding: 16px; } }
";

        // ───────────────────────────── Спільне ─────────────────────────────

        static string NodePath(Node n)
        {
            if (!n.IsGroup) return n.FullPath;
            string p = n.Parent.FullPath;
            return p.EndsWith("\\") ? p + n.Name : p + "\\" + n.Name;
        }

        static string TypeName(Node n)
        {
            if (n.IsGroup) return "дрібні файли";
            return n.IsDir ? "папка" : "файл";
        }

        static string ExtLabel(string ext)
        {
            return string.IsNullOrEmpty(ext) ? NoExtension : ext;
        }

        static double Fraction(long part, long total)
        {
            if (total <= 0) return 0;
            return (double)part / total;
        }

        static double Finite(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v) ? 0 : v;
        }

        /// <summary>ISO 8601 з часовим поясом; порожньо, якщо час не відомий.</summary>
        static string IsoTime(DateTime t)
        {
            if (t == DateTime.MinValue) return "";
            return t.ToString("yyyy-MM-dd'T'HH:mm:ssK", Inv);
        }

        static string HumanTime(DateTime t)
        {
            if (t == DateTime.MinValue) return "";
            return t.ToString("dd.MM.yyyy HH:mm", Inv);
        }
    }
}
