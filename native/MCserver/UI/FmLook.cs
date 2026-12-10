using System.Windows;
using System.Windows.Media;
using MCserver.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace MCserver.UI;

/// <summary>
/// Re-skins MCserver's window with FM's (Praeco's) theme, so it looks like the rest of the
/// person's FM. Without a theme (or with "Match FM's look" off) it's MCserver's own look:
/// night (dark), day (light), or auto, which is day from 7 AM to 7 PM (0.9.12).
/// Everything in the window reads these brushes as DynamicResource, so this applies live.
/// </summary>
public static class FmLook
{
    static readonly Color Green = Color.FromRgb(0x6C, 0xCB, 0x5F);
    static bool _wasLight;
    static bool _themed;

    /// <summary>The colours that were applied last (tests read this).</summary>
    public static bool IsLight => _wasLight;

    /// <summary>The clock Auto follows (tests set it).</summary>
    public static Func<DateTime> Now = () => DateTime.Now;

    /// <summary>Day lasts from 7 AM to 7 PM.</summary>
    public static bool IsDaytime(DateTime t) => t.Hour >= 7 && t.Hour < 19;

    /// <summary>True when the window uses MCserver's own look (not FM's) and that look is Auto.</summary>
    public static bool FollowsClock(Settings settings) => !UsesFm(settings) && settings.Look == "auto";

    /// <summary>Whether MCserver's own look is the day one right now.</summary>
    public static bool WantsDay(Settings settings) => settings.Look switch
    {
        "day" => true,
        "auto" => IsDaytime(Now()),
        _ => false,
    };

    static bool UsesFm(Settings settings) =>
        settings.MatchFm && settings.FmTheme is { } t && Parse(t.Bg) is not null && Parse(t.Text) is not null;

