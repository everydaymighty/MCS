using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCserver.Core;

public static class Http
{
    public static readonly HttpClient Client = Create();

    static HttpClient Create()
    {
        var c = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MCserver", AppInfo.Version));
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(github.com/everydaymighty/MCS)"));
        return c;
    }

    public static async Task<JsonNode> GetJsonAsync(string url, CancellationToken ct = default)
    {
        using var res = await Client.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"GET {url} -> {(int)res.StatusCode}");
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        return (await JsonNode.ParseAsync(s, cancellationToken: ct))!;
    }

    /// <summary>Stream a URL to disk. onPct gets 0..100 in steps of 5 (when the size is known).</summary>
    public static async Task DownloadToAsync(string url, string dest, Action<int>? onPct = null,
        string? expectedSha1 = null, CancellationToken ct = default)
    {
        using var res = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Download failed ({(int)res.StatusCode}) from {url}");
        var total = res.Content.Headers.ContentLength ?? 0;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dest))!);
        var tmp = dest + ".part";
        try
        {
            await using (var input = await res.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(tmp))
            {
                var buf = new byte[81920];
                long got = 0; int last = -1, n;
                while ((n = await input.ReadAsync(buf, ct)) > 0)
                {
                    await output.WriteAsync(buf.AsMemory(0, n), ct);
                    got += n;
                    if (total > 0)
                    {
                        var pct = (int)(got * 100 / total);
                        if (pct != last && pct % 5 == 0) { last = pct; onPct?.Invoke(pct); }
                    }
                }
            }
            if (expectedSha1 is { Length: > 0 })
            {
                var got = Sha1Of(tmp);
                if (!string.Equals(got, expectedSha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Hash mismatch for {Path.GetFileName(dest)}: expected {expectedSha1}, got {got}");
            }
            File.Move(tmp, dest, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static string Sha1Of(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA1.HashData(f)).ToLowerInvariant();
    }

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}

public static class AppInfo
{
    public static string Version =>
        typeof(AppInfo).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
}
