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

    /// <summary>
    /// 0.9.20: the blue MCserver's primary buttons have at night (Windows' accent blue, light shade),
    /// now also used by day, with dark text on it.
    /// </summary>
    public static readonly Color ButtonBlue = Color.FromRgb(0x76, 0xB9, 0xED);

    /// <summary>The Windows accent blue that checkboxes, toggles and accent text use by day.</summary>
    static readonly Color DayAccentBlue = Color.FromRgb(0x00, 0x78, 0xD4);

    /// <summary>The button colours MCserver sets itself, over WPF-UI's own (tests read these keys).</summary>
    static readonly string[] ButtonKeys =
    {
        "AccentButtonBackground", "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed",
        "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed",
    };

    /// <summary>0.9.28: the night look's text: a soft white instead of pure white, easier on the eyes.</summary>
    public static readonly Color NightInk = Color.FromRgb(0xE6, 0xE8, 0xEC);

    static readonly string[] DisabledKeys = { "ButtonBackgroundDisabled", "ButtonForegroundDisabled" };

    /// <summary>
    /// 0.9.28: WPF-UI's own control colours that MCserver's night look sets itself, so buttons, boxes and
    /// lists sit quietly on the dark floor: solid fills a step above the cards, one thin flat edge instead of
    /// WPF-UI's lighter top edge, and soft white text. Removed again for day and for FM's themes.
    /// </summary>
    static readonly (string Key, Color Color)[] NightControls =
    {
        ("ButtonBackground", Color.FromRgb(0x1B, 0x1D, 0x22)),
        ("ButtonBackgroundPointerOver", Color.FromRgb(0x22, 0x25, 0x2B)),
        ("ButtonBackgroundPressed", Color.FromRgb(0x17, 0x19, 0x1D)),
        ("ButtonForeground", NightInk),
        ("ButtonForegroundPointerOver", NightInk),
        ("ButtonBorderBrushPressed", Color.FromRgb(0x22, 0x25, 0x2B)),
        ("ControlElevationBorderBrush", Color.FromRgb(0x24, 0x27, 0x2D)),
        ("TextControlElevationBorderBrush", Color.FromRgb(0x24, 0x27, 0x2D)),
        ("TextControlBackground", Color.FromRgb(0x15, 0x17, 0x1B)),
        ("TextControlBackgroundPointerOver", Color.FromRgb(0x19, 0x1B, 0x20)),
        ("TextControlBackgroundFocused", Color.FromRgb(0x12, 0x13, 0x17)),
        ("TextControlForeground", NightInk),
        ("ComboBoxBackground", Color.FromRgb(0x1B, 0x1D, 0x22)),
        ("ComboBoxBackgroundFocused", Color.FromRgb(0x1B, 0x1D, 0x22)),
        ("ComboBoxBackgroundPointerOver", Color.FromRgb(0x22, 0x25, 0x2B)),
        ("ComboBoxForeground", NightInk),
    };

    /// <summary>The night control keys MCserver sets (tests read these).</summary>
    public static IEnumerable<string> NightControlKeys => NightControls.Select(c => c.Key);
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

    /// <param name="UiAccent">The accent for checkboxes, toggles and accent text, when it isn't <paramref name="Accent"/>.</param>
    /// <param name="Button">The primary buttons' own colour, when it isn't the accent's.</param>
    /// <param name="Night">MCserver's own night look (0.9.28): quiet controls, soft white text, calmer primary buttons.</param>
    record Look(Color Window, Color Panel, Color Card, Color CardHover, Color Line, Color LineHover, Color Tile,
        Color Muted, Color Faint, Color? Text, Color Accent, double Corners, bool Light, bool Fm = false,
        Color? UiAccent = null, Color? Button = null, bool Night = false);

    /// <summary>
    /// 0.9.12: MCserver's own day look: a white floor under a grey fog. Fog-grey window, white cards,
    /// dark text, a deeper green that reads on white.
    /// 0.9.20: the primary buttons are blue again (the night blue, with dark text), because the green
    /// ones showed white text on a pale green that was hard to read. Green stays for "online" and "in pack".
    /// </summary>
    static Look Day() => new(
        // 0.9.13: panels and cards are a little see-through, so the fog behind the whole window shows.
        Window: Color.FromRgb(0xE1, 0xE4, 0xE8), Panel: Color.FromArgb(0xB8, 0xF4, 0xF5, 0xF7),
        Card: Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF), CardHover: Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF),
        Line: Color.FromRgb(0xD2, 0xD6, 0xDB), LineHover: Color.FromRgb(0xB8, 0xBE, 0xC6),
        Tile: Color.FromArgb(0xA8, 0xE2, 0xE5, 0xE9),
        Muted: Color.FromRgb(0x5B, 0x62, 0x70), Faint: Color.FromRgb(0x84, 0x8B, 0x97),
        Text: Color.FromRgb(0x1B, 0x1E, 0x24), Accent: Color.FromRgb(0x3A, 0x9A, 0x45), Corners: 10, Light: true,
        UiAccent: DayAccentBlue, Button: ButtonBlue);

    /// <summary>
    /// MCserver's own night look.
    /// 0.9.28: cleaner and less bright. Cards sit just above the dark floor with a thin, faint edge,
    /// chips and tiles are a step darker, and edges only show a little more on hover.
    /// </summary>
    static Look Default() => new(
        Window: Color.FromRgb(0x0F, 0x10, 0x13), Panel: Color.FromRgb(0x14, 0x15, 0x19),
        Card: Color.FromRgb(0x17, 0x19, 0x1D), CardHover: Color.FromRgb(0x1C, 0x1E, 0x23),
        Line: Color.FromRgb(0x21, 0x23, 0x29), LineHover: Color.FromRgb(0x2D, 0x31, 0x39),
        Tile: Color.FromRgb(0x1F, 0x21, 0x26),
        Muted: Color.FromRgb(0x9A, 0x9F, 0xAA), Faint: Color.FromRgb(0x6B, 0x70, 0x7B),
        Text: null, Accent: Green, Corners: 10, Light: false, Night: true);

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
        if (l.Text is not null) ApplicationAccentColorManager.Apply(l.UiAccent ?? l.Accent, l.Light ? ApplicationTheme.Light : ApplicationTheme.Dark, false);
        else if (_themed) ApplicationAccentColorManager.ApplySystemAccent();
        _themed = l.Text is not null;
        ApplyButtons(app, res, l);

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

        // FM's own text colour, where it has one; the night look's soft white; WPF-UI's text brushes otherwise.
        foreach (var key in new[] { "TextFillColorPrimaryBrush" })
        {
            if ((l.Text ?? (l.Night ? NightInk : (Color?)null)) is { } tc) Set(res, key, tc);
            else res.Remove(key);
        }
        ApplyNightControls(res, l);

        // FM's default font is Inter; use it when this PC has it.
        var inter = Fonts.SystemFontFamilies.Any(f => f.Source.Equals("Inter", StringComparison.OrdinalIgnoreCase));
        if (app.MainWindow is { } w)
        {
            if (l.Fm && inter) w.FontFamily = new FontFamily("Inter");
            else w.ClearValue(System.Windows.Controls.Control.FontFamilyProperty);
        }
    }

    /// <summary>0.9.28: the night look's own control colours (see <see cref="NightControls"/>); gone for any other look.</summary>
    static void ApplyNightControls(ResourceDictionary res, Look l)
    {
        foreach (var (key, color) in NightControls)
        {
            if (l.Night) Set(res, key, color);
            else res.Remove(key);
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
            : Radial((0, Hex("#233227")), (0.7, Color.FromArgb(0x50, 0x1C, 0x24, 0x1E)), (1, Color.FromArgb(0, 0x14, 0x15, 0x19)));
        // The hosting panel is tall: fog most of the way, floor at the bottom. State colours tint the fog.
        // 0.9.28: at night the hosting panel is a step quieter, closer to the floor.
        res["HeroBrush"] = day ? Fog("#C6CBD1", 0.84) : Diagonal("#1B1D23", "#15161B");
        // By day the state colours are only a very light hint in the fog.
        res["HeroHostingBrush"] = day ? Fog(Hint("#7FC774"), 0.84) : Diagonal("#1F3524", "#161D18");
        res["HeroFriendBrush"] = day ? Fog(Hint("#6FA8D6"), 0.84) : Diagonal("#1A2C3A", "#151A20");
        res["HeroWarnBrush"] = day ? Fog(Hint("#D9B45A"), 0.84) : Diagonal("#302A1C", "#1A1915");
        Set(res, "HeroHostingLine", Hex(day ? "#9CCB95" : "#30552D"));
        Set(res, "HeroFriendLine", Hex(day ? "#93BEDC" : "#264A63"));
        Set(res, "HeroWarnLine", Hex(day ? "#D9BE7A" : "#4D4020"));
        // 0.9.20: by day the "who's hosting" bar is a light blue, to go with the blue buttons.
        Set(res, "HostPillBrush", Hex(day ? "#E8F2FB" : "#132017"));
        Set(res, "HostPillLine", Hex(day ? "#A6CBEC" : "#24392A"));
    }

    /// <summary>
    /// 0.9.20: the primary buttons' colours, set by MCserver itself. WPF-UI's own button brush could keep
    /// an accent from an earlier look after switching to day (white text on a pale green), so the
    /// colour goes straight onto the buttons, and the text on it is whichever of dark or white reads best.
    /// </summary>
    static void ApplyButtons(Application app, ResourceDictionary res, Look l)
    {
        var fill = l.Button ?? (app.TryFindResource("AccentFillColorDefault") is Color c ? c : (Color?)null);
        // 0.9.28: at night the Windows accent is a calmer, deeper shade of itself, with white text on it.
        if (l.Night && fill is { } bright) fill = Calm(bright, l.Window);
        if (fill is not { } f)
        {
            foreach (var k in ButtonKeys) res.Remove(k);
        }
        else
        {
            var text = TextOn(f, l.Text ?? Colors.White);
            // Hover a little deeper (by day) or lighter (at night), pressed a little more.
            var hover = l.Light ? Mix(f, Colors.Black, 0.07) : Mix(f, Colors.White, l.Night ? 0.08 : 0.10);
            var pressed = l.Light ? Mix(f, Colors.Black, 0.14) : Mix(f, Colors.Black, 0.10);
            Set(res, "AccentButtonBackground", f);
            Set(res, "AccentButtonBackgroundPointerOver", hover);
            Set(res, "AccentButtonBackgroundPressed", pressed);
            Set(res, "AccentButtonForeground", text);
            Set(res, "AccentButtonForegroundPointerOver", TextOn(hover, text));
            Set(res, "AccentButtonForegroundPressed", TextOn(pressed, text));
        }

        // A button that can't be pressed yet: by day, a solid light grey with grey text that can still
        // be read (WPF-UI's own is nearly see-through with very faint text). Night keeps WPF-UI's.
        if (l.Light && !l.Fm)
        {
            Set(res, "ButtonBackgroundDisabled", Color.FromRgb(0xE6, 0xE9, 0xED));
            Set(res, "ButtonForegroundDisabled", Color.FromRgb(0x5F, 0x66, 0x72));
        }
        else
        {
            foreach (var k in DisabledKeys) res.Remove(k);
        }
    }

    /// <summary>
    /// 0.9.28: a calmer shade of a bright button colour for the night look: deepened towards the floor,
    /// just enough that white text reads well on it (and still does on the lighter hover).
    /// Colours that are already deep enough stay as they are.
    /// </summary>
    public static Color Calm(Color fill, Color floor)
    {
        var f = fill;
        for (var t = 0.05; Contrast(f, Colors.White) < 5.2 && t <= 0.8; t += 0.05) f = Mix(fill, floor, t);
        return f;
    }

    /// <summary>
    /// Text for a button of this colour: <paramref name="dark"/> when it's dark enough to read on it,
    /// otherwise black or white, whichever stands out more.
    /// </summary>
    public static Color TextOn(Color fill, Color dark)
    {
        if (Luminance(dark) < 0.2 && Contrast(fill, dark) >= 4.5) return dark;
        return Contrast(fill, Colors.Black) >= Contrast(fill, Colors.White) ? Colors.Black : Colors.White;
    }

    /// <summary>WCAG contrast ratio between two colours (1 to 21; 4.5 reads well for normal text).</summary>
    public static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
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
