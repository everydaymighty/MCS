using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MCserver.Core;

/// <summary>What someone asked for in "New pack", before it's checked.</summary>
public record NewPackRequest(string? Title, string? McVersion, string? Loader, string? LoaderVersion, bool Starter, byte[]? Icon);

/// <summary>A checked request: safe title, a reserved slug, a known loader version and a 128x128 PNG icon.</summary>
public record NewPackPlan(string Title, string Slug, string McVersion, string Loader, string LoaderVersion, bool Starter, byte[] IconPng);

/// <summary>
/// Make a pack from scratch: pick Minecraft, a loader and its version, optionally start with
/// Sinytra Connector, Sodium, Iris and Distant Horizons (NeoForge 1.21.1). The result is an
/// ordinary pack (pack-meta.json, the loader's server, mods/ and client-mods/), so it shares,
/// syncs, hosts and goes into launchers exactly like an imported one. It just has no Modrinth
/// project, so there's nothing to update from.
/// </summary>
public static partial class PackCreator
{
    public const string DefaultMc = "1.21.1";
    public const string DefaultLoader = "neoforge";
    public const string DefaultNeoForge = "21.1.268";
    public const string IconFile = "icon.png";
    public const int MaxIconBytes = 512 * 1024;
    public const int IconSize = 128;
    public const int MaxTitle = 48;

    public static readonly (string Id, string Name)[] Loaders =
    {
        ("neoforge", "NeoForge"), ("fabric", "Fabric"), ("forge", "Forge"), ("quilt", "Quilt"),
    };

    /// <summary>The starter set, shown to people. Forgified Fabric API comes with Connector (it needs it).</summary>
    public static readonly (string Id, string Title)[] Starter =
    {
        ("u58R1TMW", "Sinytra Connector"), ("AANobbMI", "Sodium"), ("YL57xq9U", "Iris"), ("uCdwusMi", "Distant Horizons"),
    };
    const string ForgifiedFabricApi = "Aqlf1Shp";

    public static bool StarterFits(string? mc, string? loader) => loader == "neoforge" && mc == "1.21.1";

    public static string? LoaderName(string? id) => Loaders.FirstOrDefault(l => l.Id == id).Name;

    // ------------------------------------------------------------------ choices

    static (DateTimeOffset at, List<string> list)? _mcCache;
    static readonly Dictionary<string, (DateTimeOffset at, List<string> list)> _loaderCache = new();
    static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    /// <summary>Release Minecraft versions from Modrinth, newest first. Offline: just 1.21.1.</summary>
    public static async Task<List<string>> McVersionsAsync()
    {
        if (_mcCache is { } c && DateTimeOffset.UtcNow - c.at < CacheFor) return c.list;
        try
        {
            var tags = (await Http.GetJsonAsync("https://api.modrinth.com/v2/tag/game_version")).AsArray();
            var list = tags.Where(t => (string?)t!["version_type"] == "release")
                .Select(t => (v: (string)t!["version"]!, d: DateTimeOffset.TryParse((string?)t["date"], out var d) ? d : DateTimeOffset.MinValue))
                .OrderByDescending(x => x.d).Select(x => x.v).Distinct().ToList();
            if (list.Count == 0) throw new InvalidDataException("no versions");
            if (!list.Contains(DefaultMc)) list.Add(DefaultMc);
            _mcCache = (DateTimeOffset.UtcNow, list);
            return list;
        }
        catch { return new() { DefaultMc }; }
    }

    /// <summary>Stable loader versions for a Minecraft version, newest first. Offline: only the default (NeoForge 1.21.1).</summary>
    public static async Task<List<string>> LoaderVersionsAsync(string mc, string loader)
    {
        var key = mc + "|" + loader;
        lock (_loaderCache)
            if (_loaderCache.TryGetValue(key, out var c) && DateTimeOffset.UtcNow - c.at < CacheFor) return c.list;
        List<string> list;
        try
        {
            if (loader == "fabric")
                list = (await Http.GetJsonAsync($"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(mc)}")).AsArray()
                    .Where(v => (bool?)v!["loader"]?["stable"] != false).Select(v => (string)v!["loader"]!["version"]!).ToList();
            else
                list = await Packs.LoaderVersionsAsync(new PackMeta { McVersion = mc, Loader = loader });
            if (loader == "forge" && list.Count > 0)
            {
                // Forge's recommended build first when it has one.
                try
                {
                    var promos = await Http.GetJsonAsync("https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json");
                    if ((string?)promos["promos"]?[$"{mc}-recommended"] is { } rec && list.Remove(rec)) list.Insert(0, rec);
                }
                catch { }
            }
        }
        catch
        {
            return StarterFits(mc, loader) ? new() { DefaultNeoForge } : new();
        }
        if (StarterFits(mc, loader) && list.Remove(DefaultNeoForge)) list.Insert(0, DefaultNeoForge);
        lock (_loaderCache) _loaderCache[key] = (DateTimeOffset.UtcNow, list);
        return list;
    }

