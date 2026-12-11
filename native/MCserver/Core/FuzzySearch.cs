using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>
/// 0.9.17: forgiving mod search. "jouneymap", "sodum" or "just enough items" still find the mod:
/// when Modrinth's own search finds little, MCserver also asks with looser versions of the text
/// (no spaces, each word, the start of it) and puts the closest names first.
/// </summary>
public static partial class FuzzySearch
{
    [GeneratedRegex("[^a-z0-9]")] private static partial Regex NotAlnum();

    public static string Norm(string s) => NotAlnum().Replace(s.ToLowerInvariant(), "");

    /// <summary>Edit distance (letters added, removed, changed or swapped).</summary>
    public static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    /// <summary>How close a mod's name is to what was typed, 0 (nothing alike) to 1 (the same).</summary>
    public static double Score(string query, string title, string slug = "")
    {
        var q = Norm(query);
        if (q.Length == 0) return 0;
        double best = 0;
        foreach (var name in new[] { Norm(title), Norm(slug) }.Where(n => n.Length > 0))
        {
            if (name == q) return 1;
            if (name.StartsWith(q)) best = Math.Max(best, 0.95);
            else if (name.Contains(q)) best = Math.Max(best, 0.85);
            // The typed text against the start of the name (typos while typing), and against the whole name.
            var head = name.Length > q.Length ? name[..q.Length] : name;
            best = Math.Max(best, 0.9 * (1 - (double)Distance(q, head) / Math.Max(q.Length, head.Length)));
            best = Math.Max(best, 1 - (double)Distance(q, name) / Math.Max(q.Length, name.Length));
        }
        // Initials: "jei" → Just Enough Items.
        var initials = string.Concat(Regex.Split(title.ToLowerInvariant(), "[^a-z0-9]+").Where(w => w.Length > 0).Select(w => w[0]));
        if (initials.Length >= 2 && initials == q) best = Math.Max(best, 0.9);
        return best;
    }

    /// <summary>Looser versions of the text to ask with when the exact one finds little.</summary>
    public static List<string> Variants(string query)
    {
        var q = query.Trim();
        var list = new List<string>();
        void Add(string s) { s = s.Trim(); if (s.Length >= 3 && !list.Contains(s, StringComparer.OrdinalIgnoreCase) && !s.Equals(q, StringComparison.OrdinalIgnoreCase)) list.Add(s); }
        Add(q.Replace(" ", ""));
        var words = Regex.Split(q, @"[\s\-_]+").Where(w => w.Length >= 3).ToList();
        if (words.Count > 1) foreach (var w in words.OrderByDescending(w => w.Length).Take(2)) Add(w);
        var n = Norm(q);
        if (n.Length >= 5) Add(n[..Math.Max(3, n.Length * 2 / 3)]);   // "jouneymap" → "jouney"
        if (n.Length >= 4) Add(n[..3]);
        return list.Take(4).ToList();
    }

    /// <summary>Closest names first; Modrinth's own order (and downloads) breaks ties.</summary>
    public static List<ModHit> Rank(string query, IEnumerable<ModHit> hits) =>
        hits.Select((h, i) => (h, i, s: Score(query, h.Title, h.Slug)))
            .OrderByDescending(x => Math.Round(x.s, 1)).ThenBy(x => x.i).Select(x => x.h).ToList();

    /// <summary>Modrinth search that forgives spelling: the exact text first, then looser ones when it finds little.</summary>
    public static async Task<List<ModHit>> SearchAsync(InstalledPack pack, string query, string? category, string? sort)
    {
        var first = await ModBrowser.SearchAsync(pack, query, 0, category, sort);
        if (string.IsNullOrWhiteSpace(query)) return first;
        var good = first.Count(h => Score(query, h.Title, h.Slug) >= 0.75);
        if (first.Count >= 10 && good > 0) return first;
        var all = first.ToList();
        foreach (var v in Variants(query))
        {
            try { all.AddRange(await ModBrowser.SearchAsync(pack, v, 0, category, sort)); } catch { }
            if (all.Count(h => Score(query, h.Title, h.Slug) >= 0.75) >= 3) break;
        }
        var unique = all.GroupBy(h => h.ProjectId).Select(g => g.First());
        // Keep what Modrinth found for the real text, plus anything from the looser searches that looks like it.
        var keep = unique.Where(h => first.Contains(h) || Score(query, h.Title, h.Slug) >= 0.5).ToList();
        return Rank(query, keep).Take(30).ToList();
    }
}
