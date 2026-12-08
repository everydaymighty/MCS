using System.Text.Json;

namespace MCserver.Core;

public class FmTheme
{
    public string? Name { get; set; }
    public string? Bg { get; set; }
    public string? Text { get; set; }
    public string? Accent { get; set; }
    public string? Good { get; set; }
    public string? Bad { get; set; }
    public string? Warn { get; set; }
    public double? Corners { get; set; }
}

public class Settings
{
    public string? MinecraftName { get; set; }
    public bool SeenWelcome { get; set; }
    public string? LastPack { get; set; }
    /// <summary>Server memory in GB; null = what the pack asks for (or 4 GB).</summary>
    public int? MemoryGb { get; set; }
    /// <summary>Pull newer copies of shared packs from friends automatically.</summary>
    public bool AutoUpdatePacks { get; set; } = true;
    /// <summary>The look FM (Praeco) last sent; MCserver's window matches it when MatchFm is on.</summary>
    public FmTheme? FmTheme { get; set; }
    public bool MatchFm { get; set; } = true;
    /// <summary>When I stop hosting (or close MCserver) while friends are playing, pass the host to the best friend's PC.</summary>
    public bool AutoPassHost { get; set; } = true;
    /// <summary>Tailscale API key for making invites, encrypted for this Windows user (see TailscaleInvites).</summary>
    public string? TailscaleKey { get; set; }
    /// <summary>Friends added by hand (a Tailscale IP or name), for PCs that don't show up by themselves, like a shared machine.</summary>
    public List<string> ManualFriends { get; set; } = new();
    /// <summary>Approve friends waiting on Tailscale by themselves (needs the owner's key).</summary>
    public bool AutoApproveFriends { get; set; } = true;
    /// <summary>Join codes already used or made here (short hashes, never the codes), so the clipboard prompt asks once.</summary>
    public List<string> SeenJoinCodes { get; set; } = new();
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


