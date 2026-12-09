using System.Text.Json;
using System.Text.Json.Nodes;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>
/// 0.9.11 routes (GET/POST only, like the rest of /v2):
///   GET  /v2/mods/versions?pack=&amp;mod=      a mod's Modrinth versions for the pack (mod = file name or project id), newest first
///   POST /v2/mods/set-version            { slug, mod, version }  switch it (job; snapshot first, hashes checked, required mods added)
///   GET  /v2/mods/snapshots?pack=          the last 10 changes that can be undone
///   POST /v2/mods/rollback               { slug, id }  undo one (job)
///   POST /v2/mods/disable                { slug, file } turn a mod off (job; undo with rollback)
///   GET  /v2/mods/last-fix?pack=           the last auto-fix after a crash (pack optional: the newest of any pack)
/// Every change bumps the pack's revision, so friends get it the usual way.
/// </summary>
public partial class FmApi
{
    static bool SafeModRef(string? s) => s is { Length: > 0 and <= 200 } && !s.Contains('/') && !s.Contains('\\') && !s.Contains("..");

    async Task<JsonObject> ModVersionsAsync(string? slug, string? mod)
    {
        if (FindPack(slug) is not { Meta: not null } pack) return Fail("No pack with that name.");
        if (!SafeModRef(mod)) return Fail("mod is the mod's file name or Modrinth project id.");
        try
        {
            var (inst, versions) = await Task.Run(() => ModFix.VersionsAsync(pack, mod!));
            return new JsonObject
            {
                ["ok"] = true,
                ["mod"] = new JsonObject
                {
                    ["file"] = inst.Entry.FileName, ["title"] = inst.Entry.Title, ["projectId"] = inst.ProjectId,
                    ["version"] = inst.ShownVersion, ["versionId"] = inst.Version?.Id,
                },
                ["mcVersion"] = pack.Meta.McVersion,
                ["loaders"] = new JsonArray(ModBrowser.LoadersFor(pack).Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
                ["versions"] = new JsonArray(versions.Select(v => (JsonNode)new JsonObject
                {
                    ["id"] = v.Id, ["number"] = v.Short, ["name"] = v.Name, ["versionNumber"] = v.Number, ["type"] = v.Type,
                    ["date"] = v.Published.ToString("o"), ["current"] = v.Id == inst.Version?.Id, ["file"] = v.File?.FileName,
                    ["loaders"] = new JsonArray(v.Loaders.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
                }).ToArray()),
            };
        }
        catch (InvalidOperationException e) { return Fail(e.Message); }
        catch (Exception e) { return Fail($"Modrinth didn't answer ({e.Message})."); }
    }

    JsonObject ModSetVersion(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        string? mod, version;
        try { mod = (string?)b["mod"]; version = (string?)b["version"]; } catch { return Fail("mod and version are text."); }
        if (!SafeModRef(mod)) return Fail("mod is the mod's file name or Modrinth project id.");
        if (version is null || version.Length is 0 or > 32 || !version.All(char.IsAsciiLetterOrDigit)) return Fail("version is a Modrinth version id.");
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first. You can't change a pack's mods while you're hosting it.");
        var file = ModBrowser.ListMods(pack).FirstOrDefault(m => m.FileName.Equals(mod, StringComparison.OrdinalIgnoreCase))?.FileName ?? mod!;
        return Job("Switching the mod's version", () => _vm.SetModVersionAsync(pack, file, version));
    }

    static JsonObject ModSnapshotsOf(string? slug)
    {
        if (FindPack(slug) is not { Meta: not null } pack) return Fail("No pack with that name.");
        return new JsonObject
        {
            ["ok"] = true,
            ["snapshots"] = new JsonArray(ModSnapshots.List(pack.Dir).Select(s => (JsonNode)new JsonObject
            {
                ["id"] = s.Id, ["at"] = s.At.ToString("o"), ["label"] = s.Label, ["kind"] = s.Kind, ["undone"] = s.Undone,
                ["changes"] = new JsonArray(s.Changes.Select(c => (JsonNode)new JsonObject { ["title"] = c.Title, ["from"] = c.From, ["to"] = c.To, ["note"] = c.Note }).ToArray()),
            }).ToArray()),
        };
    }

    JsonObject ModRollback(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        string? id;
        try { id = (string?)b["id"]; } catch { return Fail("id is text."); }
        if (!ModSnapshots.IsSafeId(id)) return Fail("Unknown snapshot.");
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first.");
        return Job("Undoing the mod change", () => _vm.RollbackModSnapshotAsync(pack, id!));
    }

    JsonObject ModDisable(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        string? file;
        try { file = (string?)b["file"]; } catch { return Fail("file is text."); }
        if (!SafeModRef(file) || ModBrowser.ListMods(pack).All(m => !m.FileName.Equals(file, StringComparison.OrdinalIgnoreCase))) return Fail("That mod isn't in the pack.");
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first.");
        return Job("Turning the mod off", () => _vm.TurnOffModAsync(pack, file!));
    }

    static JsonObject LastFixOf(string? slug)
    {
        LastFix? fix;
        if (slug is not null)
        {
            if (FindPack(slug) is not { } pack) return Fail("No pack with that name.");
            fix = ModFix.ReadLastFix(pack.Dir);
        }
        else fix = Packs.ListInstalled().Select(p => ModFix.ReadLastFix(p.Dir)).OfType<LastFix>().OrderByDescending(f => f.At).FirstOrDefault();
        if (fix is null) return new JsonObject { ["ok"] = true, ["fix"] = null };
        var node = JsonSerializer.SerializeToNode(fix, Http.JsonOpts)!.AsObject();
        node.Remove("signature");
        // What FM's buttons do: Undo → POST /v2/mods/rollback { slug, id: snapshot }; Turn off → POST /v2/mods/disable { slug, file }.
        node["canUndo"] = fix.Snapshot is not null && !fix.Undone;
        return new JsonObject { ["ok"] = true, ["fix"] = node };
    }
}
