using System.Text.Json.Nodes;
using MCserver.Core;
using MCserver.UI;

/// <summary>0.9.28 checks: a mod's details window in the Mods tab (photos, description, facts, links, Add).</summary>
static class ModDetailsTests
{
    public static void Run(Action<string, bool> Check)
    {
        // ---------------------------------------------------------------- the description as blocks
        var md = string.Join("\n", new[]
        {
            "[![Discord](https://img.shields.io/discord/1.svg)](https://discord.gg/x) ![banner](https://cdn.modrinth.com/data/AANobbMI/images/a.png)",
            "",
            "# Sodium",
            "",
            "**Sodium** is a *powerful* rendering engine for [Minecraft](https://minecraft.net)",
            "that improves frame rates.",
            "",
            "## Features",
            "- Much __faster__ chunk loading",
            "* Uses `less` memory",
            "1. Works with :sparkles: Iris",
            "",
            "---",
            "",
            "| Version | Loader |",
            "|---------|--------|",
            "| 1.21.1 | Fabric |",
            "",
            "> Quoted line",
            "",
            "```",
            "config=true",
            "```",
            "[ref]: https://example.com",
        });
        var blocks = ModDetails.Blocks(md);
        Check("details: images and badges dropped", blocks.All(b => !b.Text.Contains("http") && !b.Text.Contains("![") && !b.Text.Contains("Discord")));
        Check("details: headings found", blocks.Where(b => b.IsHeading).Select(b => b.Text).SequenceEqual(new[] { "Sodium", "Features" }));
        Check("details: a paragraph's lines joined, marks and links gone",
            blocks.Any(b => b.IsParagraph && b.Text == "Sodium is a powerful rendering engine for Minecraft that improves frame rates."));
        Check("details: list items", blocks.Where(b => b.IsBullet).Select(b => b.Text).SequenceEqual(new[] { "Much faster chunk loading", "Uses less memory", "Works with Iris" }));
        Check("details: table rows as text, rule rows dropped", blocks.Any(b => b.Text == "Version · Loader") && blocks.Any(b => b.Text == "1.21.1 · Fabric")
            && !blocks.Any(b => b.Text.Contains("---")));
        Check("details: quote and code kept as text", blocks.Any(b => b.Text == "Quoted line") && blocks.Any(b => b.Text == "config=true"));
        Check("details: reference lines dropped", !blocks.Any(b => b.Text.Contains("[ref]")));
        Check("details: empty body, no blocks", ModDetails.Blocks(null).Count == 0 && ModDetails.Blocks("  \n ").Count == 0);
        Check("details: snake_case words keep their underscores", ModDetails.Inline("set max_render_distance to 32") == "set max_render_distance to 32");
        Check("details: times keep their colons", ModDetails.Inline("Restarts at 10:30:00 daily") == "Restarts at 10:30:00 daily");

        var html = "<p align=\"center\"><img src=\"https://cdn.modrinth.com/x.png\"></p>\n<h2>About</h2>\n<p>Adds <b>lots</b> of <a href=\"https://modrinth.com\">blocks</a>.</p><ul><li>One</li><li>Two</li></ul>";
        var hb = ModDetails.Blocks(html);
        Check("details: HTML in Modrinth's body made plain", hb.Any(b => b.IsHeading && b.Text == "About") && hb.Any(b => b.IsParagraph && b.Text == "Adds lots of blocks.")
            && hb.Where(b => b.IsBullet).Select(b => b.Text).SequenceEqual(new[] { "One", "Two" }) && hb.All(b => !b.Text.Contains('<')));

        var many = string.Join("\n\n", Enumerable.Range(0, 400).Select(i => "Paragraph " + i));
        Check("details: long bodies capped", ModDetails.Blocks(many).Count == ModDetails.MaxBlocks);
        Check("details: long paragraph cut", ModDetails.Blocks(new string('a', 5000))[0].Text.Length <= ModDetails.MaxBlockLength + 1);

        // ---------------------------------------------------------------- facts, photos and links from the project's answer
        var now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        var reply = new JsonObject
        {
            ["source"] = "modrinth", ["title"] = "Sodium", ["description"] = "Fast", ["body"] = "Hello **there**",
            ["icon"] = "https://cdn.modrinth.com/data/AANobbMI/icon.png", ["author"] = "jellysquid3",
            ["downloads"] = 264_800_000L, ["follows"] = 25_400L, ["updated"] = "2026-12-12T00:00:00Z", ["published"] = "2021-01-03T00:00:00Z",
            ["clientSide"] = "required", ["serverSide"] = "unsupported",
            ["loaders"] = new JsonArray("fabric", "neoforge", "quilt"),
            ["gameVersions"] = new JsonArray("1.20.1", "1.20.4", "1.20.6", "1.21", "1.21.1"),
            ["license"] = new JsonObject { ["id"] = "LicenseRef-Polyform", ["name"] = "Polyform Shield" },
            ["categories"] = new JsonArray("optimization", "game-mechanics"),
            ["gallery"] = new JsonArray(
                new JsonObject { ["url"] = "https://cdn.modrinth.com/data/AANobbMI/images/1.png", ["title"] = "Before", ["description"] = "  Vanilla   chunks " },
                new JsonObject { ["url"] = "https://evil.example.com/2.png", ["title"] = "Bad host" },
                new JsonObject { ["url"] = "https://cdn.modrinth.com/data/AANobbMI/images/3.png" }),
            ["links"] = new JsonObject
            {
                ["page"] = "https://modrinth.com/mod/sodium", ["source"] = "https://github.com/CaffeineMC/sodium", ["issues"] = "http://insecure.example.com",
                ["wiki"] = null, ["discord"] = "https://caffeinemc.net/discord",
            },
            ["fits"] = true,
        };
        var photos = ModDetails.Photos(reply);
        Check("details: photos from safe hosts only, captions tidied", photos.Count == 2 && photos[0].Title == "Before" && photos[0].Caption == "Vanilla chunks" && photos[1].Title is null);
        var links = ModDetails.Links(reply, "modrinth");
        Check("details: links https only, in order", links.Select(l => l.Label).SequenceEqual(new[] { "Modrinth page", "Source code", "Discord" }));
        var facts = ModDetails.Facts(reply, now).ToDictionary(f => f.Label, f => f.Value);
        Check("details: downloads and followers", facts["Downloads"] == "264.8M" && facts["Followers"] == "25.4K");
        Check("details: updated as time ago", facts["Updated"] == "3 days ago");
        Check("details: where it runs", facts["Runs"] == "Players' PCs only (kept off the server)");
        Check("details: loaders by name", facts["Loaders"] == "Fabric, NeoForge, Quilt");
        Check("details: Minecraft versions as a range", facts["Minecraft"] == "1.20.1 to 1.21.1");
        Check("details: license", facts["License"] == "Polyform Shield");
        Check("details: CurseForge says likes", ModDetails.Facts(new JsonObject { ["source"] = "curseforge", ["follows"] = 12L }, now).Any(f => f.Label == "Likes" && f.Value == "12"));
        Check("details: where it runs, other cases", ModDetails.Where("unsupported", "required") == "Server only" && ModDetails.Where("required", "required") == "Server and players' PCs"
            && ModDetails.Where(null, null) is null && ModDetails.Where("optional", "required") == "Server, optional for players");
        Check("details: ago", ModDetails.Ago("2026-12-14T23:30:00Z", now) == "just now" && ModDetails.Ago("2026-12-14T21:00:00Z", now) == "3 hours ago"
            && ModDetails.Ago("2025-12-01T00:00:00Z", now) == "1 year ago" && ModDetails.Ago("nope", now) is null);
        var pack = new InstalledPack("test", "x", true, new PackMeta { Slug = "test", Title = "test", McVersion = "1.21.1", Loader = "neoforge" });
        Check("details: fits line", ModDetails.FitsLine(reply, pack) == "Has a version for test (NeoForge on Minecraft 1.21.1)."
            && ModDetails.FitsLine(new JsonObject { ["fits"] = false }, pack)!.StartsWith("No version for test")
            && ModDetails.FitsLine(new JsonObject(), pack) is null);

        // ---------------------------------------------------------------- the window's view model
        var hit = new ModHitVm
        {
            Hit = new ModHit("AANobbMI", "sodium", "Sodium", "Short", 1_000_000, "https://cdn.modrinth.com/data/AANobbMI/icon.png", "required", "unsupported", new() { "fabric" })
            {
                Url = "https://modrinth.com/mod/sodium", Author = "jelly",
                Gallery = new() { "https://cdn.modrinth.com/a.png", "https://cdn.modrinth.com/b.png", "https://bad.example.com/c.png" },
            },
            Tags = new() { "Optimization" },
        };
        var d = ModDetailsVm.From(hit, hit.Tags);
        Check("details window: opens with the search result's photos and line", d.Photos.Count == 2 && d.Photo == d.Photos[0] && d.Photos[0].Selected
            && d.ByLine == "by jelly · Modrinth" && d.PhotoCount == "1 of 2" && d.HasLinks && d.Facts.Any(f => f.Value == "1M"));
        d.Step(1);
        Check("details window: next photo", d.Photo == d.Photos[1] && !d.Photos[0].Selected && d.Photos[1].Selected && d.PhotoCount == "2 of 2");
        d.Step(1);
        Check("details window: next goes round", d.Photo == d.Photos[0]);
        d.Step(-1);
        Check("details window: previous goes round", d.Photo == d.Photos[1]);
        d.Fill(reply, pack, now);
        Check("details window: filled from the page", d.Title == "Sodium" && d.Summary == "Fast" && d.ByLine == "by jellysquid3 · Modrinth" && d.HasBody
            && d.Body.Single().Text == "Hello there" && d.Photos.Count == 2 && d.Photos[0].Title == "Before" && d.Tags.SequenceEqual(new[] { "Optimization", "Game mechanics" })
            && d.Links.Count == 3 && d.FitsLine.StartsWith("Has a version"));
        Check("details window: Add is the list's own row", ReferenceEquals(d.Hit, hit) && d.Hit.CanAdd);
        hit.Added = true;
        Check("details window: In pack shows once added", !d.Hit.CanAdd && d.Hit.Added);
        var none = ModDetailsVm.From(new ModHitVm { Hit = new ModHit("1", "", "X", "", 5, null, "required", "required", new()) { Source = "curseforge" } }, new List<string>());
        Check("details window: no photos, no links", !none.HasPhotos && none.Photo is null && !none.HasLinks && none.SourceName == "CurseForge" && none.ByLine == "CurseForge");
    }
}
