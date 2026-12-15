using System.IO;
using System.Text.Json.Nodes;
using MCserver.Core;

/// <summary>0.9.21 checks: friend profiles, badges, favorite and curated mods.</summary>
static class ProfileTests
{
    public static async Task RunAsync(Action<string, bool> Check, string tmp)
    {
        var s = new Settings();

        // ---------------------------------------------------------------- badges I give
        Check("badge: Co-creator given to LogsPC", Profiles.Give(s, "LogsPC", "Co-creator") is null
            && Profiles.GivenTo(s, "logspc").Single().Label == "Co-creator" && Profiles.GivenTo(s, "LOGSPC").Single().Color == "#2F8CFF");
        Check("badge: preset matched whatever the case", Profiles.Give(s, "LogsPC", "creator CO") is null && Profiles.GivenTo(s, "LogsPC").Count == 1);
        Check("badge: own badge", Profiles.Give(s, "LogsPC", "  Map   maker ") is null && Profiles.GivenTo(s, "LogsPC")[1].Label == "Map maker"
            && Profiles.GivenTo(s, "LogsPC")[1].Color == Profiles.DefaultColor);
        Check("badge: empty refused", Profiles.Give(s, "LogsPC", "   ") is not null && Profiles.Give(s, "", "OG") is not null);
        Check("badge: long label cut to 24", Profiles.CleanLabel(new string('x', 40))!.Length == Profiles.MaxLabel && Profiles.CleanLabel("a\nb\tc") == "abc");
        for (var i = 0; i < 20; i++) Profiles.Give(s, "LogsPC", "Badge " + i);
        Check("badge: at most 12 per friend", Profiles.GivenTo(s, "LogsPC").Count == Profiles.MaxBadgesPerFriend
            && Profiles.Give(s, "LogsPC", "One more") is { } why && why.Contains("12"));
        Check("badge: taken off", Profiles.Take(s, "logspc", "MAP MAKER") && !Profiles.GivenTo(s, "LogsPC").Any(b => b.Label == "Map maker")
            && !Profiles.Take(s, "LogsPC", "Map maker"));
        foreach (var b in Profiles.GivenTo(s, "LogsPC").ToList()) if (b.Label != "Co-creator") Profiles.Take(s, "LogsPC", b.Label);
        Check("badge: only Co-creator left", Profiles.GivenTo(s, "LogsPC").Select(b => b.Label).SequenceEqual(new[] { "Co-creator" }));
        Profiles.Take(s, "LogsPC", "Co-creator");
        Check("badge: friend with none leaves no entry", !s.FriendBadges.ContainsKey("logspc"));
        Profiles.Give(s, "LogsPC", "Co-creator");

        // ---------------------------------------------------------------- 0.9.23: MCserver's own badges, shown next to names
        Check("official: LogsPC is Co-creator for everyone", Profiles.OfficialFor("LogsPC").Single() is { Label: "Co-creator", From: "MCserver" }
            && Profiles.OfficialFor(" logspc ").Any() && !Profiles.OfficialFor("ELE").Any() && !Profiles.OfficialFor(null).Any());
        Check("official: same badge whatever it's called", Profiles.Canon("Creator co") == Profiles.Canon("co-CREATOR") && Profiles.Canon("OG") != Profiles.Canon("Co-creator"));
        var fresh = new Settings();
        Check("official: on LogsPC's name with no badge given", Profiles.ShownFor(fresh, "LogsPC", null, "bol-pc").Select(x => x.badge.Label).SequenceEqual(new[] { "Co-creator" })
            && Profiles.ShownFor(fresh, "ELE", null, "bol-pc").Count == 0);
        Profiles.Give(fresh, "LogsPC", "Creator co");
        Profiles.Give(fresh, "LogsPC", "Modder");
        var shown = Profiles.ShownFor(fresh, "LogsPC", new FriendProfile { Badges = new() { new Badge { Label = "OG", FromPc = "ele" }, new Badge { Label = "Modder", FromPc = "bol-pc" } } }, "Bol-PC");
        Check("official: once, then mine, then others'", shown.Select(x => x.badge.Label).SequenceEqual(new[] { "Co-creator", "Modder", "OG" })
            && !shown[0].mine && shown[1].mine && !shown[2].mine);
        Check("official: on my own name when I'm LogsPC", Profiles.MineShown(new Settings(), "LogsPC").Single().Label == "Co-creator"
            && Profiles.MineShown(new Settings(), "Bol-PC").Count == 0);

        // ---------------------------------------------------------------- 0.9.24: badges that stand out
        var cocreator = Profiles.ShownFor(new Settings(), "LogsPC", null, "Bol-PC").Single().badge;
        Check("look: Co-creator is MCserver's own badge", Profiles.IsOfficial(cocreator)
            && !Profiles.IsOfficial(new Badge { Label = "Co-creator", Color = "#2F8CFF", From = "MCserver" }));
        var blueVm = MCserver.UI.BadgeVm.From(cocreator, false);
        Check("look: Co-creator glows blue with white text", blueVm.Official && blueVm.GlowOpacity > 0.9 && blueVm.GlowSize >= 16
            && blueVm.Glow is { R: < 0x60, B: > 0xE0 }
            && blueVm.Fore is System.Windows.Media.SolidColorBrush { Color: { R: 255, G: 255, B: 255 } } && blueVm.Back is System.Windows.Media.LinearGradientBrush);
        var dark = MCserver.UI.BadgeVm.From(new Badge { Label = "Builder", Color = "#2B4C9A" }, true);
        Check("look: dark badge gets white text, filled not faint", !dark.Official
            && dark.Fore is System.Windows.Media.SolidColorBrush { Color: { R: 255, G: 255, B: 255 } }
            && dark.Back is System.Windows.Media.LinearGradientBrush g && g.GradientStops.All(x => x.Color.A == 0xFF));

        // ---------------------------------------------------------------- my picks
        var sodium = new ProfileMod { Title = "Sodium", ProjectId = "AANobbMI", Icon = "https://cdn.modrinth.com/data/AANobbMI/icon.png", Source = "modrinth" };
        Check("pick: favorite added once", Profiles.AddPick(s.FavoriteMods, sodium) is null && Profiles.AddPick(s.FavoriteMods, new ProfileMod { Title = "sodium" }) is null
            && s.FavoriteMods.Count == 1 && s.FavoriteMods[0].Url == "https://modrinth.com/mod/AANobbMI");
        Check("pick: unsafe icon and page dropped", Profiles.CleanMod(new ProfileMod { Title = "X", Icon = "http://evil.example/a.png", Url = "https://evil.example/x" }) is { Icon: null, Url: null });
        Check("pick: curseforge page kept", Profiles.CleanMod(new ProfileMod { Title = "X", Source = "curseforge", ProjectId = "123", Url = "https://www.curseforge.com/minecraft/mc-mods/x" })?.Url == "https://www.curseforge.com/minecraft/mc-mods/x");
        Check("pick: no name refused", Profiles.AddPick(s.CuratedMods, new ProfileMod { Title = "  " }) is not null);
        Profiles.AddPick(s.CuratedMods, new ProfileMod { Title = "Logs Lanterns", ProjectId = "abc123", Source = "modrinth" });
        Check("pick: removed", Profiles.RemovePick(s.FavoriteMods, sodium) && s.FavoriteMods.Count == 0);
        Profiles.AddPick(s.FavoriteMods, sodium);
        Check("names from jar files", Profiles.NameFromFile("sodium-fabric-0.6.0+mc1.21.1.jar") == "Sodium"
            && Profiles.NameFromFile("create-1.21.1-6.0.4.jar") == "Create" && Profiles.NameFromFile("just_enough_items-19.21.jar") == "Just Enough Items"
            && Profiles.NameFromFile("123.jar") == "123");

        // ---------------------------------------------------------------- the PROFILE answer, both ends
        var packs = new List<ProfilePack>
        {
            new() { Slug = "mono", Title = "Mono", McVersion = "1.21.1", Loader = "neoforge", Made = true, ModCount = 2,
                Mods = new() { sodium, new ProfileMod { Title = "Some Jar", Source = "file" } } },
            new() { Slug = "atm10", Title = "All the Mods 10", Loader = "neoforge", ModCount = 1, Mods = new() { sodium } },
        };
        // What friends gave me rides along, with who gave it.
        Profiles.Receive(s, "Ele-PC", "Ele", new[] { new Badge { Label = "Builder", Color = "#6CCB5F" } });
        var answer = Profiles.BuildAnswer(s, packs, "LogsPC");
        var round = Profiles.ParseAnswer(JsonNode.Parse(answer.ToJsonString()));
        Check("profile: answer reads back", round is { } r && r.profile.Packs.Count == 2 && r.profile.Packs[0].Made && !r.profile.Packs[1].Made
            && r.profile.Packs[0].Mods.Count == 2 && r.profile.Favorites.Single().Title == "Sodium" && r.profile.Curated.Single().Title == "Logs Lanterns");
        Check("profile: badges for the asker", round!.Value.forMe.Single().Label == "Co-creator");
        Check("profile: badges friends gave me, with who", round.Value.profile.Badges.Single() is { Label: "Builder", From: "Ele", FromPc: "ele-pc" });
        Check("profile: all mods once", Profiles.AllMods(round.Value.profile).Select(m => m.Title).SequenceEqual(new[] { "Sodium", "Some Jar" }));
        Check("profile: no badges for a stranger", Profiles.BuildAnswer(s, packs, null)["badgesForYou"] is null
            && Profiles.ParseAnswer(Profiles.BuildAnswer(s, packs, "Nobody"))!.Value.forMe.Count == 0);
        Check("profile: older MCserver's ERROR isn't a profile", Profiles.ParseAnswer(JsonNode.Parse("{\"type\":\"ERROR\"}")) is null && Profiles.ParseAnswer(null) is null);
        var nasty = JsonNode.Parse("""
            {"type":"PROFILE_RESP","mcName":"Log","packs":[{"slug":"../evil","title":"x"},{"slug":"ok","title":"Ok","modCount":"lots","mods":[{"t":"A","i":"https://evil.example/i.png","u":"javascript:alert(1)"},{"t":""}]}],
             "badges":[{"label":"","color":"red"},{"label":"Hero","color":"red","icon":"long icon"}],"badgesForYou":"no"}
            """);
        var np = Profiles.ParseAnswer(nasty)!.Value;
        Check("profile: bad parts dropped", np.profile.Packs.Single().Slug == "ok" && np.profile.Packs[0].Mods.Single() is { Title: "A", Icon: null, Url: null }
            && np.profile.Badges.Single() is { Label: "Hero", Color: Profiles.DefaultColor, Icon: Profiles.DefaultIcon } && np.forMe.Count == 0);

        // ---------------------------------------------------------------- badges friends gave me
        var me = new Settings();
        Check("received: kept by giver", Profiles.Receive(me, "Bol-PC", "Bol", round.Value.forMe) && Profiles.AllReceived(me).Single() is { Label: "Co-creator", From: "Bol", FromPc: "bol-pc" });
        Check("received: same again changes nothing", !Profiles.Receive(me, "Bol-PC", "Bol", round.Value.forMe));
        Check("received: taken off when the giver takes it off", Profiles.Receive(me, "Bol-PC", "Bol", new List<Badge>()) && Profiles.AllReceived(me).Count == 0 && !me.ReceivedBadges.ContainsKey("bol-pc"));

        // ---------------------------------------------------------------- kept on disk for offline friends
        Profiles.SaveFriend("LogsPC", round.Value.profile);
        Check("profile: kept for when they're offline", Profiles.LoadFriend("logspc") is { } kept && kept.Packs.Count == 2 && kept.Badges.Single().Label == "Builder");
        Check("profile: odd PC names stay in the friends folder", Profiles.LoadFriend("../../x") is null && Profiles.LoadFriend("unknown") is null);
        var json = System.Text.Json.JsonSerializer.Serialize(s, Http.JsonOpts);
        var back = System.Text.Json.JsonSerializer.Deserialize<Settings>(json, Http.JsonOpts)!;
        Check("settings: badges and picks saved", back.FriendBadges["logspc"].Single().Label == "Co-creator" && back.FavoriteMods.Single().ProjectId == "AANobbMI"
            && back.ReceivedBadges["ele-pc"].Single().From == "Ele");

        // ---------------------------------------------------------------- my packs' mods, named once
        var pd = Path.Combine(Paths.Packs, "profile-pack");
        Directory.CreateDirectory(Path.Combine(pd, "mods"));
        File.WriteAllText(Path.Combine(pd, "mods", "sodium-fabric-0.6.0+mc1.21.1.jar"), "x");
        File.WriteAllText(Path.Combine(pd, "mods", "mystery_mod-2.jar"), "y");
        Packs.WriteMeta(pd, new PackMeta { Slug = "profile-pack", Title = "Profile Pack", McVersion = "1.21.1", Loader = "fabric", Source = "created", InstalledAt = "2026-12-12T00:00:00Z" });
        var pack = Packs.ListInstalled().First(p => p.Slug == "profile-pack");
        var names = new PackModNames();
        var described = 0;
        names.Describe = (p, mods) =>
        {
            described++;
            foreach (var m in mods.Where(m => m.FileName.StartsWith("sodium"))) { m.ProjectId = "AANobbMI"; m.Title = "Sodium"; m.Icon = "https://cdn.modrinth.com/data/AANobbMI/icon.png"; }
            return Task.CompletedTask;
        };
        var first = names.ModsOf(pack);
        Check("pack mods: named from files right away", first.Select(m => m.Title).OrderBy(t => t).SequenceEqual(new[] { "Mystery Mod", "Sodium" }));
        var named = await names.ModsOfAsync(pack);
        Check("pack mods: named from Modrinth", named.First(m => m.Title == "Sodium") is { ProjectId: "AANobbMI", Source: "modrinth" } && named.First(m => m.Title == "Mystery Mod").Source == "file");
        names.ModsOf(pack);
        Check("pack mods: Modrinth asked once per change", described == 1);
        Check("pack mods: kept on disk", new PackModNames().ModsOf(pack).Any(m => m.ProjectId == "AANobbMI"));
        File.WriteAllText(Path.Combine(pd, "mods", "create-1.21.1-6.0.4.jar"), "z");
        await names.ModsOfAsync(pack);
        Check("pack mods: a new mod asks again", described == 2 && names.ModsOf(pack).Any(m => m.Title == "Create"));

        // ---------------------------------------------------------------- PROFILE over the coordination port
        static bool PortFree(int port) { try { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.IPv6Any, port); l.Server.DualMode = true; l.Start(); l.Stop(); return true; } catch { return false; } }
        if (!PortFree(Handoff.CoordPort)) { Console.WriteLine($"SKIP profile over loopback: port {Handoff.CoordPort} is in use (MCserver running?)"); return; }
        var h = new Handoff();
        string? asker = null;
        h.ProfileProvider = ip => { asker = ip; return Task.FromResult(Profiles.BuildAnswer(s, packs, "LogsPC")); };
        h.Start();
        try
        {
            var live = Profiles.ParseAnswer(await h.AskProfileAsync("127.0.0.1"));
            Check("PROFILE: answered over the network", live is { } l && l.profile.Packs.Count == 2 && l.forMe.Single().Label == "Co-creator" && asker == "127.0.0.1");
            var old = new Handoff();
            Check("PROFILE: an app without it says ERROR", old.ProfileProvider is null);
        }
        finally { h.Stop(); }
    }
}
