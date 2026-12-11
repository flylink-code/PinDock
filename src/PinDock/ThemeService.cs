using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace PinDock;

public sealed class ThemeService
{
    private ThemeMode mode = ThemeMode.Light;
    private Palette palette = Palette.Forest;
    private CustomThemeDefinition? customTheme;
    private double contrast = AppSettings.DefaultThemeContrast;

    public event Action? Changed;

    public PaletteColors Current { get; private set; } = Palettes.Resolve(Palette.Forest, false);

    public ThemeService()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void Apply(AppSettings settings) =>
        Apply(settings.ThemeMode, settings.Palette, Palettes.FindActiveCustomTheme(settings), settings.ThemeContrast);

    public void Apply(ThemeMode themeMode, Palette paletteChoice, CustomThemeDefinition? custom = null, double themeContrast = AppSettings.DefaultThemeContrast)
    {
        mode = themeMode;
        palette = paletteChoice;
        customTheme = custom;
        contrast = Math.Clamp(themeContrast, AppSettings.MinThemeContrast, AppSettings.MaxThemeContrast);
        Refresh();
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (mode == ThemeMode.System && e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
            Application.Current?.Dispatcher.Invoke(Refresh);
    }

    private void Refresh()
    {
        bool dark = mode == ThemeMode.Dark || (mode == ThemeMode.System && IsSystemDark());
        var baseColors = customTheme is not null ? Palettes.ResolveCustom(customTheme, dark) : Palettes.Resolve(palette, dark);
        Current = Palettes.ApplyContrast(baseColors, dark, contrast);
        var app = Application.Current;
        if (app is not null)
        {
            SetBrush(app, "InkBrush", Current.Ink);
            SetBrush(app, "MutedBrush", Current.Muted);
            SetBrush(app, "PaperBrush", Current.Paper);
            SetBrush(app, "LineBrush", Current.Line);
            SetBrush(app, "AccentBrush", Current.Accent);
            SetBrush(app, "SoftBrush", Current.Soft);
            SetBrush(app, "SelectedBrush", Current.Selected);
            SetGlassBrush(app, Current.Glass, Current.Accent);
            SetGlassBorderBrush(app, Current.GlassBorder, dark);
            SetDockEnhancementBrushes(app, Current, dark, contrast);
            SetBrush(app, "InputBackgroundBrush", Current.InputBackground);
            SetBrush(app, "SwitchOffBrush", Current.SwitchOff);
            SetBrush(app, "FolderBgBrush", Current.FolderBg);
            SetBrush(app, "FolderFgBrush", Current.FolderFg);
            SetBrush(app, "TooltipBgBrush", Current.TooltipBg);
        }
        Changed?.Invoke();
    }

    private static void SetBrush(Application app, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        app.Resources[key] = brush;
    }

    /// <summary>
    /// Dock 玻璃底色使用三段式纵向液态玻璃渐变（顶部细腻高光 + 清透主题中段 + 底部稳重沉淀）。
    /// </summary>
    private static void SetGlassBrush(Application app, Color color, Color accent)
    {
        bool dark = color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 128;
        var tinted = Blend(color, Color.FromArgb(color.A, accent.R, accent.G, accent.B), dark ? 0.07 : 0.04);
        var top = Blend(tinted, Colors.White, dark ? 0.12 : 0.50);
        var mid = tinted;
        var bottom = Blend(tinted, Colors.Black, dark ? 0.16 : 0.03);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop(top, 0.0));
        brush.GradientStops.Add(new GradientStop(mid, 0.42));
        brush.GradientStops.Add(new GradientStop(bottom, 1.0));
        brush.Freeze();
        app.Resources["GlassBrush"] = brush;
    }

    private static void SetGlassBorderBrush(Application app, Color borderColor, bool dark)
    {
        var top = Blend(borderColor, Colors.White, dark ? 0.35 : 0.25);
        var bottom = Color.FromArgb((byte)Math.Round(borderColor.A * (dark ? 0.45 : 0.65)), borderColor.R, borderColor.G, borderColor.B);
        var brush = new LinearGradientBrush(top, bottom, 90);
        brush.Freeze();
        app.Resources["GlassBorderBrush"] = brush;
    }

