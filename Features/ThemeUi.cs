// Оформлення елементів керування за темою: рендерер панелей і меню, значки-гліфи, вкладки.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace DiskUsage
{
    /// <summary>Кольори панелей і меню з поточної палітри.</summary>
    sealed class ThemedColorTable : ProfessionalColorTable
    {
        public ThemedColorTable() { UseSystemColors = false; }

        static Color S { get { return Theme.P.Surface; } }
        static Color Sel { get { return Theme.P.Hover; } }
        static Color Brd { get { return Theme.P.Border; } }

        public override Color ToolStripGradientBegin { get { return S; } }
        public override Color ToolStripGradientMiddle { get { return S; } }
        public override Color ToolStripGradientEnd { get { return S; } }
        public override Color ToolStripBorder { get { return Brd; } }
        public override Color ToolStripDropDownBackground { get { return Theme.P.Window; } }
        public override Color ToolStripContentPanelGradientBegin { get { return S; } }
        public override Color ToolStripContentPanelGradientEnd { get { return S; } }
        public override Color ToolStripPanelGradientBegin { get { return S; } }
        public override Color ToolStripPanelGradientEnd { get { return S; } }
        public override Color MenuStripGradientBegin { get { return S; } }
        public override Color MenuStripGradientEnd { get { return S; } }
        public override Color StatusStripGradientBegin { get { return S; } }
        public override Color StatusStripGradientEnd { get { return S; } }
        public override Color ImageMarginGradientBegin { get { return Theme.P.Window; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.P.Window; } }
        public override Color ImageMarginGradientEnd { get { return Theme.P.Window; } }
        public override Color MenuBorder { get { return Brd; } }
        public override Color MenuItemBorder { get { return Sel; } }
        public override Color MenuItemSelected { get { return Sel; } }
        public override Color MenuItemSelectedGradientBegin { get { return Sel; } }
        public override Color MenuItemSelectedGradientEnd { get { return Sel; } }
        public override Color MenuItemPressedGradientBegin { get { return Sel; } }
        public override Color MenuItemPressedGradientMiddle { get { return Sel; } }
        public override Color MenuItemPressedGradientEnd { get { return Sel; } }
        public override Color ButtonSelectedHighlight { get { return Sel; } }
        public override Color ButtonSelectedHighlightBorder { get { return Sel; } }
        public override Color ButtonSelectedBorder { get { return Sel; } }
        public override Color ButtonSelectedGradientBegin { get { return Sel; } }
        public override Color ButtonSelectedGradientMiddle { get { return Sel; } }
        public override Color ButtonSelectedGradientEnd { get { return Sel; } }
        public override Color ButtonPressedHighlight { get { return Theme.P.Border; } }
        public override Color ButtonPressedHighlightBorder { get { return Theme.P.Border; } }
        public override Color ButtonPressedBorder { get { return Theme.P.Border; } }
        public override Color ButtonPressedGradientBegin { get { return Theme.P.Border; } }
        public override Color ButtonPressedGradientMiddle { get { return Theme.P.Border; } }
        public override Color ButtonPressedGradientEnd { get { return Theme.P.Border; } }
        public override Color ButtonCheckedGradientBegin { get { return Sel; } }
        public override Color ButtonCheckedGradientMiddle { get { return Sel; } }
        public override Color ButtonCheckedGradientEnd { get { return Sel; } }
        public override Color CheckBackground { get { return Sel; } }
        public override Color CheckSelectedBackground { get { return Sel; } }
        public override Color CheckPressedBackground { get { return Sel; } }
        public override Color SeparatorDark { get { return Brd; } }
        public override Color SeparatorLight { get { return Brd; } }
        public override Color GripDark { get { return Brd; } }
        public override Color GripLight { get { return Brd; } }
        public override Color OverflowButtonGradientBegin { get { return S; } }
        public override Color OverflowButtonGradientMiddle { get { return S; } }
        public override Color OverflowButtonGradientEnd { get { return S; } }
    }

    /// <summary>Плоский рендерер панелей: без градієнтів і закруглень, текст і стрілки за кольором теми.</summary>
    sealed class ThemedRenderer : ToolStripProfessionalRenderer
    {
        public ThemedRenderer() : base(new ThemedColorTable()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            // Тонка лінія лише під панеллю інструментів і над рядком стану; у випадних меню — рамка навколо
            var ts = e.ToolStrip;
            using (var pen = new Pen(Theme.P.Border))
            {
                if (ts is ToolStripDropDown) e.Graphics.DrawRectangle(pen, 0, 0, ts.Width - 1, ts.Height - 1);
                else if (ts is StatusStrip) e.Graphics.DrawLine(pen, 0, 0, ts.Width, 0);
                else e.Graphics.DrawLine(pen, 0, ts.Height - 1, ts.Width, ts.Height - 1);
            }
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(e.ToolStrip is ToolStripDropDown ? Theme.P.Window : Theme.P.Surface))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(Theme.P.Window)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // Явно задані кольори (ролі) лишаємо; типовий колір панелі беремо з теми
            bool themed = Theme.HasRole(e.Item);
            e.TextColor = !e.Item.Enabled ? Theme.P.Muted : themed ? e.Item.ForeColor : Theme.P.SurfaceText;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item.Enabled ? Theme.P.SurfaceText : Theme.P.Muted;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (var pen = new Pen(Theme.P.Border))
            {
                var r = e.Item.ContentRectangle;
                if (e.Vertical) e.Graphics.DrawLine(pen, r.Width / 2, 4, r.Width / 2, e.Item.Height - 4);
                else e.Graphics.DrawLine(pen, 28, r.Height / 2, r.Right, r.Height / 2);
            }
        }

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            // Плоска «таблетка» при наведенні й натисканні; без межі
            var item = e.Item;
            if (!item.Enabled || !(item.Selected || item.Pressed)) return;
            var r = new Rectangle(1, 1, item.Width - 3, item.Height - 3);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRect(r, 4))
            using (var b = new SolidBrush(item.Pressed ? Theme.P.Border : Theme.P.Hover))
                e.Graphics.FillPath(b, path);
            e.Graphics.SmoothingMode = SmoothingMode.Default;
        }

        protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e) { OnRenderButtonBackground(e); }

        static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>Вкладки, що малюються самі: плоскі, з акцентною лінією під активною, у кольорах теми.</summary>
    sealed class ThemedTabControl : TabControl
    {
        public ThemedTabControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Theme.P.Surface)) g.FillRectangle(b, ClientRectangle);
            if (TabCount == 0) return;
            int stripBottom = GetTabRect(0).Bottom;
            using (var line = new Pen(Theme.P.Border)) g.DrawLine(line, 0, stripBottom, Width, stripBottom);
            for (int i = 0; i < TabCount; i++)
            {
                var r = GetTabRect(i);
                bool sel = i == SelectedIndex;
                if (sel) using (var b = new SolidBrush(Theme.P.Window)) g.FillRectangle(b, r.X, r.Y, r.Width, r.Height + 1);
                TextRenderer.DrawText(g, TabPages[i].Text, Font, r, sel ? Theme.P.WindowText : Theme.P.Muted,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                if (sel) using (var accent = new Pen(Theme.P.Accent, 2)) g.DrawLine(accent, r.X + 4, r.Bottom - 1, r.Right - 4, r.Bottom - 1);
            }
        }
    }

    /// <summary>Обхід елементів керування: виставляє кольори, плоский стиль і темні смуги прокрутки за поточною палітрою.</summary>
    static class ThemeApply
    {
        static readonly List<Form> attached = new List<Form>();

        static ThemeApply() { Theme.Changed += ReapplyAll; }

        /// <summary>Підключає вікно до теми: застосовує зараз, при створенні дескриптора й при кожній зміні теми.</summary>
        public static void Attach(Form f)
        {
            if (attached.Contains(f)) return;
            attached.Add(f);
            f.FormClosed += (s, e) => attached.Remove(f);
            f.HandleCreated += (s, e) => { Theme.StyleTitleBar(f); Apply(f); };
            Apply(f);
        }

        static void ReapplyAll()
        {
            foreach (var f in attached.ToArray()) { Theme.StyleTitleBar(f); Apply(f); }
        }

        public static void Apply(Control root)
        {
            Walk(root);
            root.Invalidate(true);
        }

        static void Walk(Control c)
        {
            Style(c);
            foreach (Control child in c.Controls) Walk(child);
        }

        static void Style(Control c)
        {
            var p = Theme.P;
            if (c is Form) { c.BackColor = p.Surface; c.ForeColor = p.SurfaceText; return; }
            if (c is ThemedTabControl) { c.Invalidate(); return; }
            if (c is TabPage) { var tp = (TabPage)c; tp.UseVisualStyleBackColor = false; if (!Theme.HasBack(c)) tp.BackColor = p.Window; tp.ForeColor = p.WindowText; return; }
            if (c is ListView || c is TextBox)
            {
                if (!Theme.HasBack(c)) c.BackColor = p.Window;
                c.ForeColor = p.WindowText;
                Theme.StyleNative(c);
                return;
            }
            if (c is ComboBox)
            {
                var cb = (ComboBox)c;
                cb.BackColor = p.Window; cb.ForeColor = p.WindowText;
                cb.FlatStyle = p.Dark ? FlatStyle.Flat : FlatStyle.Standard;
                Theme.StyleNative(c);
                return;
            }
            if (c is Button)
            {
                var b = (Button)c;
                b.FlatStyle = p.Dark ? FlatStyle.Flat : FlatStyle.Standard;
                b.UseVisualStyleBackColor = !p.Dark;
                if (p.Dark) { b.BackColor = p.Hover; b.ForeColor = p.SurfaceText; b.FlatAppearance.BorderColor = p.Border; }
                else { b.BackColor = SystemColors.Control; b.ForeColor = SystemColors.ControlText; }
                return;
            }
            if (c is SplitContainer)
            {
                var sc = (SplitContainer)c;
                sc.BackColor = p.Border;   // розділювач
                sc.Panel1.BackColor = p.Surface; sc.Panel2.BackColor = p.Surface;
                return;
            }
            if (c is ToolStrip)
            {
                c.BackColor = p.Surface; c.ForeColor = p.SurfaceText;
                foreach (ToolStripItem it in ((ToolStrip)c).Items)
                {
                    var host = it as ToolStripControlHost;
                    if (host == null) continue;
                    host.BackColor = p.Window; host.ForeColor = p.WindowText;
                    if (host.Control is TextBox || host.Control is ComboBox) Style(host.Control);
                }
                return;
            }
            if (c is Treemap) { c.BackColor = p.MapBack; ((Treemap)c).Rebuild(); return; }
            if (c is Label || c is CheckBox || c is RadioButton || c is GroupBox)
            {
                if (!Theme.HasBack(c) && c.BackColor != Color.Transparent) c.BackColor = p.Surface;
                if (!Theme.HasRole(c)) c.ForeColor = p.SurfaceText;
                return;
            }
            if (c is Panel || c is FlowLayoutPanel || c is TableLayoutPanel || c is UserControl)
            {
                if (!Theme.HasBack(c)) c.BackColor = p.Surface;
                c.ForeColor = p.SurfaceText;
            }
        }
    }

    /// <summary>Значки кнопок із системного шрифту значків; перемальовуються при зміні теми.</summary>
    static class ThemeIcons
    {
        // Коди гліфів Segoe Fluent Icons / Segoe MDL2 Assets
        public const string Search = "", Refresh = "", Stop = "", Up = "", Export = "",
                            Shield = "", Clear = "", ThemeGlyph = "";

        public static int Px = 16;   // розмір значка в пікселях (з урахуванням масштабу), задає головне вікно

        static readonly List<KeyValuePair<ToolStripItem, string>> items = new List<KeyValuePair<ToolStripItem, string>>();

        static ThemeIcons() { Theme.Changed += Redraw; }

        /// <summary>Малює гліф кольором тексту теми. null — шрифту значків у системі немає.</summary>
        public static Bitmap Render(string glyph, Color color)
        {
            string fontName = Theme.IconFontName;
            if (fontName == null) return null;
            var bmp = new Bitmap(Px, Px);
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font(fontName, Px * 0.85f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawString(glyph, font, brush, new RectangleF(0, 0, Px, Px), fmt);
            }
            return bmp;
        }

        /// <summary>Ставить гліф на елемент панелі. Без шрифту значків елемент лишається текстовим.</summary>
        public static T Set<T>(T item, string glyph) where T : ToolStripItem
        {
            items.RemoveAll(kv => kv.Key == item);
            items.Add(new KeyValuePair<ToolStripItem, string>(item, glyph));
            Apply(item, glyph);
            return item;
        }

        static void Apply(ToolStripItem item, string glyph)
        {
            var old = item.Image;
            var bmp = Render(glyph, Theme.P.SurfaceText);
            if (bmp == null) return;
            item.Image = bmp;
            item.ImageScaling = ToolStripItemImageScaling.None;
            item.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
            item.TextImageRelation = TextImageRelation.ImageBeforeText;
            if (old != null) old.Dispose();
        }

        static void Redraw()
        {
            items.RemoveAll(kv => kv.Key.IsDisposed);
            foreach (var kv in items) Apply(kv.Key, kv.Value);
        }
    }
}