    /// <summary>The version picked when none is given: NeoForge 21.1.268 on 1.21.1, otherwise the newest stable one.</summary>
    public static string? DefaultLoaderVersion(string mc, string loader, List<string> versions) =>
        StarterFits(mc, loader) && versions.Contains(DefaultNeoForge) ? DefaultNeoForge : versions.FirstOrDefault();

    /// <summary>GET /v2/packs/new/options: everything the New pack form needs.</summary>
    public static async Task<JsonObject> OptionsAsync(string? mc, string? loader)
    {
        var mcs = await McVersionsAsync();
        mc = string.IsNullOrWhiteSpace(mc) ? DefaultMc : mc.Trim();
        loader = string.IsNullOrWhiteSpace(loader) ? DefaultLoader : loader.Trim().ToLowerInvariant();
        if (!mcs.Contains(mc)) return Fail("Unknown Minecraft version.");
        if (LoaderName(loader) is null) return Fail("Unknown loader. Use neoforge, fabric, forge or quilt.");
        var versions = await LoaderVersionsAsync(mc, loader);
        return new JsonObject
        {
            ["ok"] = true,
            ["mcVersions"] = new JsonArray(mcs.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
            ["defaultMc"] = DefaultMc,
            ["loaders"] = new JsonArray(Loaders.Select(l => (JsonNode)new JsonObject { ["id"] = l.Id, ["name"] = l.Name }).ToArray()),
            ["defaultLoader"] = DefaultLoader,
            ["mcVersion"] = mc,
            ["loader"] = loader,
            ["loaderVersions"] = new JsonArray(versions.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
            ["defaultLoaderVersion"] = DefaultLoaderVersion(mc, loader, versions),
            ["starter"] = new JsonArray(Starter.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["title"] = s.Title }).ToArray()),
            ["starterAvailable"] = StarterFits(mc, loader),
        };
    }

    static JsonObject Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    // ------------------------------------------------------------------ checking a request

