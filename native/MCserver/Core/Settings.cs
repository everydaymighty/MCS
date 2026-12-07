using System.Text.Json;

namespace MCserver.Core;

public class Settings
{
    public string? MinecraftName { get; set; }
    public bool SeenWelcome { get; set; }
    public string? LastPack { get; set; }
    /// <summary>Server memory in GB; null = what the pack asks for (or 4 GB).</summary>
    public int? MemoryGb { get; set; }
    /// <summary>Pull newer copies of shared packs from friends automatically.</summary>
    public bool AutoUpdatePacks { get; set; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public int? MemoryMb => MemoryGb is int g && g > 0 ? g * 1024 : null;

    public static Settings Load()
    {
        try
        {
            if (File.Exists(Paths.SettingsFile))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(Paths.SettingsFile), Http.JsonOpts) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(Paths.SettingsFile, JsonSerializer.Serialize(this, Http.JsonOpts));
        }
        catch { }
    }
}


