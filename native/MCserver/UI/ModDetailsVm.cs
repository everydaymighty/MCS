using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using MCserver.Core;

namespace MCserver.UI;

public partial class ModPhotoVm : ObservableObject
{
    public ModPhoto Photo { get; init; } = null!;
    public string Url => Photo.Url;
    public string? Title => Photo.Title;
    public string? Caption => Photo.Caption;
    [ObservableProperty] bool _selected;
}

public record ModFactVm(string Label, string Value);

/// <summary>
/// 0.9.26: the details window for a mod found in the Mods tab (Modrinth or CurseForge): its photos, full description,
/// numbers and links, with the same Add button as the list. It opens at once with what the search already knew and
/// fills in the rest when the mod's page answers.
/// </summary>
public partial class ModDetailsVm : ObservableObject
{
    /// <summary>The list's own row, so Add here is the list's Add and "In pack" shows in both places.</summary>
    public ModHitVm Hit { get; init; } = null!;
    public string Source => Hit.Hit.Source;
    public string SourceName => Source == "curseforge" ? "CurseForge" : "Modrinth";

    [ObservableProperty] string _title = "";
    [ObservableProperty] string? _icon;
    [ObservableProperty] string _summary = "";
    [ObservableProperty] string _byLine = "";
    [ObservableProperty] string _fitsLine = "";
    [ObservableProperty] bool _loading;
    [ObservableProperty] string _error = "";

    public ObservableCollection<ModPhotoVm> Photos { get; } = new();
    public ObservableCollection<BodyBlock> Body { get; } = new();
    public ObservableCollection<ModFactVm> Facts { get; } = new();
    public ObservableCollection<string> Tags { get; } = new();
    public ObservableCollection<ModLink> Links { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPhoto))] ModPhotoVm? _photo;
    public bool HasPhoto => Photo is not null;
    [ObservableProperty] bool _hasPhotos;
    [ObservableProperty] bool _hasManyPhotos;
    [ObservableProperty] bool _hasBody;
    [ObservableProperty] bool _hasTags;
    [ObservableProperty] bool _hasLinks;
    /// <summary>"2 of 6" under the big photo.</summary>
    [ObservableProperty] string _photoCount = "";

    partial void OnPhotoChanged(ModPhotoVm? value)
    {
        foreach (var p in Photos) p.Selected = ReferenceEquals(p, value);
        PhotoCount = value is null || Photos.Count < 2 ? "" : $"{Photos.IndexOf(value) + 1} of {Photos.Count}";
    }

    /// <summary>What the search result already knows, shown straight away.</summary>
    public static ModDetailsVm From(ModHitVm hit, IReadOnlyList<string> tags)
    {
        var d = new ModDetailsVm { Hit = hit, Title = hit.Title, Icon = hit.Icon, Summary = hit.Description };
        d.ByLine = Line(hit.Hit.Author, hit.Hit.Source);
        d.SetPhotos(ModDetails.Photos(hit.Hit.Gallery));
        foreach (var t in tags) d.Tags.Add(t);
        d.HasTags = d.Tags.Count > 0;
        d.Facts.Add(new("Downloads", ModDetails.Count(hit.Hit.Downloads)));
        if (ModDetails.Ago(hit.Hit.Updated, DateTimeOffset.Now) is { } ago) d.Facts.Add(new("Updated", ago));
        if (hit.Hit.Url is { } url && ModDetails.Https(url) is { } page) d.Links.Add(new ModLink($"{d.SourceName} page", page));
        d.HasLinks = d.Links.Count > 0;
        return d;
    }

    static string Line(string? author, string source) =>
        (author is { Length: > 0 } a ? $"by {a} · " : "") + (source == "curseforge" ? "CurseForge" : "Modrinth");

    /// <summary>Fill in from <see cref="Browse.ProjectAsync"/>'s answer.</summary>
    public void Fill(JsonObject reply, InstalledPack? pack, DateTimeOffset now)
    {
        if ((string?)reply["title"] is { Length: > 0 } t) Title = t;
        if (Browse.SafeImage((string?)reply["icon"]) is { } icon) Icon = icon;
        if ((string?)reply["description"] is { Length: > 0 } s) Summary = s;
        ByLine = Line((string?)reply["author"] ?? Hit.Hit.Author, Source);
        FitsLine = ModDetails.FitsLine(reply, pack) ?? "";

        var photos = ModDetails.Photos(reply);
        if (photos.Count > 0) SetPhotos(photos);

        Body.Clear();
        foreach (var b in ModDetails.Blocks((string?)reply["body"])) Body.Add(b);
        HasBody = Body.Count > 0;

        Facts.Clear();
        foreach (var (label, value) in ModDetails.Facts(reply, now)) Facts.Add(new(label, value));

        var cats = (reply["categories"] as JsonArray ?? new JsonArray()).Select(x => x is JsonValue ? (string?)x : null).OfType<string>()
            .Select(ModBrowser.NiceName).Where(c => c.Length > 0).Distinct().Take(8).ToList();
        if (cats.Count > 0) { Tags.Clear(); foreach (var c in cats) Tags.Add(c); }
        HasTags = Tags.Count > 0;

        var links = ModDetails.Links(reply, Source);
        if (links.Count > 0) { Links.Clear(); foreach (var l in links) Links.Add(l); }
        HasLinks = Links.Count > 0;
    }

    void SetPhotos(List<ModPhoto> photos)
    {
        Photos.Clear();
        foreach (var p in photos) Photos.Add(new ModPhotoVm { Photo = p });
        HasPhotos = Photos.Count > 0;
        HasManyPhotos = Photos.Count > 1;
        Photo = Photos.FirstOrDefault();
    }

    /// <summary>The next or previous photo, going round.</summary>
    public void Step(int by)
    {
        if (Photos.Count == 0) return;
        var i = Photo is null ? 0 : Photos.IndexOf(Photo);
        Photo = Photos[((i + by) % Photos.Count + Photos.Count) % Photos.Count];
    }
}
