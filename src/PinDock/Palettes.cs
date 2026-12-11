using System.Windows.Media;

namespace PinDock;

public readonly record struct PaletteColors(
    Color Ink,
    Color Muted,
    Color Paper,
    Color Line,
    Color Accent,
    Color Soft,
    Color Selected,
    Color Glass,
    Color GlassBorder,
    Color InputBackground,
    Color SwitchOff,
    Color FolderBg,
    Color FolderFg,
    Color TooltipBg);

public static class Palettes
{
    public static PaletteColors Resolve(Palette palette, bool dark) => (palette, dark) switch
    {
        // 人气现代主题（Catppuccin / Tokyo Night / Nord / Linear / Rosé Pine / Dracula）
        (Palette.Catppuccin, false) => C("#4C4F69", "#6C6F85", "#EFF1F5", "#CCD0DA", "#8839EF", "#E6E9EF", "#E9DFFA", 0.90, "#EFF1F8", dark: false),
        (Palette.Catppuccin, true) => C("#CDD6F4", "#A6ADC8", "#1E1E2E", "#313244", "#CBA6F7", "#27273A", "#322A46", 0.92, "#1E1E2E", dark: true),
        (Palette.TokyoNight, false) => C("#343B58", "#6172B0", "#E8EAF2", "#CBD0E3", "#2E7DE9", "#DCE0EE", "#D6E4FB", 0.90, "#EAECF5", dark: false),
        (Palette.TokyoNight, true) => C("#C0CAF5", "#828BB8", "#1A1B26", "#2F334D", "#7AA2F7", "#24283B", "#283457", 0.92, "#1A1C28", dark: true),
        (Palette.Nord, false) => C("#2E3440", "#5C677D", "#ECEFF4", "#D8DEE9", "#5E81AC", "#E5E9F0", "#DCE6F2", 0.90, "#EEF2F7", dark: false),
        (Palette.Nord, true) => C("#ECEFF4", "#9AA7BC", "#242933", "#3B4252", "#88C0D0", "#2E3440", "#2C3E4A", 0.92, "#242A35", dark: true),
        (Palette.Linear, false) => C("#18181B", "#71717A", "#FAFAFC", "#E4E4E7", "#5E6AD2", "#F1F1F6", "#E9EBFA", 0.90, "#FAFAFE", dark: false),
        (Palette.Linear, true) => C("#F4F4F5", "#A1A1AA", "#111217", "#27272E", "#818CF8", "#1C1D24", "#232542", 0.93, "#12131A", dark: true),
        (Palette.RosePine, false) => C("#575279", "#797593", "#FAF4ED", "#DFDAD9", "#D7827E", "#F2E9E1", "#F4DFDC", 0.91, "#FBF5EF", dark: false),
        (Palette.RosePine, true) => C("#E0DEF4", "#908CAA", "#191724", "#2E2B3E", "#EBBCBA", "#232033", "#362835", 0.92, "#1B1828", dark: true),
        (Palette.Dracula, false) => C("#282A36", "#6272A4", "#F7F7FB", "#DDDDE8", "#7C3AED", "#EEEBF8", "#EAE2FD", 0.90, "#F7F6FC", dark: false),
        (Palette.Dracula, true) => C("#F8F8F2", "#9EA8C7", "#21222C", "#383A4C", "#BD93F9", "#2C2E3E", "#372E4E", 0.92, "#22232F", dark: true),

        // macOS 液态玻璃系列：Apple 系统强调色 + 轻度液态玻璃微染
        (Palette.MacBlue, false) => C("#1D1D1F", "#6E6E73", "#F5F7FA", "#D6DCE6", "#007AFF", "#EAF0F8", "#DFEEFF", 0.89, "#F1F6FF", dark: false),
        (Palette.MacBlue, true) => C("#F5F5F7", "#9EA5B0", "#181C23", "#2E3542", "#0A84FF", "#232A36", "#162C46", 0.92, "#1A212D", dark: true),
        (Palette.MacPurple, false) => C("#1D1D1F", "#6E6E73", "#F8F5FA", "#DFD6E8", "#9333EA", "#F1EBF8", "#EFE4FC", 0.89, "#F7F2FF", dark: false),
        (Palette.MacPurple, true) => C("#F5F5F7", "#A79FB0", "#1C1822", "#352D40", "#BF5AF2", "#292233", "#311E42", 0.92, "#221C2C", dark: true),
        (Palette.MacPink, false) => C("#1D1D1F", "#6E6E73", "#FAF5F7", "#E8D6DC", "#FF2D55", "#F8EBEF", "#FFE4EB", 0.89, "#FFF2F6", dark: false),
        (Palette.MacPink, true) => C("#F5F5F7", "#B09EA4", "#20171B", "#3D2B32", "#FF375F", "#302127", "#3D1B27", 0.92, "#281B21", dark: true),
        (Palette.MacOrange, false) => C("#1D1D1F", "#6E6E73", "#FAF7F3", "#E8DED2", "#F97316", "#F7EFE6", "#FFEDD8", 0.89, "#FFF7EE", dark: false),
        (Palette.MacOrange, true) => C("#F5F5F7", "#B0A69A", "#201B16", "#3D3328", "#FF9F0A", "#30271E", "#3D2A16", 0.92, "#292118", dark: true),
        (Palette.MacGreen, false) => C("#1D1D1F", "#6E6E73", "#F4FAF6", "#D4E6DA", "#16A34A", "#E8F4EC", "#DEF7E6", 0.89, "#F0FBF4", dark: false),
        (Palette.MacGreen, true) => C("#F5F5F7", "#9BB0A3", "#161F1A", "#2A3B31", "#30D158", "#202E26", "#173322", 0.92, "#19261E", dark: true),
        (Palette.MacGraphite, false) => C("#1D1D1F", "#6E6E73", "#F5F5F7", "#DCDCE0", "#52525B", "#EAEAEF", "#E6E6EC", 0.89, "#F4F4F7", dark: false),
        (Palette.MacGraphite, true) => C("#F5F5F7", "#A1A1A6", "#1A1A1E", "#323238", "#A1A1AA", "#26262C", "#2F2F36", 0.92, "#1F1F24", dark: true),

        // 自然极简系列（现代清透升级，保持枚举向后兼容）
        (Palette.Forest, false) => C("#13302A", "#57736B", "#F4FBF8", "#D3E7DF", "#10B981", "#E2F5ED", "#D6F4E8", 0.90, "#F1FBF7", dark: false),
        (Palette.Forest, true) => C("#ECF7F3", "#8AA89E", "#121D1A", "#243832", "#34D399", "#1B2C27", "#19382E", 0.92, "#15231F", dark: true),
        (Palette.Ocean, false) => C("#132D42", "#56748C", "#F2F9FD", "#D0E3F0", "#0284C7", "#E0F0FA", "#D4ECFA", 0.90, "#EFF8FE", dark: false),
        (Palette.Ocean, true) => C("#ECF5FC", "#8AA6BE", "#111C26", "#233647", "#38BDF8", "#1A2A38", "#163348", 0.92, "#14212D", dark: true),
        (Palette.Sand, false) => C("#382B19", "#7F6D54", "#FDF9F2", "#E8DEC9", "#D97706", "#F5ECDC", "#FBEBD0", 0.90, "#FDF8EF", dark: false),
        (Palette.Sand, true) => C("#F7F1E6", "#ADA08D", "#1E1A14", "#383024", "#FBBF24", "#2B251C", "#3A2E1A", 0.92, "#241F17", dark: true),
        (Palette.Clay, false) => C("#3D1E26", "#87616B", "#FFF4F6", "#EDD4DA", "#E11D48", "#FCE6EB", "#FDDCE3", 0.90, "#FFF2F5", dark: false),
        (Palette.Clay, true) => C("#FAEDF0", "#B5959D", "#211519", "#3B262D", "#FB7185", "#2E1E24", "#3E1F29", 0.92, "#27191E", dark: true),
        (Palette.Graphite, false) => C("#1E293B", "#64748B", "#F4F6F9", "#D8E0EA", "#475569", "#E6ECF2", "#DCE4EE", 0.90, "#F3F6FA", dark: false),
        (Palette.Graphite, true) => C("#F1F5F9", "#94A3B8", "#151921", "#2A3241", "#94A3B8", "#1E2530", "#253041", 0.92, "#181E28", dark: true),
        _ => throw new ArgumentOutOfRangeException(nameof(palette), palette, null)
    };