    /// <summary>
    /// 为 Pin 栏生成与主题协调且全配色高对比的分隔竖条、图标底槽与悬停高亮画刷。
    /// </summary>
    private static void SetDockEnhancementBrushes(Application app, PaletteColors current, bool dark, double contrastScale)
    {
        double sepBoost = Math.Clamp(contrastScale, AppSettings.MinThemeContrast, AppSettings.MaxThemeContrast);
        // 分隔竖条：以主题强调色混合高对比中性色，两端柔和渐隐、中段清晰醒目
        var sepBase = dark
            ? Blend(current.Accent, Colors.White, 0.30)
            : Blend(current.Accent, current.Ink, 0.25);
        byte sepMidA = (byte)Math.Clamp(Math.Round((dark ? 200 : 155) * sepBoost), 95, 255);
        byte sepEndA = (byte)Math.Clamp(Math.Round((dark ? 85 : 60) * sepBoost), 35, 160);
        var sepMid = Color.FromArgb(sepMidA, sepBase.R, sepBase.G, sepBase.B);
        var sepEnd = Color.FromArgb(sepEndA, sepBase.R, sepBase.G, sepBase.B);
        var sepBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        sepBrush.GradientStops.Add(new GradientStop(sepEnd, 0.0));
        sepBrush.GradientStops.Add(new GradientStop(sepMid, 0.25));
        sepBrush.GradientStops.Add(new GradientStop(sepMid, 0.75));
        sepBrush.GradientStops.Add(new GradientStop(sepEnd, 1.0));
        sepBrush.Freeze();
        app.Resources["DockSeparatorBrush"] = sepBrush;

        var sepBrushH = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        sepBrushH.GradientStops.Add(new GradientStop(sepEnd, 0.0));
        sepBrushH.GradientStops.Add(new GradientStop(sepMid, 0.25));
        sepBrushH.GradientStops.Add(new GradientStop(sepMid, 0.75));
        sepBrushH.GradientStops.Add(new GradientStop(sepEnd, 1.0));
        sepBrushH.Freeze();
        app.Resources["DockSeparatorHorizontalBrush"] = sepBrushH;

        // 悬停文字高亮色：确保深色下足够亮、浅色下足够实
        var labelHi = dark
            ? Blend(current.Accent, Colors.White, 0.30)
            : Blend(current.Accent, Colors.Black, 0.14);
        SetBrush(app, "DockLabelHighlightBrush", labelHi);

        // 图标底槽与细描边：深色主题下适度提亮底槽，避免纯黑图标（如 ChatGPT）沉入暗底
        var slotFill = dark
            ? Color.FromArgb(178,
                (byte)Math.Min(255, current.Paper.R + 28),
                (byte)Math.Min(255, current.Paper.G + 30),
                (byte)Math.Min(255, current.Paper.B + 36))
            : Color.FromArgb(205, 255, 255, 255);
        SetBrush(app, "DockIconSlotBrush", slotFill);

        byte slotBorderA = (byte)Math.Clamp(Math.Round((dark ? 42 : 28) * sepBoost), 16, 110);
        var slotBorder = dark
            ? Color.FromArgb(slotBorderA, 255, 255, 255)
            : Color.FromArgb(slotBorderA, current.Ink.R, current.Ink.G, current.Ink.B);
        SetBrush(app, "DockIconSlotBorderBrush", slotBorder);

        var hoverFill = dark
            ? Color.FromArgb(215,
                (byte)Math.Round(current.Paper.R + (current.Accent.R - current.Paper.R) * 0.26),
                (byte)Math.Round(current.Paper.G + (current.Accent.G - current.Paper.G) * 0.26),
                (byte)Math.Round(current.Paper.B + (current.Accent.B - current.Paper.B) * 0.26))
            : Color.FromArgb(230,
                (byte)Math.Round(255 + (current.Accent.R - 255) * 0.14),
                (byte)Math.Round(255 + (current.Accent.G - 255) * 0.14),
                (byte)Math.Round(255 + (current.Accent.B - 255) * 0.14));
        SetBrush(app, "DockIconHoverBrush", hoverFill);
    }

    private static Color Blend(Color color, Color target, double amount) => Color.FromArgb(
        color.A,
        (byte)Math.Round(color.R + (target.R - color.R) * amount),
        (byte)Math.Round(color.G + (target.G - color.G) * amount),
        (byte)Math.Round(color.B + (target.B - color.B) * amount));

    public static bool IsSystemDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        object? value = key?.GetValue("AppsUseLightTheme");
        return value is int i && i == 0;
    }
}
