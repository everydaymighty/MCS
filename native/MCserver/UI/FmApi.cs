using System.Text.Json.Nodes;
using System.Windows;
using MCserver.Core;
using Microsoft.Win32;

namespace MCserver.UI;

/// <summary>
/// LocalLink v2: the API FM (Praeco's app) uses to show MCserver inside its own Minecraft app.
/// Every action in MCserver's window is here, and runs through the same view model, so the
/// window and FM always agree. Long jobs answer at once with a job id and report through
/// /v2/status "busy". Only reachable from this PC (see LocalLink for the safety checks).
/// </summary>
public partial class FmApi
{
    /// <summary>Started with --fm: hidden in the tray, closing the window hides it.</summary>
    public static bool FmMode { get; set; }

    public static readonly TimeSpan PresentFor = TimeSpan.FromMinutes(2);
    const int LogKeep = 2000;

    readonly MainViewModel _vm;
    readonly Action<string?> _showWindow;
    readonly Action _quit;
    readonly Action _themeChanged;

    DateTimeOffset _lastHello = DateTimeOffset.MinValue;
    string? _fmVersion;
    int _jobSeq;
    string? _job;
    string? _jobWhat;
    (string? job, string message, DateTimeOffset at)? _lastError;
    readonly List<(long n, string text)> _log = new();
    long _logN;
    readonly Dictionary<string, SearchHit> _packHits = new();
    readonly Dictionary<string, (string key, JsonArray mods)> _modsCache = new();

    public FmApi(MainViewModel vm, Action<string?> showWindow, Action quit, Action themeChanged)
    {
        _vm = vm;
        _showWindow = showWindow;
        _quit = quit;
        _themeChanged = themeChanged;
        vm.Toast += (title, body, kind) =>
        {
            if (kind == "bad") _lastError = (_job, body.Length > 0 ? $"{title}. {body}" : title, DateTimeOffset.UtcNow);
        };
        vm.Core.Server.LogLine += line =>
        {
            lock (_log)
            {
                _log.Add((++_logN, line));
                if (_log.Count > LogKeep) _log.RemoveRange(0, _log.Count - LogKeep);
            }
        };
    }

    public bool FmPresent => DateTimeOffset.UtcNow - _lastHello < PresentFor;

    // ------------------------------------------------------------------ dispatch

    /// <summary>Called by LocalLink from a pool thread; everything runs on the UI thread.</summary>
    public Task<(int, JsonObject)> HandleAsync(string method, string path, Dictionary<string, string> query, JsonObject body) =>
        Application.Current.Dispatcher.InvokeAsync(() => RouteAsync(method, path, query, body)).Task.Unwrap();

    async Task<(int, JsonObject)> RouteAsync(string method, string path, Dictionary<string, string> q, JsonObject b)
    {
        if (method == "GET")
        {
            return path switch
            {
                "/v2/status" => (200, Status()),
                "/v2/packs" => (200, await PacksAsync()),
                "/v2/packs/new/options" => (200, await PackCreator.OptionsAsync(q.GetValueOrDefault("mc"), q.GetValueOrDefault("loader"))),
                "/v2/mods" => (200, await ModsAsync(q.GetValueOrDefault("pack"))),
                "/v2/versions" => (200, await VersionsAsync(q.GetValueOrDefault("pack"))),
                "/v2/launchers" => (200, await LaunchersAsync(q.GetValueOrDefault("pack"))),
                "/v2/skin" => (200, _vm.SkinPng is { } png
                    ? new JsonObject { ["ok"] = true, ["png"] = "data:image/png;base64," + Convert.ToBase64String(png), ["slim"] = _vm.SkinSlim, ["name"] = _vm.Core.Settings.MinecraftName }
                    : Fail("No skin loaded yet.")),
                "/v2/history" => (200, HistoryOf(q.GetValueOrDefault("pack"))),
                "/v2/log" => (200, Log(long.TryParse(q.GetValueOrDefault("after"), out var a) ? a : 0)),
                "/v2/waypoints" => (200, await _vm.Core.WaypointsAsync(q.GetValueOrDefault("pack"), "list")),
                "/v2/shaders" => (200, await ShadersAsync(q.GetValueOrDefault("pack"))),
                "/v2/mods/versions" => (200, await ModVersionsAsync(q.GetValueOrDefault("pack"), q.GetValueOrDefault("mod"))),
                "/v2/mods/snapshots" => (200, ModSnapshotsOf(q.GetValueOrDefault("pack"))),
                "/v2/mods/last-fix" => (200, LastFixOf(q.GetValueOrDefault("pack"))),
                _ => (404, Fail("not found")),
            };
        }
        if (method != "POST") return (404, Fail("not found"));
        JsonObject reply = path switch
        {
            "/v2/fm/hello" => Hello(b),
            "/v2/window/show" => ShowWindow(b),
            "/v2/quit" => Quit(),
            "/v2/packs/search" => await PackSearchAsync(b),
            "/v2/packs/install" => PackInstall(b),
            "/v2/packs/import" => PackImport(b),
            "/v2/packs/create" => await PackCreateAsync(b),
            "/v2/packs/update" => PackUpdate(b),
            "/v2/packs/offer" => PackOffer(b),
            "/v2/packs/share" => PackShare(b),
            "/v2/packs/loader" => PackLoader(b),
            "/v2/packs/folder" => WithPack(b, p => Explore(p.Dir)),
            "/v2/mods/search" => await ModSearchAsync(b),
            "/v2/mods/add" => ModAdd(b),
            "/v2/mods/remove" => await ModRemoveAsync(b),
            "/v2/mods/folder" => WithPack(b, p => Explore(Path.Combine(p.Dir, "mods"))),
            "/v2/mods/set-version" => ModSetVersion(b),
            "/v2/mods/rollback" => ModRollback(b),
            "/v2/mods/disable" => ModDisable(b),
            "/v2/project" => await ProjectAsync(b),
            "/v2/shaders/search" => await ShaderSearchAsync(b),
            "/v2/shaders/add" => ShaderAdd(b),
            "/v2/shaders/remove" => await ShaderRemoveAsync(b),
            "/v2/shaders/folder" => WithPack(b, p => Explore(Shaders.DirOf(p))),
            "/v2/host/start" => HostStart(b),
            "/v2/host/stop" => Job("Stopping the server", () => _vm.StopHostingCommand.ExecuteAsync(null)),
            "/v2/handoff" => await HandOffAsync(b),
            "/v2/invite" => await InviteAsync(b),
            "/v2/invite/dismiss" => V1(_vm.Core.Link?.Dismiss(b)),
            "/v2/play" => Play(b),
            "/v2/backups/make" => BackupMake(b),
            "/v2/backups/restore" => HistoryRestore(b, world: true),
            "/v2/snapshots/restore" => HistoryRestore(b, world: false),
            "/v2/launchers/create" => LauncherCreate(b),
            "/v2/launchers/sync" => LauncherSync(b),
            "/v2/launchers/refresh" => Do(() => _vm.RefreshLaunchers()),
            "/v2/launchers/folder" => LauncherFolder(b),
            "/v2/log/send" => LogSend(b),
            "/v2/settings" => SaveSettings(b),
            "/v2/name/detect" => new JsonObject { ["ok"] = true, ["mcName"] = MinecraftClient.DetectLauncherName() },
            "/v2/friends/add" => FriendsAdd(),
            "/v2/friends/key" => FriendsKey(b),
            "/v2/friends/invite" => await FriendsInviteAsync(b),
            "/v2/friends/join" => await FriendsJoinAsync(b),
            "/v2/friends/keypage" => Do(() => Deps.OpenUrl(TailscaleInvites.KeysPage)),
            "/v2/tailscale/get" => Job("Getting Tailscale", () => _vm.GetTailscaleCommand.ExecuteAsync(null)),
            "/v2/tailscale/fix" => Enum.TryParse<TsFix>((string?)b["fix"], true, out var tf) && tf != TsFix.None
                ? Job("Fixing Tailscale", () => _vm.FixTailscaleRowCommand.ExecuteAsync(new TsRowVm(new TsRow("", false, tf, ""))))
                : Fail("fix is one of Install, StartService, StartApp, SignIn, Connect, SwitchNetwork, Retry."),
            "/v2/tailscale/admin" => Do(() => Deps.OpenUrl("https://login.tailscale.com/admin/machines")),
            "/v2/update/check" => await UpdateCheckAsync(),
            "/v2/update/apply" => UpdateApply(),
            "/v2/data/folder" => Do(() => Explore(Paths.Data)),
            "/v2/waypoints/add" => await _vm.Core.WaypointsAsync((string?)b["pack"], "add", waypoint: b),
            "/v2/waypoints/remove" => await _vm.Core.WaypointsAsync((string?)b["pack"], "remove", id: (string?)b["id"]),
            "/v2/map/open" => MapOpen(),
            "/v2/map/firewall" => await MapFirewallAsync(),
            "/v2/skin/edit" => SkinEdit(),
            _ => null!,
        };
        return reply is null ? (404, Fail("not found")) : (200, reply);
    }