    /// <summary>从自定义主题的基底色与强调色派生完整协调色板，自动保证文字与边框对比度。</summary>
    public static PaletteColors ResolveCustom(CustomThemeDefinition theme, bool dark)
    {
        Color paper = TryParseHex(dark ? theme.DarkPaper : theme.LightPaper, dark ? Parse("#151821") : Parse("#F8FAFC"));
        Color accent = TryParseHex(dark ? theme.DarkAccent : theme.LightAccent, dark ? Parse("#60A5FA") : Parse("#007AFF"));
        Color ink = dark ? Mix(Colors.White, paper, 0.08) : Mix(Parse("#111318"), paper, 0.08);
        Color muted = dark ? Mix(ink, paper, 0.36) : Mix(ink, paper, 0.44);
        Color line = dark ? Mix(paper, Colors.White, 0.14) : Mix(paper, Colors.Black, 0.12);
        Color soft = dark ? Mix(paper, Colors.White, 0.08) : Mix(paper, Colors.Black, 0.05);
        Color selected = dark ? Mix(paper, accent, 0.24) : Mix(paper, accent, 0.14);
        Color glass = Color.FromArgb((byte)Math.Round((dark ? 0.92 : 0.90) * 255), paper.R, paper.G, paper.B);
        Color border = dark
            ? Mix(Color.FromArgb(74, 255, 255, 255), Color.FromArgb(96, accent.R, accent.G, accent.B), 0.26)
            : Mix(Color.FromArgb(208, 255, 255, 255), Color.FromArgb(165, accent.R, accent.G, accent.B), 0.16);

        return new(
            ink,
            muted,
            paper,
            line,
            accent,
            soft,
            selected,
            glass,
            border,
            dark ? Mix(paper, Colors.Black, 0.20) : Color.FromArgb(215, 255, 255, 255),
            dark ? Mix(paper, Colors.White, 0.22) : Mix(paper, Colors.Black, 0.18),
            Mix(paper, accent, dark ? 0.26 : 0.14),
            dark ? Mix(accent, Colors.White, 0.34) : Mix(accent, Colors.Black, 0.18),
            dark ? Mix(paper, Colors.Black, 0.32) : Mix(ink, Colors.Black, 0.12));
    }

