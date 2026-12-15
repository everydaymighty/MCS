using MCserver.Core;

/// <summary>0.9.24 checks: the Packs page lists the packs we made first, and Popular on Modrinth leaves out packs you have.</summary>
static class PacksPageTests
{
    public static Task RunAsync(Action<string, bool> Check)
    {
        static InstalledPack P(string slug, string title, string? source, string? modrinth = null) =>
            new(slug, "x/" + slug, true, new PackMeta { Slug = slug, Title = title, Source = source, ModrinthProject = modrinth });

        var atm = P("atm10", "All the Mods 10", "server-pack");
        var cobble = P("cobblemon", "Cobblemon Official", "modrinth", "MdwFAVRL");
        var mono = P("mono", "Mono", "created");
        var test = P("test", "aaa test", "created");
        var cf = P("rlcraft", "RLCraft", "curseforge-modpack");
        var broken = new InstalledPack("half", "x/half", false, null);

        var order = Packs.OrderForPage(new[] { atm, cobble, mono, broken, test, cf }).Select(p => p.Slug).ToList();
        Check("packs page: made packs first, by name", order.Take(2).SequenceEqual(new[] { "test", "mono" }));
        Check("packs page: the rest after, by name", order.Skip(2).SequenceEqual(new[] { "atm10", "cobblemon", "half", "rlcraft" }));
        Check("packs page: made means New pack / Make a pack", Packs.IsMade(mono) && !Packs.IsMade(atm) && !Packs.IsMade(broken));
        Check("packs page: nothing installed is fine", Packs.OrderForPage(Array.Empty<InstalledPack>()).Count == 0);

        var popular = new List<SearchHit>
        {
            new("MdwFAVRL", "cobblemon-modpack", "Cobblemon", "", 9_000_000, null),   // have it (same project)
            new("p2", "atm10", "All the Mods 10", "", 8_000_000, null),                // have it (same slug)
            new("p3", "fabulously-optimized", "Fabulously Optimized", "", 7_000_000, null),
            new("p4", "better-mc", "Better MC", "", 6_000_000, null),
            new("p5", "prominence", "Prominence II", "", 5_000_000, null),
        };
        var shown = Packs.PopularNotInstalled(popular, new[] { atm, cobble, mono }, 2).Select(h => h.Id).ToList();
        Check("popular: packs you have are left out", !shown.Contains("MdwFAVRL") && !shown.Contains("p2"));
        Check("popular: most downloaded order kept, cut to the count", shown.SequenceEqual(new[] { "p3", "p4" }));
        Check("popular: all shown when you have none", Packs.PopularNotInstalled(popular, Array.Empty<InstalledPack>(), 10).Count == 5);
        return Task.CompletedTask;
    }
}
