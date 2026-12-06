// Тема оформлення: палітри (світла й темна), ролі кольорів, шрифти й допоміжні виклики Windows
// (темний заголовок вікна, темні смуги прокрутки). Усі кольори інтерфейсу беруться звідси, а не пишуться в коді.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DiskUsage
{
    enum ThemeMode { System, Light, Dark }

    /// <summary>Набір кольорів однієї теми. Назви — ролі, а не конкретні відтінки.</summary>
    sealed class Palette
    {
        public Color Window, WindowText;       // фон і текст списків та полів
        public Color Surface, SurfaceText;     // фон вікна, панелей, діалогів
        public Color Band;                     // смуги-заголовки (рядок шляху, шапки груп)
        public Color Border, Muted;            // межі; другорядний текст
        public Color Accent;                   // кнопки-акценти, звичайна заповненість
        public Color Selection, SelectionText; // виділення в списках
        public Color Track;                    // «жолоб» смуги заповнення
        public Color Error, Warning, Good;     // семантичні кольори тексту
        public Color BarWarn, BarFull;         // смуга заповнення: 75%+ і 90%+
        public Color MapBack, MapText;         // тло карти і підказки на ній
        public Color HeaderBack, HeaderText;   // шапка колонок
        public Color Hover;                    // наведення на кнопки панелі
        public bool Dark;

        public static readonly Palette Light = new Palette
        {
            Window = SystemColors.Window, WindowText = SystemColors.WindowText,
            Surface = SystemColors.Control, SurfaceText = SystemColors.ControlText,
            Band = Color.FromArgb(240, 243, 248),
            Border = Color.FromArgb(214, 217, 223), Muted = Color.DimGray,
            Accent = Color.FromArgb(38, 120, 220),
            Selection = SystemColors.Highlight, SelectionText = SystemColors.HighlightText,
            Track = Color.FromArgb(232, 234, 238),
            Error = Color.FromArgb(200, 30, 30), Warning = Color.FromArgb(220, 110, 0), Good = Color.FromArgb(20, 130, 50),
            BarWarn = Color.FromArgb(234, 157, 0), BarFull = Color.FromArgb(218, 59, 1),
            MapBack = Color.FromArgb(36, 36, 40), MapText = Color.Silver,
            HeaderBack = Color.White, HeaderText = Color.FromArgb(70, 72, 80),
            Hover = Color.FromArgb(225, 232, 244),
            Dark = false
        };

        /// <summary>Режим високої контрастності Windows: усі кольори системні.</summary>
        public static readonly Palette HighContrast = new Palette
        {
            Window = SystemColors.Window, WindowText = SystemColors.WindowText,
            Surface = SystemColors.Control, SurfaceText = SystemColors.ControlText,
            Band = SystemColors.Control,
            Border = SystemColors.ControlDark, Muted = SystemColors.GrayText,
            Accent = SystemColors.Highlight,
            Selection = SystemColors.Highlight, SelectionText = SystemColors.HighlightText,
            Track = SystemColors.ControlLight,
            Error = SystemColors.WindowText, Warning = SystemColors.WindowText, Good = SystemColors.WindowText,
            BarWarn = SystemColors.Highlight, BarFull = SystemColors.Highlight,
            MapBack = SystemColors.Window, MapText = SystemColors.WindowText,
            HeaderBack = SystemColors.Control, HeaderText = SystemColors.ControlText,
            Hover = SystemColors.ControlLight,
            Dark = false
        };

        public static readonly Palette DarkTheme = new Palette
        {
            Window = Color.FromArgb(30, 31, 35), WindowText = Color.FromArgb(228, 230, 235),
            Surface = Color.FromArgb(40, 41, 46), SurfaceText = Color.FromArgb(228, 230, 235),
            Band = Color.FromArgb(36, 37, 42),
            Border = Color.FromArgb(66, 68, 76), Muted = Color.FromArgb(150, 154, 164),
            Accent = Color.FromArgb(76, 160, 255),
            Selection = Color.FromArgb(0, 84, 153), SelectionText = Color.White,
            Track = Color.FromArgb(58, 60, 68),
            Error = Color.FromArgb(255, 112, 100), Warning = Color.FromArgb(255, 170, 60), Good = Color.FromArgb(92, 200, 122),
            BarWarn = Color.FromArgb(240, 168, 30), BarFull = Color.FromArgb(240, 84, 40),
            MapBack = Color.FromArgb(22, 22, 26), MapText = Color.FromArgb(170, 172, 180),
            HeaderBack = Color.FromArgb(36, 37, 42), HeaderText = Color.FromArgb(190, 194, 204),
            Hover = Color.FromArgb(58, 62, 74),
            Dark = true
        };
    }

    /// <summary>Роль кольору тексту для елемента, що має перефарбовуватись при зміні теми.</summary>
    enum ThemeRole { Muted, Error, Warning, Good }

    /// <summary>Роль фону: звичайна поверхня, поле списку/тексту, смуга-заголовок.</summary>
    enum BackRole { Surface, Window, Band }

    static class Theme
    {
        public static ThemeMode Mode = ThemeMode.System;
        public static Palette P = Palette.Light;
        public static bool HighContrast { get { return SystemInformation.HighContrast; } }

        /// <summary>Викликається після кожної зміни теми (і вмикання її при запуску).</summary>
        public static event Action Changed;

        // Елементи з роллю: повторно фарбуються при зміні теми. Слабких посилань не потрібно: вони живуть стільки ж, скільки вікно.
        static readonly List<KeyValuePair<Component, ThemeRole>> roles = new List<KeyValuePair<Component, ThemeRole>>();

        static readonly List<KeyValuePair<Control, BackRole>> backs = new List<KeyValuePair<Control, BackRole>>();

        /// <summary>Прибирає елементи закритих вікон, щоб списки не росли й не фарбувались знищені елементи.</summary>
        static void Prune()
        {
            roles.RemoveAll(kv => IsGone(kv.Key));
            backs.RemoveAll(kv => kv.Key.IsDisposed);
        }

        static bool IsGone(Component c)
        {
            var ctl = c as Control;
            if (ctl != null) return ctl.IsDisposed;
            var ti = c as ToolStripItem;
            return ti != null && ti.IsDisposed;
        }

        public static bool HasRole(Component c) { return roles.Exists(kv => kv.Key == c); }
        public static bool HasBack(Control c) { return backs.Exists(kv => kv.Key == c); }

        public static Color Of(BackRole r)
        {
            return r == BackRole.Window ? P.Window : r == BackRole.Band ? P.Band : P.Surface;
        }

        /// <summary>Фарбує фон елемента за роллю й запам'ятовує, щоб перефарбувати при зміні теми.</summary>
        public static T Back<T>(T c, BackRole role) where T : Control
        {
            backs.RemoveAll(kv => kv.Key == c);
            backs.Add(new KeyValuePair<Control, BackRole>(c, role));
            c.BackColor = Of(role);
            return c;
        }

        public static Color Of(ThemeRole r)
        {
            switch (r)
            {
                case ThemeRole.Error: return P.Error;
                case ThemeRole.Warning: return P.Warning;
                case ThemeRole.Good: return P.Good;
                default: return P.Muted;
            }
        }

        /// <summary>Фарбує елемент (Control, ToolStripItem) у колір ролі й запам'ятовує, щоб перефарбувати при зміні теми.</summary>
        public static T Role<T>(T item, ThemeRole role) where T : Component
        {
            roles.RemoveAll(kv => kv.Key == item);
            roles.Add(new KeyValuePair<Component, ThemeRole>(item, role));
            SetFore(item, Of(role));
            return item;
        }

        static void SetFore(Component c, Color color)
        {
            var ctl = c as Control;
            if (ctl != null) { ctl.ForeColor = color; return; }
            var ti = c as ToolStripItem;
            if (ti != null) ti.ForeColor = color;
        }

        /// <summary>Чи системна тема Windows темна (параметр «Режим програм»).</summary>
        public static bool SystemIsDark()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 0;
                }
            }
            catch (System.Security.SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>Вмикає режим теми й повідомляє підписників. Режим високої контрастності Windows завжди дає світлу тему
        /// із системними кольорами: свою палітру в ньому не нав'язуємо.</summary>
        public static ThemeMode Parse(string s)
        {
            return string.Equals(s, "dark", StringComparison.OrdinalIgnoreCase) ? ThemeMode.Dark
                 : string.Equals(s, "light", StringComparison.OrdinalIgnoreCase) ? ThemeMode.Light : ThemeMode.System;
        }

        public static string Key(ThemeMode mode)
        {
            return mode == ThemeMode.Dark ? "dark" : mode == ThemeMode.Light ? "light" : "system";
        }

        static Palette Pick(ThemeMode mode)
        {
            if (HighContrast) return Palette.HighContrast;
            bool dark = mode == ThemeMode.Dark || (mode == ThemeMode.System && SystemIsDark());
            return dark ? Palette.DarkTheme : Palette.Light;
        }

        /// <summary>Перераховує палітру за системними налаштуваннями; якщо вона не змінилась — нічого не робить (без мерехтіння).</summary>
        public static void Refresh()
        {
            if (Pick(Mode) != P) SetMode(Mode);
        }

        public static void SetMode(ThemeMode mode)
        {
            Mode = mode;
            P = Pick(mode);
            bool dark = P.Dark;
            SetAppMode(dark);
            Prune();
            foreach (var kv in roles) SetFore(kv.Key, Of(kv.Value));
            foreach (var kv in backs) kv.Key.BackColor = Of(kv.Value);
            var h = Changed;
            if (h != null) h();
        }

        /// <summary>Колір смуги заповнення диска за часткою зайнятого.</summary>
        public static Color FillColor(double f) { return f >= 0.9 ? P.BarFull : f >= 0.75 ? P.BarWarn : P.Accent; }

        // ── Виклики Windows ──

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
        static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr LoadLibrary(string name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int PreferredAppMode(int mode);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void FlushMenus();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate bool AllowDarkForWindow(IntPtr hwnd, bool allow);

        // uxtheme.dll уже завантажена процесом; дескриптор і делегати беремо один раз
        static IntPtr uxtheme;
        static AllowDarkForWindow allowDarkForWindow;
        static PreferredAppMode preferredAppMode;
        static FlushMenus flushMenus;
        static bool uxResolved;

        static void ResolveUx()
        {
            if (uxResolved) return;
            uxResolved = true;
            try
            {
                uxtheme = LoadLibrary("uxtheme.dll");
                if (uxtheme == IntPtr.Zero) return;
                IntPtr a = GetProcAddress(uxtheme, (IntPtr)133), m = GetProcAddress(uxtheme, (IntPtr)135), f = GetProcAddress(uxtheme, (IntPtr)136);
                if (a != IntPtr.Zero) allowDarkForWindow = (AllowDarkForWindow)Marshal.GetDelegateForFunctionPointer(a, typeof(AllowDarkForWindow));
                if (m != IntPtr.Zero) preferredAppMode = (PreferredAppMode)Marshal.GetDelegateForFunctionPointer(m, typeof(PreferredAppMode));
                if (f != IntPtr.Zero) flushMenus = (FlushMenus)Marshal.GetDelegateForFunctionPointer(f, typeof(FlushMenus));
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (MarshalDirectiveException) { }
        }

        static void AllowDark(IntPtr hwnd, bool allow)
        {
            ResolveUx();
            if (allowDarkForWindow != null) allowDarkForWindow(hwnd, allow);
        }

        /// <summary>Недокументований, але стабільний виклик uxtheme (ординали 135, 136): темні смуги прокрутки й меню.
        /// Якщо його немає — просто нічого не відбувається, програма лишається працездатною.</summary>
        static void SetAppMode(bool dark)
        {
            ResolveUx();
            if (preferredAppMode != null) preferredAppMode(dark ? 2 : 3);
            if (flushMenus != null) flushMenus();
        }

        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;

        /// <summary>Темний або світлий заголовок вікна (Windows 10 1809+ / 11). На старіших системах нічого не робить.</summary>
        public static void StyleTitleBar(Form f)
        {
            if (f == null || !f.IsHandleCreated) return;
            int on = P.Dark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(f.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4) != 0)
                    DwmSetWindowAttribute(f.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, 4);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        /// <summary>Тема візуальних стилів для рідного елемента: темні смуги прокрутки й поля або звичайний «Explorer».</summary>
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, object> hooked = new System.Runtime.CompilerServices.ConditionalWeakTable<Control, object>();

        public static void StyleNative(Control c)
        {
            if (c == null) return;
            object marker;
            if (!hooked.TryGetValue(c, out marker))
            {
                // Один постійний обробник: тема застосується й після перестворення дескриптора
                hooked.Add(c, new object());
                c.HandleCreated += (s, e) => StyleNative((Control)s);
            }
            if (!c.IsHandleCreated) return;
            string name = P.Dark ? (c is ComboBox ? "DarkMode_CFD" : "DarkMode_Explorer") : (c is ComboBox ? "CFD" : "Explorer");
            AllowDark(c.Handle, P.Dark);
            try { SetWindowTheme(c.Handle, name, null); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        // ── Шрифти ──

        static readonly string[] IconFonts = { "Segoe Fluent Icons", "Segoe MDL2 Assets" };
        static string iconFont;
        static bool iconFontChecked;

        /// <summary>Назва шрифту значків, що є в системі (Windows 11 → Fluent, Windows 10 → MDL2); null — значків немає.</summary>
        public static string IconFontName
        {
            get
            {
                if (iconFontChecked) return iconFont;
                iconFontChecked = true;
                using (var installed = new System.Drawing.Text.InstalledFontCollection())
                    foreach (string name in IconFonts)
                        foreach (var fam in installed.Families)
                            if (string.Equals(fam.Name, name, StringComparison.OrdinalIgnoreCase)) { iconFont = fam.Name; return iconFont; }
                return null;
            }
        }
    }
}
