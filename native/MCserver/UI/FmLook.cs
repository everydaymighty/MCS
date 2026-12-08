using System.Windows;
using System.Windows.Media;
using MCserver.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace MCserver.UI;

/// <summary>
/// Re-skins MCserver's window with FM's (Praeco's) theme, so it looks like the rest of the
/// person's FM. Without a theme (or with "Match FM's look" off) it's MCserver's own dark look.
/// Everything in the window reads these brushes as DynamicResource, so this applies live.
/// </summary>
public static class FmLook
{
    static readonly Color Green = Color.FromRgb(0x6C, 0xCB, 0x5F);
    static bool _wasLight;
    static bool _themed;

    /// <summary>The colours that were applied last (tests read this).</summary>
    public static bool IsLight => _wasLight;

    public static void Apply(Settings settings)
    {
        var t = settings.MatchFm ? settings.FmTheme : null;
        if (t is null || Parse(t.Bg) is not { } bg || Parse(t.Text) is not { } text)
        {
            ApplyColors(Default());
            return;
        }
        var accent = Parse(t.Accent) ?? Green;
        // FM's default theme uses the text colour as its accent; a green reads better on buttons here.
        if (Distance(accent, text) < 40) accent = Green;
        var light = Luminance(bg) > 0.5;
        ApplyColors(new Look(
            Window: light ? Mix(bg, Colors.Black, 0.03) : Mix(bg, Colors.Black, 0.18),
            Panel: bg,
            Card: Mix(bg, text, 0.06),
            CardHover: Mix(bg, text, 0.10),
            Line: Mix(bg, text, 0.14),
            LineHover: Mix(bg, text, 0.24),
            Tile: Mix(bg, text, 0.12),
            Muted: WithAlpha(text, 0.70),
            Faint: WithAlpha(text, 0.48),
            Text: text,
            Accent: accent,
            Corners: t.Corners ?? 10,
            Light: light));
    }

    record Look(Color Window, Color Panel, Color Card, Color CardHover, Color Line, Color LineHover, Color Tile,
        Color Muted, Color Faint, Color? Text, Color Accent, double Corners, bool Light);

    static Look Default() => new(
        Window: Color.FromRgb(0x10, 0x11, 0x14), Panel: Color.FromRgb(0x14, 0x15, 0x19),
        Card: Color.FromRgb(0x1D, 0x1F, 0x25), CardHover: Color.FromRgb(0x25, 0x28, 0x2F),
        Line: Color.FromRgb(0x2C, 0x2F, 0x37), LineHover: Color.FromRgb(0x3A, 0x40, 0x4C),
        Tile: Color.FromRgb(0x2A, 0x2D, 0x35),
        Muted: Color.FromRgb(0x9E, 0xA3, 0xAE), Faint: Color.FromRgb(0x6B, 0x70, 0x7B),
        Text: null, Accent: Green, Corners: 10, Light: false);

    static void ApplyColors(Look l)
    {
        var app = Application.Current;
        if (app is null) return;
        var res = app.Resources;

        if (l.Light != _wasLight || l.Light)
        {
            ApplicationThemeManager.Apply(l.Light ? ApplicationTheme.Light : ApplicationTheme.Dark, WindowBackdropType.None, false);
            _wasLight = l.Light;
        }
        // Primary buttons take FM's accent; MCserver's own look keeps the Windows accent colour.
        if (l.Text is not null) ApplicationAccentColorManager.Apply(l.Accent, l.Light ? ApplicationTheme.Light : ApplicationTheme.Dark, false);
        else if (_themed) ApplicationAccentColorManager.ApplySystemAccent();
        _themed = l.Text is not null;

        Set(res, "WindowBrush", l.Window);
        Set(res, "PanelBrush", l.Panel);
        Set(res, "CardBrush", l.Card);
        Set(res, "CardHover", l.CardHover);
        Set(res, "LineBrush", l.Line);
        Set(res, "LineHover", l.LineHover);
        Set(res, "TileBrush", l.Tile);
        Set(res, "MutedBrush", l.Muted);
        Set(res, "FaintBrush", l.Faint);
        Set(res, "GrassBrush", l.Accent);
        res["CardCorner"] = new CornerRadius(l.Corners);
        res["SmallCorner"] = new CornerRadius(Math.Max(0, l.Corners * 0.8));

        // FM's own text colour, where it has one (WPF-UI's text brushes otherwise).
        foreach (var key in new[] { "TextFillColorPrimaryBrush" })
        {
            if (l.Text is { } tc) Set(res, key, tc);
            else res.Remove(key);
        }

        // FM's default font is Inter; use it when this PC has it.
        var inter = Fonts.SystemFontFamilies.Any(f => f.Source.Equals("Inter", StringComparison.OrdinalIgnoreCase));
        if (app.MainWindow is { } w)
        {
            if (l.Text is not null && inter) w.FontFamily = new FontFamily("Inter");
            else w.ClearValue(System.Windows.Controls.Control.FontFamilyProperty);
        }
    }

    static void Set(ResourceDictionary res, string key, Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        res[key] = b;
    }

    public static Color? Parse(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex[0] != '#') return null;
        try
        {
            if (hex.Length == 4) hex = $"#{hex[1]}{hex[1]}{hex[2]}{hex[2]}{hex[3]}{hex[3]}";
            return hex.Length == 7 ? (Color)ColorConverter.ConvertFromString(hex) : null;
        }
        catch { return null; }
    }

    public static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)Math.Round(255 * a), c.R, c.G, c.B);

    public static double Luminance(Color c)
    {
        static double Ch(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    static double Distance(Color a, Color b) =>
        Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
}
