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
    /// <summary>0.9.12: MCserver's own look: "night" (dark), "day" (light) or "auto" (day from 7 AM to 7 PM).</summary>
    public string Look { get; set; } = "night";
    /// <summary>0.9.13: side panel widths (null = the default) and whether each is folded away.</summary>
    public double? LeftPanelWidth { get; set; }
    public double? RightPanelWidth { get; set; }
    public bool LeftFolded { get; set; }
    public bool RightFolded { get; set; }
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
    /// <summary>Who each pack is shared with, by slug. A pack not listed is shared with everyone on my network.</summary>
    public Dictionary<string, PackShare> PackShares { get; set; } = new();
    /// <summary>Steam-style pop-ups when a friend starts playing, starts hosting, or joins my server.</summary>
    public bool NotifyFriends { get; set; } = true;
    /// <summary>0.9.16: back the world up every 30 minutes while hosting (with players on since the last one).</summary>
    public bool AutoBackup { get; set; } = true;
    /// <summary>0.9.16: the version whose "what's new" was last shown.</summary>
    public string? LastSeenVersion { get; set; }
    /// <summary>0.9.21: my favorite mods and the mods I curate (like ones I made), shown on my profile to friends.</summary>
    public List<ProfileMod> FavoriteMods { get; set; } = new();
    public List<ProfileMod> CuratedMods { get; set; } = new();
    /// <summary>0.9.21: badges I gave friends, by their PC's Tailscale name (lowercase).</summary>
    public Dictionary<string, List<Badge>> FriendBadges { get; set; } = new();
    /// <summary>0.9.21: badges friends gave me, by the giver's PC name (lowercase), as their MCserver reported them.</summary>
    public Dictionary<string, List<Badge>> ReceivedBadges { get; set; } = new();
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