    public static void Apply(Settings settings)
    {
        var t = settings.MatchFm ? settings.FmTheme : null;
        if (t is null || Parse(t.Bg) is not { } bg || Parse(t.Text) is not { } text)
        {
            ApplyColors(WantsDay(settings) ? Day() : Default());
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
            Light: light,
            Fm: true));
    }

    record Look(Color Window, Color Panel, Color Card, Color CardHover, Color Line, Color LineHover, Color Tile,
        Color Muted, Color Faint, Color? Text, Color Accent, double Corners, bool Light, bool Fm = false);

    /// <summary>
    /// 0.9.12: MCserver's own day look: a white floor under a grey fog. Fog-grey window, white cards,
    /// dark text, a deeper green that reads on white.
    /// </summary>
    static Look Day() => new(
        // 0.9.13: panels and cards are a little see-through, so the fog behind the whole window shows.
        Window: Color.FromRgb(0xE1, 0xE4, 0xE8), Panel: Color.FromArgb(0xB8, 0xF4, 0xF5, 0xF7),
        Card: Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF), CardHover: Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF),
        Line: Color.FromRgb(0xD2, 0xD6, 0xDB), LineHover: Color.FromRgb(0xB8, 0xBE, 0xC6),
        Tile: Color.FromArgb(0xA8, 0xE2, 0xE5, 0xE9),
        Muted: Color.FromRgb(0x5B, 0x62, 0x70), Faint: Color.FromRgb(0x84, 0x8B, 0x97),
        Text: Color.FromRgb(0x1B, 0x1E, 0x24), Accent: Color.FromRgb(0x3A, 0x9A, 0x45), Corners: 10, Light: true);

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
        ApplyScenery(res, l.Light, l.Window);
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
            if (l.Fm && inter) w.FontFamily = new FontFamily("Inter");
            else w.ClearValue(System.Windows.Controls.Control.FontFamilyProperty);
        }
    }

    /// <summary>
    /// The gradients behind the hosting panel and the skin (0.9.12): a dark green glow at night;
    /// by day, grey fog fading down to a white floor. Light FM themes get the day ones too.
    /// </summary>
    static void ApplyScenery(ResourceDictionary res, bool day, Color window)
    {
        // 0.9.13: by day the whole window stands in the fog, on the white floor.
        res["BackdropBrush"] = day ? Fog("#C3C8CE", 0.86) : Solid(window);
        // The skin stands on the floor: its feet are about three quarters of the way down.
        // 0.9.14: the backdrop behind the skin fades out at its edges, so it has no hard bottom edge.
        res["SkyBrush"] = day
            ? Linear(new Point(0.5, 0), new Point(0.5, 1), (0, Hex("#BCC2C9")), (0.55, Mix(Hex("#BCC2C9"), Colors.White, 0.6)), (1, Color.FromArgb(0, 0xFF, 0xFF, 0xFF)))
            : Radial((0, Hex("#2A3B2C")), (0.7, Color.FromArgb(0x60, 0x1E, 0x27, 0x20)), (1, Color.FromArgb(0, 0x14, 0x15, 0x19)));
        // The hosting panel is tall: fog most of the way, floor at the bottom. State colours tint the fog.
        res["HeroBrush"] = day ? Fog("#C6CBD1", 0.84) : Diagonal("#22252D", "#1A1C22");
        // By day the state colours are only a very light hint in the fog.
        res["HeroHostingBrush"] = day ? Fog(Hint("#7FC774"), 0.84) : Diagonal("#24402A", "#1A231C");
        res["HeroFriendBrush"] = day ? Fog(Hint("#6FA8D6"), 0.84) : Diagonal("#1F3546", "#181E25");
        res["HeroWarnBrush"] = day ? Fog(Hint("#D9B45A"), 0.84) : Diagonal("#3A3220", "#1F1D18");
        Set(res, "HeroHostingLine", Hex(day ? "#9CCB95" : "#3C6B37"));
        Set(res, "HeroFriendLine", Hex(day ? "#93BEDC" : "#2E5A78"));
        Set(res, "HeroWarnLine", Hex(day ? "#D9BE7A" : "#5E4E25"));
        Set(res, "HostPillBrush", Hex(day ? "#E6F4E4" : "#16241A"));
        Set(res, "HostPillLine", Hex(day ? "#A9D3A2" : "#2C4A33"));
    }

    static Color Hex(string h) => Parse(h)!.Value;

    static Brush Solid(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>The plain fog grey with just a touch (12%) of a colour.</summary>
    static Color Hint(string tint) => Mix(Hex("#C6CBD1"), Hex(tint), 0.12);

    static Brush Diagonal(string a, string b) => Linear(new Point(0, 0), new Point(1, 1), (0, Hex(a)), (1, Hex(b)));

    /// <summary>Grey fog (tinted at the top) thinning out towards a white floor that starts at <paramref name="floor"/>.</summary>
    static Brush Fog(string top, double floor) => Fog(Hex(top), floor);

    static Brush Fog(Color top, double floor) => Linear(new Point(0.5, 0), new Point(0.5, 1),
        // 0.9.14: the fog thins into the floor smoothly, with no hard horizon line.
        (0, top), (floor * 0.6, Mix(top, Colors.White, 0.55)), (floor - 0.12, Mix(top, Colors.White, 0.8)),
        (floor + 0.04, Colors.White), (1, Colors.White));

    static Brush Linear(Point start, Point end, params (double At, Color C)[] stops)
    {
        var b = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        foreach (var (at, c) in stops) b.GradientStops.Add(new GradientStop(c, at));
        b.Freeze();
        return b;
    }

    static Brush Radial(params (double At, Color C)[] stops)
    {
        var b = new RadialGradientBrush { GradientOrigin = new Point(0.5, 0.75), Center = new Point(0.5, 0.7), RadiusX = 0.75, RadiusY = 0.6 };
        foreach (var (at, c) in stops) b.GradientStops.Add(new GradientStop(c, at));
        b.Freeze();
        return b;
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
