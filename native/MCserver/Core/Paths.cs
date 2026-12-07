namespace MCserver.Core;

/// <summary>
/// Where MCserver keeps its data. Same folder the installed Electron app used
/// (%APPDATA%\MCserver), so packs and worlds carry over between versions.
/// MCSERVER_DATA_DIR / MCSERVER_PACKS_DIR override it (tests use this).
/// </summary>
public static class Paths
{
    public static string Data { get; set; } =
        Environment.GetEnvironmentVariable("MCSERVER_DATA_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCserver");

    static string? _packs = Environment.GetEnvironmentVariable("MCSERVER_PACKS_DIR") is { Length: > 0 } p ? p : null;

    public static string Packs
    {
        get => _packs ?? Path.Combine(Data, "packs");
        set => _packs = value;
    }

    public static string Java => Path.Combine(Data, "java");
    public static string Skins => Path.Combine(Data, "skins");
    public static string SettingsFile => Path.Combine(Data, "settings.json");

    public static void Ensure()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Packs);
    }
}