    static JsonObject Ok() => new() { ["ok"] = true };
    static JsonObject Fail(string error) => new() { ["ok"] = false, ["error"] = error };
    static JsonObject Do(Action a) { a(); return Ok(); }

    /// <summary>v1 answers say "message"; v2 says "error" when not ok.</summary>
    static JsonObject V1(JsonObject? r)
    {
        if (r is null) return Fail("The game link isn't running.");
        if ((bool?)r["ok"] != true) r["error"] = (string?)r["message"] ?? "Didn't work.";
        return r;
    }

    static void Explore(string dir)
    {
        try { Directory.CreateDirectory(dir); System.Diagnostics.Process.Start("explorer.exe", dir); } catch { }
    }

    // ------------------------------------------------------------------ jobs

    /// <summary>Start a long action and answer at once; status.busy follows it.</summary>
    JsonObject Job(string what, Func<Task> work)
    {
        if (_job is not null) return Fail($"Busy: {_jobWhat}. Wait for it to finish.");
        var id = "j" + ++_jobSeq;
        _job = id; _jobWhat = what;
        _lastError = null;
        Task task;
        try { task = work(); }
        catch (Exception e) { _job = null; return Fail(e.Message); }
        _ = task.ContinueWith(t => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (t.Exception is { } ex) _lastError = (id, ex.InnerException?.Message ?? ex.Message, DateTimeOffset.UtcNow);
            if (_job == id) { _job = null; _jobWhat = null; }
        }));
        return new JsonObject { ["ok"] = true, ["job"] = id };
    }

    // ------------------------------------------------------------------ lookups

    static InstalledPack? FindPack(string? slug) =>
        SafePath.IsSafeSlug(slug) ? Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug) : null;

    PackVm? PackVmOf(string? slug) => _vm.Packs.FirstOrDefault(p => p.Pack.Slug == slug);

    static JsonObject WithPack(JsonObject b, Action<InstalledPack> act)
    {
        if (FindPack((string?)b["slug"]) is not { } p) return Fail("No pack with that name.");
        act(p);
        return Ok();
    }

    // ------------------------------------------------------------------ status

    JsonObject Status()
    {
        var core = _vm.Core;
        var s = core.Link?.BuildStatus() ?? new JsonObject { ["app"] = "MCserver", ["version"] = AppInfo.Version };
        s["api"] = 2;
        // 0.9.9: what this MCserver can do beyond api 2, so FM shows only what works.
        // 0.9.10 adds "skins": the skin editor (POST /v2/skin/edit) and friends' custom skins (GET /v2/skins).
        s["features"] = new JsonArray("packbrowse", "project", "shaders", "skins");
        var hostingHere = core.Handoff.LocalHost is not null;
        var someone = hostingHere || core.Handoff.RemoteHost is not null;
        if (s["friends"] is JsonArray fr)
            foreach (var node in fr.OfType<JsonObject>())
            {
                var f = core.Friends.FirstOrDefault(x => x.Ip is not null && x.Ip == (string?)node["ip"]);
                var reachable = f is { Online: true, HasApp: true };
                node["canHandOff"] = hostingHere && reachable && f!.Kind != ActivityKind.Hosting;
                node["canInvite"] = someone && reachable && !f!.IsHost;
                // What they're on right now (hosting it or playing on a server), or null.
                var playingTitle = f is { Online: true, PlayingSlug: { } ps0 } ? core.PackTitleFrom(ps0, f.Ip) : null;
                node["playing"] = f is { Online: true, PlayingSlug: { } ps }
                    ? new JsonObject
                    {
                        ["packSlug"] = ps,
                        ["packTitle"] = playingTitle,
                        ["hostIp"] = f.PlayingHostIp,
                        ["hosting"] = f.Kind == ActivityKind.Hosting,
                    }
                    : null;
                // 0.9.8, for FM's online list and pop-ups: appOpen is "has MCserver open" (online alone is Tailscale),
                // presence is one short line ("Playing in Mono", "In Minecraft", "In MCserver", "Offline").
                var appOpen = f is { Online: true, HasApp: true };
                node["appOpen"] = appOpen;
                node["presence"] = AppCore.PresenceLine(appOpen, playingTitle, f?.Kind == ActivityKind.InGame);
            }

        // Me, the same way, so FM can say what I'm on.
        if (s["me"] is JsonObject me)
        {
            var mine = core.MyPlaying;
            var myTitle = mine is null ? null : core.PackTitleFrom(mine.PackSlug, mine.HostIp);
            me["playing"] = mine is null ? null : new JsonObject
            {
                ["packSlug"] = mine.PackSlug, ["packTitle"] = myTitle, ["hostIp"] = mine.HostIp, ["hosting"] = hostingHere,
            };
            me["presence"] = AppCore.PresenceLine(true, myTitle, core.GameTitle is not null);
        }

        var ts = core.Tailscale;
        var players = core.Server.Running ? core.Server.Players.ToList() : core.HostPlayers.ToList();
        s["server"] = new JsonObject
        {
            ["running"] = core.Server.Running,
            ["ready"] = core.Server.Ready,
            ["pill"] = !core.Server.Running ? "Not running"
                : !core.Server.Ready ? "Starting…"
                : $"Hosting {core.Server.CurrentTitle ?? core.Server.CurrentSlug}" + (players.Count > 0 ? $" · {players.Count} {(players.Count == 1 ? "player" : "players")}" : ""),
            ["memoryGb"] = core.Settings.MemoryGb,
            ["address"] = hostingHere ? $"{ts.Ip ?? "localhost"}:25565" : core.Handoff.RemoteHost is { } rh ? $"{rh.Ip}:25565" : null,
            ["players"] = new JsonArray(players.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
        };
        s["tailscale"] = new JsonObject
        {
            ["installed"] = ts.Installed || Core.Tailscale.IsInstalledOnDisk(), ["online"] = ts.LoggedIn, ["ip"] = ts.Ip,
            // "install", "signin", "connect" or null: what /v2/tailscale/get does now. And what Tailscale said when it isn't connected.
            ["step"] = Core.Tailscale.NextStep(ts, ts.Installed || Core.Tailscale.IsInstalledOnDisk()) switch
            {
                TailscaleStep.Install => "install", TailscaleStep.SignIn => "signin", TailscaleStep.Connect => "connect", _ => null,
            },
            ["problem"] = ts.Problem,
            // The same check as Add a friend: what's true and what's missing, each with its fix (POST /v2/tailscale/fix {fix}).
            ["checks"] = new JsonArray(Core.Tailscale.Checklist(core.TailscaleFacts ?? new TsFacts(ts.Installed, null, ts.LoggedIn, ts), Core.Tailscale.LooksLikeOwner(ts),
                    core.Polled && ts.LoggedIn ? core.Friends.Count(f => f.Online) : -1, core.Polled && ts.LoggedIn ? core.Friends.Count(f => f.Online && f.HasApp) : -1, core.Polled && ts.LoggedIn ? core.Friends.Count : -1)
                .Select(r => (JsonNode)new JsonObject { ["text"] = r.Text, ["ok"] = r.Ok, ["fix"] = r.Fix == TsFix.None ? null : r.Fix.ToString(), ["fixLabel"] = r.FixLabel }).ToArray()),
        };
        s["canHost"] = ts.LoggedIn && !someone && !core.Server.Running && _vm.Packs.Any(p => p.Ready);
        s["canPlay"] = _vm.CanPlay;
        s["someoneHosting"] = someone;
        s["hostLine"] = _vm.HostLine;
        s["busy"] = _job is not null || _vm.ShowProgress
            ? new JsonObject
            {
                ["job"] = _job,
                ["what"] = _vm.ShowProgress && _vm.ProgressText.Length > 0 ? _vm.ProgressText : _jobWhat,
                ["progress"] = _vm.ShowProgress && !_vm.ProgressIndeterminate ? Math.Round(_vm.ProgressValue / 100.0, 3) : null,
            }
            : null;
        if (_lastError is { } le && DateTimeOffset.UtcNow - le.at > TimeSpan.FromSeconds(60)) _lastError = null;
        s["lastError"] = _lastError is { } e ? new JsonObject { ["job"] = e.job, ["message"] = e.message } : null;
        s["update"] = _vm.UpdateOffer is { } o
            ? new JsonObject { ["ready"] = true, ["newer"] = o.Version, ["message"] = $"A newer MCserver is on {o.From}'s PC." }
            : _vm.OnlineOffer is { } oo ? new JsonObject { ["ready"] = true, ["newer"] = oo.Version, ["message"] = $"MCserver {oo.Version} is out." }
            : null;
        s["settings"] = new JsonObject
        {
            ["mcName"] = core.Settings.MinecraftName,
            ["memoryGb"] = core.Settings.MemoryGb,
            ["matchFm"] = core.Settings.MatchFm,
            ["autoUpdatePacks"] = core.Settings.AutoUpdatePacks,
            ["autoPassHost"] = core.Settings.AutoPassHost,
            ["notifyFriends"] = core.Settings.NotifyFriends,
            ["hasInviteKey"] = _vm.HasInviteKey,
        };
        s["nextHost"] = _vm.PickNextHost() is { } nh ? new JsonObject { ["name"] = nh.McName ?? nh.Name, ["ip"] = nh.Ip } : null;
        s["fm"] = new JsonObject { ["present"] = FmPresent, ["mode"] = FmMode };
        s["ok"] = true;
        return s;
    }

    // ------------------------------------------------------------------ packs

    async Task<JsonObject> PacksAsync()
    {
        var core = _vm.Core;
        var people = Packs.ListInstalled().ToDictionary(p => p.Slug, p => _vm.PackPeople(p.Slug));
        var shares = Packs.ListInstalled().ToDictionary(p => p.Slug, p => core.ShareOf(p.Slug));
        var installed = await Task.Run(() => Packs.ListInstalled().Select(p =>
        {
            var m = p.Meta;
            int? mods = null;
            try { mods = ModBrowser.ListMods(p).Count; } catch { }
            string? launcher = null;
            try { launcher = Launchers.LinkedTo(p.Slug).Select(i => Launchers.DisplayName(i.Launcher)).FirstOrDefault(); } catch { }
            return (JsonNode)new JsonObject
            {
                ["slug"] = p.Slug, ["title"] = p.Title, ["mcVersion"] = m?.McVersion, ["loader"] = m?.Loader,
                ["loaderName"] = Launchers.LoaderName(m?.Loader), ["loaderVersion"] = m?.LoaderVersion,
                ["version"] = m?.VersionNumber, ["ready"] = p.Ready, ["mods"] = mods, ["icon"] = PackCreator.IconDataUrl(p.Dir),
                ["canUpdate"] = m?.ModrinthProject is not null, ["launcher"] = launcher,
                ["running"] = core.Server.CurrentSlug == p.Slug,
                // Who has it (Minecraft heads), and who is on it right now.
                ["people"] = new JsonArray((people.GetValueOrDefault(p.Slug) ?? new()).Select(x => (JsonNode)new JsonObject
                {
                    ["name"] = x.Name, ["mcName"] = x.McName, ["head"] = x.HeadUrl, ["live"] = x.Live, ["playing"] = x.Live, ["you"] = x.IsMe, ["tip"] = x.Tip,
                }).ToArray()),
                // "everyone", or the friends it's shared with.
                ["sharedWith"] = shares[p.Slug] is { Everyone: false } sh
                    ? new JsonArray(sh.With.Select(w => (JsonNode)new JsonObject { ["name"] = w.Name, ["ip"] = w.Ip }).ToArray())
                    : JsonValue.Create("everyone"),
            };
        }).ToArray());
        return new JsonObject
        {
            ["ok"] = true,
            ["installed"] = new JsonArray(installed),
            ["offers"] = new JsonArray(core.PackOffers.Select(o => (JsonNode)new JsonObject
            {
                ["slug"] = o.Slug, ["title"] = o.Title, ["mcVersion"] = o.McVersion, ["loader"] = o.Loader,
                ["fromName"] = o.FromName, ["fromIp"] = o.FromIp, ["isUpdate"] = o.IsUpdate,
                ["busy"] = core.IsFetching(o.Slug),
            }).ToArray()),
            ["selected"] = _vm.SelectedPack?.Pack.Slug,
        };
    }

    /// <summary>{ slug, everyone: bool, ips: ["100.x.y.z", …] } → who the pack is shared with. Names come from Friends.</summary>
    JsonObject PackShare(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { } p) return Fail("No pack with that name.");
        bool everyone;
        try { everyone = (bool?)b["everyone"] ?? false; } catch { return Fail("everyone is true or false."); }
        var targets = new List<ShareTarget>();
        if (!everyone)
        {
            if (b["ips"] is not JsonArray ips) return Fail("ips is a list of friends' Tailscale addresses.");
            foreach (var n in ips)
            {
                string? ip = null;
                try { ip = (string?)n; } catch { }
                if (!SafePath.IsTrustedPeer(ip)) return Fail($"{ip ?? "That"} isn't a Tailscale address.");
                ip = SafePath.NormalizeIp(ip);
                var f = _vm.Core.Friends.FirstOrDefault(x => x.Ip == ip);
                var name = f?.McName ?? f?.Name ?? _vm.Core.ShareOf(p.Slug).With.FirstOrDefault(w => w.Ip == ip)?.Name ?? ip;
                targets.Add(new ShareTarget { Name = name, Ip = ip });
            }
        }
        _vm.Core.SetShare(p.Slug, everyone, targets);
        _vm.Refresh();
        var share = _vm.Core.ShareOf(p.Slug);
        return new JsonObject
        {
            ["ok"] = true,
            ["sharedWith"] = share.Everyone ? JsonValue.Create("everyone")
                : new JsonArray(share.With.Select(w => (JsonNode)new JsonObject { ["name"] = w.Name, ["ip"] = w.Ip }).ToArray()),
        };
    }

    /// <summary>Checks a browse body's optional sort, offset and category against these categories. Null when fine, else the error.</summary>
    internal static string? CheckBrowse(JsonObject b, IReadOnlyList<ModCategory> known, out string q, out int offset, out string? sort, out string? category)
    {
        q = ""; offset = 0; sort = null; category = null;
        if (b["q"] is { } qn)
        {
            if (qn.GetValueKind() is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null)) return "q is text.";
            q = ((string?)qn ?? "").Trim();
            if (q.Length > 200) q = q[..200];
        }
        if (b["offset"] is { } on)
        {
            if (on.GetValueKind() != System.Text.Json.JsonValueKind.Number || !int.TryParse(on.ToJsonString(), out offset) || offset < 0 || offset > 10000) return "offset is a number from 0.";
        }
        if (b["sort"] is { } so && so.GetValueKind() != System.Text.Json.JsonValueKind.Null)
        {
            if (so.GetValueKind() != System.Text.Json.JsonValueKind.String || !ModBrowser.IsSort((string?)so)) return "sort is relevance, downloads, newest, updated or follows.";
            sort = (string)so!;
        }
        if (b["category"] is { } cat && cat.GetValueKind() != System.Text.Json.JsonValueKind.Null)
        {
            if (cat.GetValueKind() != System.Text.Json.JsonValueKind.String || !Browse.CheckCategory((string?)cat, known, out category)) return "Unknown category.";
        }
        return null;
    }

    static JsonArray Strs(IEnumerable<string> list) => new(list.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
    static JsonArray Chips(IEnumerable<ModCategory> list) => new(list.Select(x => (JsonNode)new JsonObject { ["id"] = x.Id, ["name"] = x.Name }).ToArray());

    /// <summary>
    /// { q, offset, sort, category } → Modrinth modpacks. An empty q lists the popular ones (most downloaded).
    /// { ok, hits:[{id, slug, title, description, icon, downloads, follows, mcVersion, loader, categories, gallery}], more, nextOffset, sort, category, categories:[{id,name}] }
    /// </summary>
    async Task<JsonObject> PackSearchAsync(JsonObject b)
    {
        var chips = await Browse.CategoriesAsync("modpack");
        if (CheckBrowse(b, chips, out var text, out var offset, out var sort, out var category) is { } bad) return Fail(bad);
        List<PackHit> hits; bool more;
        try { (hits, more) = await Browse.SearchPacksAsync(text, offset, sort, category); }
        catch (Exception e) { return Fail($"Modrinth didn't answer ({e.Message})."); }
        foreach (var h in hits) _packHits[h.Id] = new SearchHit(h.Id, h.Slug, h.Title, h.Description, h.Downloads, h.Icon);
        return new JsonObject
        {
            ["ok"] = true,
            ["sort"] = ModBrowser.ResolveSort(sort, text),
            ["category"] = category,
            ["hits"] = new JsonArray(hits.Select(h => (JsonNode)new JsonObject
            {
                ["id"] = h.Id, ["slug"] = h.Slug, ["title"] = h.Title, ["description"] = h.Description,
                ["icon"] = h.Icon, ["downloads"] = h.Downloads, ["follows"] = h.Follows, ["mcVersion"] = h.McVersion, ["loader"] = h.Loader,
                ["categories"] = Strs(h.Categories), ["gallery"] = Strs(h.Gallery),
            }).ToArray()),
            ["more"] = more,
            ["nextOffset"] = offset + hits.Count,
            ["categories"] = Chips(chips),
        };
    }

    JsonObject PackInstall(JsonObject b)
    {
        var id = (string?)b["id"];
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            return Fail("Which pack? Give its Modrinth id.");
        var hit = _packHits.GetValueOrDefault(id) ?? new SearchHit(id, id, "the pack", "", 0, null);
        return Job($"Installing {hit.Title}", () => _vm.InstallCommand.ExecuteAsync(new HitVm { Hit = hit }));
    }

    JsonObject PackImport(JsonObject b) => (string?)b["kind"] switch
    {
        "mrpack" => Job("Installing a pack file", () => _vm.InstallMrpackCommand.ExecuteAsync(null)),
        "serverzip" => Job("Importing a server pack", () => _vm.ImportServerPackCommand.ExecuteAsync(null)),
        _ => Fail("kind is mrpack or serverzip."),
    };

    /// <summary>
    /// { title, mcVersion, loader, loaderVersion|null, starter, icon: "data:image/png;base64,..."|null }
    /// → { ok, job, slug } at once; the pack is made as a job (status.busy, lastError with the job id).
    /// </summary>
    async Task<JsonObject> PackCreateAsync(JsonObject b)
    {
        if (_job is not null) return Fail($"Busy: {_jobWhat}. Wait for it to finish.");
        if (b["title"] is not null and not JsonValue) return Fail("title is text.");
        byte[]? icon = null;
        if (b["icon"] is { } iconNode)
        {
            icon = PackCreator.FromDataUrl(iconNode is JsonValue ? (string?)iconNode : null);
            if (icon is null) return Fail("icon is a data:image/png;base64 or data:image/jpeg;base64 URL.");
        }
        NewPackRequest req;
        try
        {
            req = new NewPackRequest((string?)b["title"], (string?)b["mcVersion"], (string?)b["loader"], (string?)b["loaderVersion"],
                (bool?)b["starter"] ?? false, icon);
        }
        catch { return Fail("title, mcVersion, loader and loaderVersion are text; starter is true or false."); }
        var (plan, error) = await PackCreator.CheckAsync(req);
        if (plan is null) return Fail(error ?? "Couldn't make that pack.");
        if (_job is not null) return Fail($"Busy: {_jobWhat}. Wait for it to finish.");
        try { PackCreator.Reserve(plan); }
        catch (Exception e) { return Fail(e.Message); }
        var reply = Job($"Making {plan.Title}", () => _vm.CreatePackAsync(plan));
        if ((bool?)reply["ok"] != true) { Deps.TryDeleteDir(Path.Combine(Paths.Packs, plan.Slug)); return reply; }
        reply["slug"] = plan.Slug;
        return reply;
    }

    JsonObject PackUpdate(JsonObject b)
    {
        if (PackVmOf((string?)b["slug"]) is not { } p) return Fail("No pack with that name.");
        if (!p.FromModrinth) return Fail("Only packs from Modrinth can update here. Friends' copies update by themselves.");
        return Job($"Updating {p.Title}", () => _vm.UpdatePackCommand.ExecuteAsync(p));
    }

    JsonObject PackOffer(JsonObject b)
    {
        var slug = (string?)b["slug"]; var from = (string?)b["fromIp"];
        var o = _vm.Offers.FirstOrDefault(x => x.Offer.Slug == slug && (from is null || x.Offer.FromIp == from));
        if (o is null) return Fail("That friend isn't offering that pack any more.");
        return Job($"Getting {o.Title} from {o.Offer.FromName}", () => _vm.GetOfferCommand.ExecuteAsync(o));
    }

    JsonObject PackLoader(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } p) return Fail("No pack with that name.");
        var v = (string?)b["version"];
        if (string.IsNullOrWhiteSpace(v) || v.Length > 40 || !v.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '+' or '_'))
            return Fail("Which version?");
        if (v == p.Meta.LoaderVersion) return Ok();
        return Job($"Switching to {Launchers.LoaderName(p.Meta.Loader)} {v}", () => _vm.ChangeLoaderAsync(p, v));
    }

    async Task<JsonObject> VersionsAsync(string? slug)
    {
        if (FindPack(slug) is not { Meta: { } m }) return Fail("No pack with that name.");
        var list = await Packs.LoaderVersionsAsync(m);
        if (m.LoaderVersion is { } cur && !list.Contains(cur)) list.Insert(0, cur);
        return new JsonObject
        {
            ["ok"] = true, ["current"] = m.LoaderVersion, ["loader"] = m.Loader, ["loaderName"] = Launchers.LoaderName(m.Loader),
            ["mcVersion"] = m.McVersion,
            ["versions"] = new JsonArray(list.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
        };
    }

    // ------------------------------------------------------------------ mods

    async Task<JsonObject> ModsAsync(string? slug)
    {
        if (FindPack(slug) is not { Meta: not null } pack) return Fail("No pack with that name.");
        var mods = await Task.Run(() => ModBrowser.ListMods(pack));
        var key = $"{pack.Meta.InstalledAt}|{mods.Count}|{string.Join(",", mods.Select(m => m.FileName))}".GetHashCode().ToString();
        if (!_modsCache.TryGetValue(pack.Slug, out var cached) || cached.key != key)
        {
            try { await Task.Run(() => ModBrowser.DescribeAsync(pack, mods)); } catch { }
            var arr = new JsonArray(mods.OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)new JsonObject
            {
                ["file"] = m.FileName, ["title"] = m.Title, ["version"] = null, ["projectId"] = m.ProjectId,
                ["icon"] = SafeIcon(m.Icon), ["description"] = m.Description, ["clientOnly"] = m.ClientOnly, ["source"] = m.Source,
            }).ToArray());
            cached = (key, arr);
            _modsCache[pack.Slug] = cached;
        }
        var changes = ModBrowser.ReadChanges(pack.Dir);
        var loaders = ModBrowser.LoadersFor(pack);
        return new JsonObject
        {
            ["ok"] = true,
            ["mods"] = cached.mods.DeepClone(),
            ["lastChange"] = changes.LastChange,
            ["loaders"] = new JsonArray(loaders.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
            ["locked"] = _vm.Core.Server.CurrentSlug == pack.Slug,
        };
    }

    /// <summary>Checks a search body's optional source, category and sort. Null when fine, else the error.</summary>
    internal static string? CheckModSearch(JsonObject b, out string source, out string? category, out string? sort)
    {
        source = "modrinth"; category = null; sort = null;
        if (b["source"] is { } src)
        {
            if (src.GetValueKind() != System.Text.Json.JsonValueKind.String || (string?)src is not ("modrinth" or "curseforge")) return "source is modrinth or curseforge.";
            source = (string)src!;
        }
        if (b["category"] is { } cat)
        {
            if (cat.GetValueKind() != System.Text.Json.JsonValueKind.String) return "category is a category id or null.";
            var c = (string?)cat ?? "";
            if (c.Length > 0 && ModBrowser.NormalizeCategory(c) is null) return "Unknown category.";
            category = ModBrowser.NormalizeCategory(c);
        }
        if (b["sort"] is { } so)
        {
            if (so.GetValueKind() != System.Text.Json.JsonValueKind.String || !ModBrowser.IsSort((string?)so))
                return "sort is downloads, relevance, newest, updated or follows.";
            sort = (string)so!;
        }
        return null;
    }

    async Task<JsonObject> ModSearchAsync(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        if (CheckModSearch(b, out var source, out var category, out var sort) is { } bad) return Fail(bad);
        var offset = Math.Max(0, (int?)b["offset"] ?? 0);
        var q = ((string?)b["q"] ?? "").Trim();
        List<ModHit> hits; bool more; string? unavailable = null;
        if (source == "curseforge")
        {
            try { (hits, more) = await CurseForge.SearchAsync(pack, q, offset, category, sort); }
            catch (CurseForgeUnavailableException e) { (hits, more, unavailable) = (new(), false, e.Message); }
        }
        else
        {
            hits = await ModBrowser.SearchAsync(pack, q, offset, category, sort);
            more = hits.Count == 30;
        }
        var mods = ModBrowser.ListMods(pack);
        var have = mods.Select(m => m.ProjectId).OfType<string>().ToHashSet();
        var haveCf = mods.Select(m => m.CurseForgeId).OfType<string>().ToHashSet();
        if (_modsCache.TryGetValue(pack.Slug, out var c))
            foreach (var m in c.mods.OfType<JsonObject>()) if ((string?)m["projectId"] is { } pid) have.Add(pid);
        var chips = await ModBrowser.CategoriesAsync();
        if (source == "curseforge")
        {
            Dictionary<string, int>? map = null;
            try { map = await CurseForge.CategoriesAsync(); } catch { }
            chips = map is null ? new() : chips.Where(x => map.ContainsKey(x.Id)).ToList();
        }
        var result = new JsonObject
        {
            ["ok"] = true,
            ["source"] = source,
            ["sort"] = ModBrowser.ResolveSort(sort, q),
            ["category"] = category,
            ["sources"] = new JsonArray(
                new JsonObject { ["id"] = "modrinth", ["name"] = "Modrinth", ["available"] = true },
                new JsonObject { ["id"] = "curseforge", ["name"] = "CurseForge", ["available"] = CurseForge.Available }),
            ["categories"] = new JsonArray(chips.Select(x => (JsonNode)new JsonObject { ["id"] = x.Id, ["name"] = x.Name }).ToArray()),
            ["hits"] = new JsonArray(hits.Select(h =>
            {
                var o = new JsonObject
                {
                    ["id"] = h.ProjectId, ["slug"] = h.Slug, ["title"] = h.Title, ["description"] = h.Description,
                    ["icon"] = SafeIcon(h.Icon), ["downloads"] = h.Downloads,
                    ["added"] = h.Source == "curseforge" ? haveCf.Contains(h.ProjectId) : have.Contains(h.ProjectId),
                    ["note"] = h.Blocked ? "The author blocks downloads from other apps. Get it on CurseForge."
                        : h.ServerSide == "unsupported" ? "Only on players' PCs" : h.ClientSide == "unsupported" ? "Server only"
                        : !h.Loaders.Contains(pack.Meta.Loader!) && h.Loaders.Contains("fabric") && pack.Meta.Loader == "neoforge" ? "Fabric mod, runs through Connector" : null,
                    ["categories"] = new JsonArray(h.Categories.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["source"] = h.Source,
                    // 0.9.9
                    ["gallery"] = Strs(h.Gallery), ["follows"] = h.Follows, ["updated"] = h.Updated, ["author"] = h.Author,
                };
                if (h.Source == "curseforge") { o["blocked"] = h.Blocked; o["url"] = SafeIcon(h.Url); }
                return (JsonNode)o;
            }).ToArray()),
            ["more"] = more,
            ["nextOffset"] = offset + 30,
        };
        if (unavailable is not null) result["unavailable"] = unavailable;
        return result;
    }

    JsonObject ModAdd(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        var source = b["source"] is null ? "modrinth" : (string?)b["source"];
        if (source is not ("modrinth" or "curseforge")) return Fail("source is modrinth or curseforge.");
        var id = (string?)b["id"];
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            return Fail(source == "curseforge" ? "Which mod? Give its CurseForge id." : "Which mod? Give its Modrinth id.");
        if (source == "curseforge" && !id.All(char.IsAsciiDigit)) return Fail("A CurseForge mod id is a number.");
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first. You can't change a pack's mods while you're hosting it.");
        var title = (string?)b["title"] ?? "the mod";
        return Job($"Adding {title}", () => _vm.AddModAsync(pack, id, title, null, source));
    }

    async Task<JsonObject> ModRemoveAsync(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        var file = (string?)b["file"];
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first. You can't change a pack's mods while you're hosting it.");
        var entry = ModBrowser.ListMods(pack).FirstOrDefault(m => m.FileName == file);
        if (entry is null) return Fail("That mod isn't in the pack.");
        if (_modsCache.TryGetValue(pack.Slug, out var c) && c.mods.OfType<JsonObject>().FirstOrDefault(m => (string?)m["file"] == file) is { } known)
            entry.Title = (string?)known["title"] ?? entry.Title;
        _vm.FromFm = true;
        try { await _vm.RemoveModAsync(pack, entry); }
        finally { _vm.FromFm = false; }
        return Ok();
    }

    // ------------------------------------------------------------------ 0.9.9: one project's details

    /// <summary>{ id, source: "modrinth"|"curseforge", slug? } → the project's details for FM's side panel (cached 10 minutes).</summary>
    static async Task<JsonObject> ProjectAsync(JsonObject b)
    {
        string? id, source, slug;
        try { id = ((string?)b["id"])?.Trim(); source = (string?)b["source"] ?? "modrinth"; slug = (string?)b["slug"]; }
        catch { return Fail("id, source and slug are text."); }
        if (source is not ("modrinth" or "curseforge")) return Fail("source is modrinth or curseforge.");
        if (!Browse.IsProjectId(id, source)) return Fail(source == "curseforge" ? "id is a CurseForge project number." : "id is a Modrinth project id or slug.");
        InstalledPack? pack = null;
        if (slug is not null && (pack = FindPack(slug)) is null) return Fail("No pack with that name.");
        try { return await Browse.ProjectAsync(id!, source, pack); }
        catch (CurseForgeUnavailableException e) { return Fail(e.Message); }
        catch (HttpRequestException e) when (e.Message.Contains("-> 404")) { return Fail("Modrinth doesn't know that project."); }
        catch (Exception e) { return Fail($"Couldn't get that project ({e.Message})."); }
    }

    // ------------------------------------------------------------------ 0.9.9: shader packs

    readonly Dictionary<string, (string key, JsonArray shaders)> _shadersCache = new();

    /// <summary>?pack= → { ok, shaders:[{file, title, icon, projectId, description}], shaderLoader, locked }.</summary>
    async Task<JsonObject> ShadersAsync(string? slug)
    {
        if (FindPack(slug) is not { Meta: not null } pack) return Fail("No pack with that name.");
        var list = await Task.Run(() => Shaders.List(pack));
        var key = $"{pack.Meta.InstalledAt}|{string.Join(",", list.Select(s => s.File))}";
        if (!_shadersCache.TryGetValue(pack.Slug, out var cached) || cached.key != key)
        {
            try { await Task.Run(() => Shaders.DescribeAsync(pack, list)); } catch { }
            cached = (key, new JsonArray(list.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase).Select(s => (JsonNode)new JsonObject
            {
                ["file"] = s.File, ["title"] = s.Title, ["icon"] = Browse.SafeImage(s.Icon), ["projectId"] = s.ProjectId, ["description"] = s.Description,
            }).ToArray()));
            _shadersCache[pack.Slug] = cached;
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["shaders"] = cached.shaders.DeepClone(),
            ["shaderLoader"] = await Task.Run(() => Shaders.LoaderIn(pack)),
            ["locked"] = _vm.Core.Server.CurrentSlug == pack.Slug,
        };
    }

    /// <summary>{ slug, q, offset, sort, category } → shader packs on Modrinth for the pack's Minecraft version and shader loader.</summary>
    async Task<JsonObject> ShaderSearchAsync(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        var chips = await Browse.CategoriesAsync("shader");
        if (CheckBrowse(b, chips, out var q, out var offset, out var sort, out var category) is { } bad) return Fail(bad);
        var packLoader = await Task.Run(() => Shaders.LoaderIn(pack));
        var loader = Browse.ShaderSearchLoader(packLoader);
        List<ProjectHit> hits; bool more;
        try { (hits, more) = await Browse.SearchShadersAsync(pack.Meta.McVersion, loader, q, offset, sort, category); }
        catch (Exception e) { return Fail($"Modrinth didn't answer ({e.Message})."); }
        var have = Shaders.ReadList(pack.Dir).Values.Select(k => k.ProjectId).ToHashSet();
        if (_shadersCache.TryGetValue(pack.Slug, out var c))
            foreach (var s in c.shaders.OfType<JsonObject>()) if ((string?)s["projectId"] is { } pid) have.Add(pid);
        return new JsonObject
        {
            ["ok"] = true,
            ["sort"] = ModBrowser.ResolveSort(sort, q),
            ["category"] = category,
            ["shaderLoader"] = packLoader,
            ["searchLoader"] = loader,
            ["hits"] = new JsonArray(hits.Select(h => (JsonNode)new JsonObject
            {
                ["id"] = h.Id, ["slug"] = h.Slug, ["title"] = h.Title, ["description"] = h.Description, ["icon"] = h.Icon,
                ["downloads"] = h.Downloads, ["follows"] = h.Follows, ["categories"] = Strs(h.Categories), ["gallery"] = Strs(h.Gallery),
                ["added"] = have.Contains(h.Id), ["updated"] = h.Updated, ["author"] = h.Author, ["source"] = "modrinth",
            }).ToArray()),
            ["more"] = more,
            ["nextOffset"] = offset + hits.Count,
            ["categories"] = Chips(chips),
        };
    }

    /// <summary>{ slug, id, title } → a job that adds the shader pack (and Iris or Oculus first when the pack has no shader loader).</summary>
    JsonObject ShaderAdd(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        string? id, title;
        try { id = (string?)b["id"]; title = (string?)b["title"]; } catch { return Fail("id and title are text."); }
        if (!Browse.IsProjectId(id, "modrinth") || id!.Contains('.')) return Fail("Which shader pack? Give its Modrinth id.");
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first. You can't change a pack while you're hosting it.");
        title = string.IsNullOrWhiteSpace(title) ? "the shader pack" : title.Length > 80 ? title[..80] : title;
        return Job($"Adding {title}", () => _vm.AddShaderAsync(pack, id, title));
    }

    async Task<JsonObject> ShaderRemoveAsync(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        string? file;
        try { file = (string?)b["file"]; } catch { return Fail("file is text."); }
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first. You can't change a pack while you're hosting it.");
        if (!Shaders.IsShaderFile(file) || Shaders.List(pack).All(s => s.File != file)) return Fail("That shader pack isn't in the pack.");
        try { await _vm.RemoveShaderAsync(pack, file!); }
        catch (Exception e) { return Fail(e.Message); }
        return Ok();
    }

    // ------------------------------------------------------------------ hosting and friends

    JsonObject HostStart(JsonObject b)
    {
        var slug = (string?)b["slug"];
        var p = slug is null ? _vm.SelectedPack : PackVmOf(slug);
        if (p is null || !p.Ready) return Fail("No ready pack with that name.");
        return Job($"Starting {p.Title}", () => _vm.StartHostingCommand.ExecuteAsync(p));
    }

    async Task<JsonObject> HandOffAsync(JsonObject b)
    {
        var ip = (string?)b["ip"];
        var f = _vm.Friends.FirstOrDefault(x => x.Info.Ip is not null && x.Info.Ip == ip);
        if (f is null) return Fail("That friend isn't on your Tailscale network.");
        if (_vm.Core.Handoff.LocalHost is null) return Fail("You're not hosting.");
        if (!f.Info.HasApp || !f.Info.Online) return Fail($"{f.DisplayName} doesn't have MCserver open.");
        _vm.FromFm = true;
        try { Job($"Handing the server to {f.DisplayName}", () => _vm.HandOffCommand.ExecuteAsync(f)); }
        finally { _vm.FromFm = false; }
        await Task.CompletedTask;
        return Ok();
    }

    async Task<JsonObject> InviteAsync(JsonObject b)
    {
        if (_vm.Core.Link is not { } link) return Fail("The game link isn't running.");
        if ((bool?)b["all"] == true)
        {
            var targets = _vm.Core.Friends.Where(f => f is { Online: true, HasApp: true, IsHost: false } && f.Ip is not null).ToList();
            if (targets.Count == 0) return Fail("No friends with MCserver open right now.");
            var replies = await Task.WhenAll(targets.Select(f => link.InviteAsync(new JsonObject { ["ip"] = f.Ip })));
            var sent = replies.Count(r => (bool?)r["ok"] == true);
            return sent > 0 ? new JsonObject { ["ok"] = true, ["sent"] = sent }
                : V1(replies.First());
        }
        return V1(await link.InviteAsync(b));
    }

    JsonObject Play(JsonObject b)
    {
        var slug = (string?)b["slug"];
        if (slug is not null)
        {
            if (PackVmOf(slug) is not { Ready: true } p) return Fail("No ready pack with that name.");
            _vm.SelectedPack = p;
        }
        if (!_vm.CanPlay) return Fail("Nothing to play yet. Get a pack, or wait for a friend to host.");
        return Job("Getting ready to play", () => _vm.PlayCommand.ExecuteAsync(null));
    }

    // ------------------------------------------------------------------ launchers

    static string LauncherId(LauncherKind k) => k.ToString().ToLowerInvariant();

    async Task<JsonObject> LaunchersAsync(string? slug)
    {
        var pack = slug is null ? null : FindPack(slug);
        var list = await Task.Run(Launchers.Detect);
        return new JsonObject
        {
            ["ok"] = true,
            ["launchers"] = new JsonArray(list.Select(l =>
            {
                var vm = new LauncherVm { Info = l };
                return (JsonNode)new JsonObject
                {
                    ["id"] = LauncherId(l.Kind), ["name"] = l.Name, ["kind"] = l.Kind.ToString(), ["found"] = true,
                    ["canCreate"] = vm.CanCreate, ["createLabel"] = vm.CreateLabel,
                    ["linked"] = pack is not null && l.Instances.Any(i => i.Linked?.slug == pack.Slug),
                    ["instances"] = new JsonArray(l.Instances.Select(i => (JsonNode)new JsonObject
                    {
                        ["name"] = i.Name, ["mcVersion"] = i.McVersion, ["loader"] = i.Loader,
                        ["linkedTo"] = i.Linked?.slug,
                    }).ToArray()),
                };
            }).ToArray()),
        };
    }

    JsonObject LauncherCreate(JsonObject b)
    {
        if (PackVmOf((string?)b["slug"]) is not { Ready: true } p) return Fail("No ready pack with that name.");
        var id = ((string?)b["launcher"] ?? "prism").ToLowerInvariant();
        var info = Launchers.Detect().FirstOrDefault(l => LauncherId(l.Kind) == id);
        if (info is null) return Fail("That launcher isn't on this PC.");
        var lv = new LauncherVm { Info = info };
        if (!lv.CanCreate) return Fail($"MCserver can't set up packs in {info.Name}. Use Put the mods in on an instance you made there.");
        _vm.LauncherPack = p;
        return Job($"Setting up {p.Title} in {info.Name}", () => _vm.CreateInLauncherCommand.ExecuteAsync(lv));
    }

    JsonObject LauncherSync(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { Ready: true, Meta: not null } pack) return Fail("No ready pack with that name.");
        if (!Launchers.LinkedTo(pack.Slug).Any()) return Fail("No launcher instance has this pack yet. Set one up first.");
        return Job($"Putting {pack.Title}'s mods in", async () =>
        {
            _vm.ShowProgress = true; _vm.ProgressIndeterminate = true; _vm.ProgressText = $"Putting {pack.Title}'s mods into your launcher…";
            try
            {
                var linked = await Task.Run(() => Launchers.LinkedTo(pack.Slug).ToList());
                foreach (var inst in linked)
                {
                    try { await Task.Run(() => Launchers.InstallPackAsync(pack, inst.GameDir)); }
                    catch (Exception e) { throw new InvalidOperationException($"{inst.Name}: {e.Message} Is Minecraft running from that instance?"); }
                }
            }
            finally { _vm.ShowProgress = false; _vm.RefreshLaunchers(); }
        });
    }

    JsonObject LauncherFolder(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { } pack) return Fail("No pack with that name.");
        var inst = Launchers.LinkedTo(pack.Slug).FirstOrDefault();
        if (inst is null) return Fail("No launcher instance has this pack yet.");
        Explore(inst.GameDir);
        return Ok();
    }

    // ------------------------------------------------------------------ history

    static JsonObject HistoryOf(string? slug)
    {
        if (FindPack(slug) is not { } pack) return Fail("No pack with that name.");
        return new JsonObject
        {
            ["ok"] = true,
            ["keep"] = History.Keep,
            ["backups"] = new JsonArray(History.ListWorldBackups(pack.Dir).Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Id, ["at"] = x.At.ToUnixTimeMilliseconds(), ["label"] = x.Label, ["sizeMb"] = Math.Round(x.Size / 1048576.0, 1),
            }).ToArray()),
            ["snapshots"] = new JsonArray(History.ListModSnapshots(pack.Dir).Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Id, ["at"] = x.At.ToUnixTimeMilliseconds(), ["label"] = x.Label, ["mods"] = x.Mods, ["loaderVersion"] = x.LoaderVersion,
            }).ToArray()),
        };
    }

    JsonObject BackupMake(JsonObject b)
    {
        if (FindPack((string?)b["slug"]) is not { } pack) return Fail("No pack with that name.");
        return Job($"Backing up {pack.Title}'s world", async () =>
        {
            if (await Task.Run(() => History.BackupWorld(pack.Dir, "by hand")) is null) throw new InvalidOperationException("No world yet. Host the pack once to make one.");
        });
    }

    JsonObject HistoryRestore(JsonObject b, bool world)
    {
        if (FindPack((string?)b["slug"]) is not { Meta: not null } pack) return Fail("No pack with that name.");
        var id = (string?)b["id"];
        if (!History.IsSafeId(id)) return Fail("Unknown backup.");
        if (_vm.Core.Server.CurrentSlug == pack.Slug) return Fail("Stop the server first.");
        _vm.FromFm = true;
        try
        {
            return world
                ? Job("Restoring the world", () => _vm.RestoreWorldAsync(pack, id!))
                : Job("Rolling the mods back", () => _vm.RestoreModsAsync(pack, id!));
        }
        finally { _vm.FromFm = false; }
    }

    // ------------------------------------------------------------------ live map

    /// <summary>Open the live map in the browser.</summary>
    JsonObject MapOpen()
    {
        var error = _vm.Core.OpenMap();
        return error is null ? Ok() : Fail(error);
    }

    /// <summary>Let friends reach my map through the Windows firewall (Windows asks for an admin's OK).</summary>
    async Task<JsonObject> MapFirewallAsync()
    {
        if (_vm.Core.Handoff.LocalHost is null) return Fail("Only the host's PC serves the map.");
        var (ok, message) = await _vm.Core.AllowMapThroughFirewallAsync();
        return ok ? new JsonObject { ["ok"] = true, ["message"] = message } : Fail(message);
    }

    // ------------------------------------------------------------------ log

    JsonObject Log(long after)
    {
        List<(long n, string text)> lines;
        lock (_log)
            lines = after <= 0 ? _log.TakeLast(300).ToList() : _log.Where(l => l.n > after).ToList();
        return new JsonObject
        {
            ["ok"] = true,
            ["lines"] = new JsonArray(lines.Select(l => (JsonNode)new JsonObject { ["n"] = l.n, ["text"] = l.text }).ToArray()),
            ["last"] = _logN,
        };
    }

    JsonObject LogSend(JsonObject b)
    {
        var c = ((string?)b["command"] ?? "").Trim().TrimStart('/');
        if (c.Length == 0) return Fail("Type a command.");
        if (c.Length > 256 || c.Contains('\n') || c.Contains('\r')) return Fail("That command is too long.");
        if (!_vm.Core.Server.Running) return Fail("Your server isn't running.");
        _vm.Command = c;
        _vm.SendCommandCommand.Execute(null);
        return Ok();
    }

    // ------------------------------------------------------------------ settings, friends, updates

    JsonObject SaveSettings(JsonObject b)
    {
        var st = _vm.Core.Settings;
        if (b["matchFm"] is { } mf)
        {
            st.MatchFm = (bool)mf;
            st.Save();
            _themeChanged();
        }
        if (b["autoPassHost"] is { } ap) { st.AutoPassHost = (bool)ap; st.Save(); }
        if (b["autoUpdatePacks"] is { } au) { st.AutoUpdatePacks = (bool)au; st.Save(); }
        if (b["notifyFriends"] is { } nf) { st.NotifyFriends = (bool)nf; st.Save(); }
        if (b.ContainsKey("mcName") || b.ContainsKey("memoryGb"))
        {
            var name = b.ContainsKey("mcName") ? ((string?)b["mcName"] ?? "").Trim() : null;
            if (name is { Length: > 0 } && !MinecraftClient.ValidName().IsMatch(name))
                return Fail("That isn't a Minecraft name. Names are 3–16 letters, numbers or underscores.");
            double? mem = null;
            if (b.ContainsKey("memoryGb"))
            {
                var g = (double?)b["memoryGb"] ?? 0;
                if (g < 0 || g > 64) return Fail("Memory is 0 (automatic) to 64 GB.");
                mem = g;
            }
            _vm.LoadSettingsForm();
            if (name is not null) _vm.SettingsName = name;
            if (mem is { } m) _vm.MemoryGb = m;
            _vm.SaveSettingsCommand.Execute(null);
        }
        return Ok();
    }

    static JsonObject FriendsAdd() => new()
    {
        ["ok"] = true,
        ["steps"] = new JsonArray(
            "Get Tailscale and sign in. It's free, and puts you and your friends on one private network.",
            "Invite them: type their email (Tailscale emails them) or make a link to send. The first time, paste a Tailscale access key once.",
            "Your friend clicks the invite (or pastes the link in MCserver under Got an invite and clicks Join), and signs in to Tailscale.",
            "Both open MCserver. Friends show up in the list by themselves, with what they're playing."),
        ["link"] = "https://login.tailscale.com/admin/users",
    };

    JsonObject FriendsKey(JsonObject b)
    {
        var key = (string?)b["key"];
        if (key is null) { _vm.ForgetInviteKeyCommand.Execute(null); return Ok(); }
        return _vm.SaveInviteKey(key) ? Ok() : Fail("That isn't a Tailscale access key (it starts with tskey-api-).");
    }

    /// <summary>
    /// { "email"?: "..." } → { code?, link?, message }. No email: a join code (one PC, 7 days) and the
    /// message to paste to the friend. With an email: the old Tailscale user invite, emailed by Tailscale.
    /// </summary>
    async Task<JsonObject> FriendsInviteAsync(JsonObject b)
    {
        if (!_vm.HasInviteKey) return Fail("Paste a Tailscale access key once first (friends/key).");
        var email = ((string?)b["email"] ?? "").Trim();
        if (email.Length > 0)
        {
            _vm.InviteEmail = email;
            var link = await _vm.SendEmailInvite();
            return link is null ? Fail(_lastError?.message ?? "Couldn't make an invite.")
                : new JsonObject { ["ok"] = true, ["link"] = link, ["message"] = MainViewModel.InviteMessage(link) };
        }
        var message = await _vm.MakeInvite();
        return message is null ? Fail(_lastError?.message ?? "Couldn't make an invite.")
            : new JsonObject { ["ok"] = true, ["code"] = TailscaleInvites.JoinPrefix + TailscaleInvites.ParseJoinCode(message), ["message"] = message };
    }

    /// <summary>{ "link": "..." } or { "code": "..." }: a friend's join code (or whole message), or an old invite link.</summary>
    async Task<JsonObject> FriendsJoinAsync(JsonObject b)
    {
        var text = (string?)b["code"] ?? (string?)b["link"];
        if (TailscaleInvites.ParseJoinCode(text) is null && !TailscaleInvites.IsInviteLink(text))
            return Fail("That isn't an MCserver join code or a Tailscale invite link.");
        _vm.JoinLink = text!;
        await _vm.JoinInvite();
        return Ok();
    }

    async Task<JsonObject> UpdateCheckAsync()
    {
        if (_vm.UpdateOffer is { } o)
            return new JsonObject { ["ok"] = true, ["newer"] = o.Version, ["fromFriend"] = o.From, ["message"] = $"A newer MCserver is on {o.From}'s PC. Apply it to update." };
        await _vm.CheckUpdateNowAsync();
        if (_vm.OnlineOffer is { } oo)
            return new JsonObject { ["ok"] = true, ["newer"] = oo.Version, ["message"] = $"MCserver {oo.Version} is out. Apply it to update." };
        if (_vm.UpdateOffer is { } po)
            return new JsonObject { ["ok"] = true, ["newer"] = po.Version, ["fromFriend"] = po.From, ["message"] = $"A newer MCserver is on {po.From}'s PC. Apply it to update." };
        return new JsonObject { ["ok"] = true, ["newer"] = null, ["message"] = $"You're on the newest MCserver ({AppInfo.Version})." };
    }

    JsonObject UpdateApply()
    {
        if (_vm.UpdateOffer is null && _vm.OnlineOffer is null) return Fail("No newer MCserver found. Check first (update/check).");
        if (_vm.Core.Server.Running) return Fail("Stop hosting first. The app restarts to update, which would stop the server.");
        return Job("Updating MCserver", () => _vm.ApplyUpdateCommand.ExecuteAsync(null));
    }

    // ------------------------------------------------------------------ FM itself

    JsonObject Hello(JsonObject b)
    {
        _lastHello = DateTimeOffset.UtcNow;
        _fmVersion = (string?)b["fm"];
        if (b["theme"] is JsonObject t)
        {
            var theme = new FmTheme
            {
                Name = Clip((string?)t["name"], 40),
                Bg = Hex((string?)t["bg"]), Text = Hex((string?)t["text"]), Accent = Hex((string?)t["accent"]),
                Good = Hex((string?)t["good"]), Bad = Hex((string?)t["bad"]), Warn = Hex((string?)t["warn"]),
                Corners = t["corners"] is { } c && double.TryParse(c.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? Math.Clamp(r, 0, 24) : null,
            };
            if (theme.Bg is null || theme.Text is null) return Fail("theme needs bg and text colours.");
            var st = _vm.Core.Settings;
            var changed = System.Text.Json.JsonSerializer.Serialize(theme) != System.Text.Json.JsonSerializer.Serialize(st.FmTheme);
            if (changed)
            {
                st.FmTheme = theme;
                st.Save();
                _themeChanged();
            }
        }
        return new JsonObject { ["ok"] = true, ["version"] = AppInfo.Version, ["api"] = 2, ["matchFm"] = _vm.Core.Settings.MatchFm };
    }

    static string? Clip(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;

    /// <summary>Only plain #rgb / #rrggbb colours.</summary>
    static string? Hex(string? s)
    {
        if (s is null) return null;
        s = s.Trim();
        if (!s.StartsWith('#') || s.Length is not (4 or 7) || !s[1..].All(Uri.IsHexDigit)) return null;
        return s.ToLowerInvariant();
    }

    static string? SafeIcon(string? url) =>
        url is not null && (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) ? url : null;

    /// <summary>POST /v2/skin/edit: bring MCserver up with the skin editor open in front.</summary>
    JsonObject SkinEdit()
    {
        _showWindow(null);
        var w = SkinEditor.Open(_vm, Application.Current.MainWindow);
        w.Topmost = true; w.Topmost = false;
        return Ok();
    }

    JsonObject ShowWindow(JsonObject b)
    {
        var tab = (string?)b["tab"];
        if (tab is not (null or "packs" or "mods" or "launchers" or "log")) return Fail("tab is packs, mods, launchers or log.");
        _showWindow(tab);
        return Ok();
    }

    JsonObject Quit()
    {
        if (_vm.Core.Server.Running) _ = Application.Current.Dispatcher.InvokeAsync(_quit);
        else _ = Application.Current.Dispatcher.InvokeAsync(_quit, System.Windows.Threading.DispatcherPriority.Background);
        return Ok();
    }

    // ------------------------------------------------------------------ file pickers in front

    /// <summary>
    /// Show a file picker in front of everything, even when MCserver's window is hidden in the
    /// tray (FM asked for it), using a tiny topmost owner window.
    /// </summary>
    public static bool? ShowInFront(OpenFileDialog dlg)
    {
        var main = Application.Current.MainWindow;
        if (main is { IsVisible: true, WindowState: not WindowState.Minimized }) return dlg.ShowDialog(main);
        var owner = new Window
        {
            Width = 1, Height = 1, Left = -2000, Top = -2000, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, Topmost = true, ShowActivated = true, ResizeMode = ResizeMode.NoResize,
        };
        owner.Show();
        owner.Activate();
        try { return dlg.ShowDialog(owner); }
        finally { owner.Close(); }
    }
}