    [GeneratedRegex(@"^\d+\.\d+(\.\d+)?$")] private static partial Regex McRx();
    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+_-]{0,39}$")] private static partial Regex LoaderVersionRx();

    /// <summary>Clean a title: trimmed, single spaces, no control characters. Null when unusable.</summary>
    public static string? CleanTitle(string? title)
    {
        if (title is null) return null;
        var t = Regex.Replace(title, @"\s+", " ").Trim();
        if (t.Length == 0 || t.Length > MaxTitle || t.Any(char.IsControl)) return null;
        return t;
    }

    /// <summary>A safe folder name for the title that no installed (or half-installed) pack uses yet.</summary>
    public static string UniqueSlug(string title)
    {
        var baseSlug = Packs.Slugify(title);
        if (baseSlug.Length > 60) baseSlug = baseSlug[..60].TrimEnd('-');
        if (!SafePath.IsSafeSlug(baseSlug)) baseSlug = "custom-pack";
        var slug = baseSlug;
        for (int n = 2; Directory.Exists(Path.Combine(Paths.Packs, slug)); n++) slug = $"{baseSlug}-{n}";
        return slug;
    }

    /// <summary>Check a request without network access beyond the version lists. Returns the plan or an error for people.</summary>
    public static async Task<(NewPackPlan? plan, string? error)> CheckAsync(NewPackRequest r)
    {
        var title = CleanTitle(r.Title);
        if (title is null)
            return (null, string.IsNullOrWhiteSpace(r.Title) ? "Give the pack a name." : $"Pick a shorter name (up to {MaxTitle} letters).");
        if (Packs.ListInstalled().Any(p => string.Equals(p.Title, title, StringComparison.OrdinalIgnoreCase)))
            return (null, $"You already have a pack called {title}. Pick another name.");
        var mc = (r.McVersion ?? DefaultMc).Trim();
        if (!McRx().IsMatch(mc) || !(await McVersionsAsync()).Contains(mc)) return (null, "Unknown Minecraft version.");
        var loader = (r.Loader ?? DefaultLoader).Trim().ToLowerInvariant();
        if (LoaderName(loader) is not { } loaderName) return (null, "Unknown loader. Pick NeoForge, Fabric, Forge or Quilt.");
        var versions = await LoaderVersionsAsync(mc, loader);
        string? lv = string.IsNullOrWhiteSpace(r.LoaderVersion) ? DefaultLoaderVersion(mc, loader, versions) : r.LoaderVersion.Trim();
        if (lv is null) return (null, $"{loaderName} has no version for Minecraft {mc}.");
        if (!LoaderVersionRx().IsMatch(lv) || !versions.Contains(lv)) return (null, $"{loaderName} {lv} isn't a version for Minecraft {mc}.");
        byte[] icon;
        try { icon = r.Icon is { Length: > 0 } raw ? MakeIcon(raw) : LetterIcon(title); }
        catch (Exception e) { return (null, e.Message); }
        return (new NewPackPlan(title, UniqueSlug(title), mc, loader, lv, r.Starter && StarterFits(mc, loader), icon), null);
    }

    // ------------------------------------------------------------------ icons

    /// <summary>"data:image/png;base64,..." (or jpeg) → bytes. Null if it isn't one.</summary>
    public static byte[]? FromDataUrl(string? url)
    {
        if (url is null) return null;
        var m = Regex.Match(url, @"^data:image/(png|jpe?g);base64,([A-Za-z0-9+/=\s]+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        try { return Convert.FromBase64String(m.Groups[2].Value); } catch { return null; }
    }

    static bool IsPng(byte[] b) => b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47;
    static bool IsJpeg(byte[] b) => b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    /// <summary>A PNG or JPEG (up to 512 KB) cropped to a square and scaled to 128x128 PNG.</summary>
    public static byte[] MakeIcon(byte[] image)
    {
        if (image.Length > MaxIconBytes) throw new InvalidDataException("That image is too big. Pick one under 512 KB.");
        if (!IsPng(image) && !IsJpeg(image)) throw new InvalidDataException("Pick a PNG or JPEG image.");
        return OnSta(() =>
        {
            BitmapSource src;
            try
            {
                var dec = BitmapDecoder.Create(new MemoryStream(image), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                src = dec.Frames[0];
            }
            catch { throw new InvalidDataException("That image couldn't be read. Pick a PNG or JPEG."); }
            if (src.PixelWidth < 1 || src.PixelHeight < 1 || src.PixelWidth > 8192 || src.PixelHeight > 8192)
                throw new InvalidDataException("That image's size is odd. Pick another.");
            var side = Math.Min(src.PixelWidth, src.PixelHeight);
            var square = new CroppedBitmap(src, new Int32Rect((src.PixelWidth - side) / 2, (src.PixelHeight - side) / 2, side, side));
            var scaled = new TransformedBitmap(square, new ScaleTransform(IconSize / (double)side, IconSize / (double)side));
            return Png(scaled);
        });
    }

    static readonly Color[] LetterColors =
    {
        Color.FromRgb(0x3A, 0x7D, 0x44), Color.FromRgb(0x2E, 0x5A, 0x78), Color.FromRgb(0x7A, 0x4E, 0x9C),
        Color.FromRgb(0xA0, 0x5A, 0x2C), Color.FromRgb(0x8C, 0x3B, 0x4A), Color.FromRgb(0x2F, 0x7A, 0x74),
    };

    /// <summary>No image picked: the pack's first letter on a coloured square.</summary>
    public static byte[] LetterIcon(string title)
    {
        var letter = title.FirstOrDefault(char.IsLetterOrDigit);
        var text = letter == default ? "?" : char.ToUpperInvariant(letter).ToString();
        var color = LetterColors[(int)((uint)title.Aggregate(17, (h, c) => h * 31 + c) % LetterColors.Length)];
        return OnSta(() =>
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(0, 0, IconSize, IconSize), 20, 20);
                var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 72, Brushes.White, 1.0);
                dc.DrawText(ft, new Point((IconSize - ft.Width) / 2, (IconSize - ft.Height) / 2));
            }
            var rtb = new RenderTargetBitmap(IconSize, IconSize, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(v);
            return Png(rtb);
        });
    }

    static byte[] Png(BitmapSource s)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(s));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>WPF imaging wants an STA thread; requests arrive on any thread.</summary>
    static T OnSta<T>(Func<T> f)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return f();
        T? result = default; Exception? error = null;
        var t = new Thread(() => { try { result = f(); } catch (Exception e) { error = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error is not null) throw error;
        return result!;
    }

    /// <summary>The pack's icon as a data: URL (for FM), or null.</summary>
    public static string? IconDataUrl(string packDir)
    {
        try
        {
            var f = Path.Combine(packDir, IconFile);
            if (!File.Exists(f) || new FileInfo(f).Length > MaxIconBytes) return null;
            var b = File.ReadAllBytes(f);
            return IsPng(b) ? "data:image/png;base64," + Convert.ToBase64String(b) : null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ making it

    /// <summary>Claim the folder now, so the slug given back stays this pack's.</summary>
    public static void Reserve(NewPackPlan plan)
    {
        var dir = Path.Combine(Paths.Packs, plan.Slug);
        if (Directory.Exists(dir)) throw new InvalidOperationException("A pack with that name was just made. Try again.");
        Directory.CreateDirectory(dir);
    }

    /// <summary>
    /// Install the loader's server, write the pack, then add the starter mods through ModBrowser.AddAsync
    /// (dependencies, client-only mods and the change log work as for any added mod).
    /// If the loader fails, the half-made folder goes. If a starter mod fails, the pack stays and the error says which.
    /// </summary>
    public static async Task<PackMeta> CreateAsync(NewPackPlan plan, Action<Progress> onProgress, string? who = null)
    {
        var dir = Path.Combine(Paths.Packs, plan.Slug);
        if (!Directory.Exists(dir)) Reserve(plan);
        PackMeta meta;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, IconFile), plan.IconPng);
            Directory.CreateDirectory(Path.Combine(dir, "mods"));
            onProgress(new("loader", $"setting up {LoaderName(plan.Loader)} {plan.LoaderVersion}"));
            var launch = await Packs.InstallLoaderAsync(plan.McVersion, plan.Loader, plan.LoaderVersion, dir, onProgress);
            meta = new PackMeta
            {
                Slug = plan.Slug, Title = plan.Title, McVersion = plan.McVersion, Loader = plan.Loader, LoaderVersion = plan.LoaderVersion,
                Launch = launch, ServerJar = launch.Kind == "jar" ? launch.Jar : null, Source = "created",
                InstalledAt = DateTime.UtcNow.ToString("o"),
            };
            Packs.WriteMeta(dir, meta);
            ModBrowser.WriteChanges(dir, new ModBrowser.Changes { LastChange = $"{who ?? "Someone"} made the pack" });
        }
        catch
        {
            Deps.TryDeleteDir(dir);
            throw;
        }

        if (plan.Starter)
        {
            InstalledPack Fresh() => Packs.ListInstalled().First(p => p.Slug == plan.Slug);
            try { History.SnapshotMods(Fresh(), "before the starter mods"); } catch { }
            var failed = new List<string>();
            // Connector first (with Forgified Fabric API), so the pack counts Fabric mods as fitting too.
            var order = new List<(string id, string title)> { Starter[0], (ForgifiedFabricApi, "Forgified Fabric API") };
            order.AddRange(Starter.Skip(1));
            foreach (var (id, title) in order)
            {
                try { await ModBrowser.AddAsync(Fresh(), id, onProgress, who); }
                catch (Exception e) { failed.Add($"{title} ({e.Message})"); }
            }
            var changes = ModBrowser.ReadChanges(dir);
            changes.LastChange = $"{who ?? "Someone"} made the pack with {string.Join(", ", Starter.Take(Starter.Length - 1).Select(s => s.Title))} and {Starter[^1].Title}";
            ModBrowser.WriteChanges(dir, changes);
            meta = Packs.ReadMeta(dir) ?? meta;
            if (failed.Count > 0)
                throw new InvalidOperationException($"{plan.Title} is made, but some starter mods didn't go in: {string.Join("; ", failed)}. Add them on the Mods tab.");
        }
        onProgress(new("done"));
        return meta;
    }
}