    public static PaletteColors ResolveEffective(AppSettings settings, bool dark)
    {
        var custom = FindActiveCustomTheme(settings);
        var baseColors = custom is not null ? ResolveCustom(custom, dark) : Resolve(settings.Palette, dark);
        return ApplyContrast(baseColors, dark, settings.ThemeContrast);
    }

    public static CustomThemeDefinition? FindActiveCustomTheme(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ActiveCustomThemeId) || settings.CustomThemes is null)
            return null;
        return settings.CustomThemes.FirstOrDefault(t =>
            string.Equals(t.Id, settings.ActiveCustomThemeId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>按对比度系数（0.6–1.4）统一增强或柔和化边框、弱化文字、高亮与玻璃描边。</summary>
    public static PaletteColors ApplyContrast(PaletteColors c, bool dark, double contrast)
    {
        double clamped = Math.Clamp(contrast, AppSettings.MinThemeContrast, AppSettings.MaxThemeContrast);
        if (Math.Abs(clamped - 1.0) < 0.005)
            return c;

        double delta = clamped - 1.0; // -0.4 .. +0.4
        Color pole = dark ? Colors.White : Colors.Black;
        Color line = delta > 0
            ? Mix(c.Line, pole, delta * 0.42)
            : Mix(c.Line, c.Paper, -delta * 0.55);
        Color muted = delta > 0
            ? Mix(c.Muted, c.Ink, delta * 0.45)
            : Mix(c.Muted, c.Paper, -delta * 0.32);
        Color soft = delta > 0
            ? Mix(c.Soft, pole, delta * 0.12)
            : Mix(c.Soft, c.Paper, -delta * 0.30);
        Color selected = delta > 0
            ? Mix(c.Selected, c.Accent, delta * 0.18)
            : Mix(c.Selected, c.Paper, -delta * 0.25);
        byte glassBorderA = (byte)Math.Clamp(Math.Round(c.GlassBorder.A * (1.0 + delta * 0.65)), 24, 245);
        Color glassBorder = Color.FromArgb(glassBorderA, c.GlassBorder.R, c.GlassBorder.G, c.GlassBorder.B);

        return c with
        {
            Muted = muted,
            Line = line,
            Soft = soft,
            Selected = selected,
            GlassBorder = glassBorder
        };
    }

    public static string ToCssHex(Color color) =>
        color.A == 255
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : $"#{color.R:X2}{color.G:X2}{color.B:X2}{color.A:X2}";

    public static bool TryNormalizeHex(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length == 4)
            s = $"#{s[1]}{s[1]}{s[2]}{s[2]}{s[3]}{s[3]}";
        if (s.Length != 7) return false;
        for (int i = 1; i < 7; i++)
        {
            char ch = s[i];
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                return false;
        }
        normalized = s.ToUpperInvariant();
        return true;
    }

    private static Color TryParseHex(string? raw, Color fallback) =>
        TryNormalizeHex(raw, out string norm) ? Parse(norm) : fallback;

    private static PaletteColors C(
        string ink,
        string muted,
        string paper,
        string line,
        string accent,
        string soft,
        string selected,
        double glassAlpha,
        string glassRgb,
        bool dark)
    {
        var paperColor = Parse(paper);
        var accentColor = Parse(accent);
        var baseGlass = Parse(glassRgb);
        baseGlass.A = (byte)Math.Round(glassAlpha * 255);
        var borderColor = dark
            ? Mix(Color.FromArgb(72, 255, 255, 255), Color.FromArgb(92, accentColor.R, accentColor.G, accentColor.B), 0.24)
            : Mix(Color.FromArgb(208, 255, 255, 255), Color.FromArgb(160, accentColor.R, accentColor.G, accentColor.B), 0.14);

        return new(
            Parse(ink),
            Parse(muted),
            paperColor,
            Parse(line),
            accentColor,
            Parse(soft),
            Parse(selected),
            baseGlass,
            borderColor,
            dark ? Mix(paperColor, Colors.Black, 0.20) : Color.FromArgb(215, 255, 255, 255),
            dark ? Mix(paperColor, Colors.White, 0.22) : Mix(paperColor, Colors.Black, 0.18),
            Mix(paperColor, accentColor, dark ? 0.26 : 0.14),
            dark ? Mix(accentColor, Colors.White, 0.34) : Mix(accentColor, Colors.Black, 0.18),
            dark ? Mix(paperColor, Colors.Black, 0.32) : Mix(Parse(ink), Colors.Black, 0.12));
    }

    private static Color Mix(Color a, Color b, double t)
    {
        byte Blend(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromArgb(Blend(a.A, b.A), Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;
}
