using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <summary>
/// One-click friend invites. The tailnet's owner pastes a Tailscale API access key once
/// (kept encrypted for this Windows user with DPAPI); after that MCserver makes a fresh
/// invite link with Tailscale's API whenever they click Add a friend.
/// The friend side opens a pasted invite link (and gets Tailscale if it's missing).
/// </summary>
public static class TailscaleInvites
{
    public const string KeysPage = "https://login.tailscale.com/admin/settings/keys";
    const string InviteApi = "https://api.tailscale.com/api/v2/tailnet/-/user-invites";

    public static bool LooksLikeKey(string? key) =>
        key is not null && key.StartsWith("tskey-api-", StringComparison.Ordinal) && key.Length is > 20 and < 200 && key.All(c => char.IsLetterOrDigit(c) || c == '-');

    /// <summary>Ask Tailscale for a new invite link to this tailnet (good for one person).</summary>
    /// <summary>With an email, Tailscale also emails the invite to that person.</summary>
    public static async Task<string> CreateInviteAsync(string apiKey, string? email = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, InviteApi);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var one = new JsonObject { ["role"] = "member" };
        if (!string.IsNullOrWhiteSpace(email)) one["email"] = email.Trim();
        req.Content = new StringContent(new JsonArray(one).ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Http.Client.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Tailscale refused the key. It may have expired (keys last up to 90 days). Make a new one and paste it in Add a friend.");
        if (!res.IsSuccessStatusCode)
        {
            string? msg = null;
            try { msg = (string?)JsonNode.Parse(text)?["message"]; } catch { }
            throw new InvalidOperationException("Tailscale couldn't make an invite: " + (msg ?? $"error {(int)res.StatusCode}") + ".");
        }
        var node = JsonNode.Parse(text);
        var first = node is JsonArray a ? a.FirstOrDefault() : node?["invites"]?.AsArray().FirstOrDefault() ?? node;
        var url = (string?)first?["inviteUrl"];
        if (!IsInviteLink(url)) throw new InvalidOperationException("Tailscale didn't send back an invite link.");
        return url!;
    }

    // ------------------------------------------------------------------ join codes

    const string KeysApi = "https://api.tailscale.com/api/v2/tailnet/-/keys";
    public const string JoinPrefix = "mcserver-join:";
    static readonly System.Text.RegularExpressions.Regex AuthKeyRx = new(@"^tskey-auth-[A-Za-z0-9-]{10,200}$");
    static readonly System.Text.RegularExpressions.Regex JoinRx = new(@"(?<![A-Za-z0-9-])(tskey-auth-[A-Za-z0-9-]{10,200})(?![A-Za-z0-9-])");

    public static bool IsAuthKey(string? key) => key is not null && AuthKeyRx.IsMatch(key);

    /// <summary>
    /// A join code: a single-use, pre-approved Tailscale auth key for this tailnet, good for 7 days.
    /// The friend's PC joins as one of the owner's machines, so nobody has to approve it and it
    /// doesn't use up one of the Free plan's users.
    /// </summary>
    public static async Task<string> CreateJoinKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, KeysApi);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var body = new JsonObject
        {
            ["capabilities"] = new JsonObject
            {
                ["devices"] = new JsonObject
                {
                    ["create"] = new JsonObject { ["reusable"] = false, ["ephemeral"] = false, ["preauthorized"] = true },
                },
            },
            ["expirySeconds"] = 604800,
            ["description"] = "MCserver friend",
        };
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Http.Client.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Tailscale refused the key. It may have expired (keys last up to 90 days). Make a new one and paste it in Add a friend.");
        if (!res.IsSuccessStatusCode)
        {
            string? msg = null;
            try { msg = (string?)JsonNode.Parse(text)?["message"]; } catch { }
            throw new InvalidOperationException("Tailscale couldn't make a join code: " + (msg ?? $"error {(int)res.StatusCode}") + ".");
        }
        string? key = null;
        try { key = (string?)JsonNode.Parse(text)?["key"]; } catch { }
        if (!IsAuthKey(key)) throw new InvalidOperationException("Tailscale didn't send back a join code.");
        return key!;
    }

    /// <summary>The join code (a tskey-auth-… key) in pasted text, with or without "mcserver-join:", or null.</summary>
    public static string? ParseJoinCode(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 20000) return null;
        var m = JoinRx.Match(text);
        return m.Success && IsAuthKey(m.Groups[1].Value) ? m.Groups[1].Value : null;
    }

    /// <summary>What we remember about a used or offered code: a hash, never the key itself.</summary>
    public static string CodeId(string key) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();

    /// <summary>The message the owner pastes to a friend.</summary>
    public static string JoinMessage(string key, string downloadUrl) =>
        "Join my Minecraft group:\n" +
        $"1) Download MCserver: {downloadUrl}\n" +
        "2) Copy this whole message, then open MCserver. It joins my network by itself (and installs Tailscale if needed).\n" +
        $"Code: {JoinPrefix}{key} (works once, for 7 days)";

    /// <summary>Someone (a user) or something (a PC) waiting for the owner's approval.</summary>
    public record Pending(string Kind, string Id, string Label);

    /// <summary>Users and PCs waiting for approval on this tailnet. Needs the owner's key.</summary>
    public static async Task<List<Pending>> ListPendingAsync(string apiKey, CancellationToken ct = default)
    {
        var list = new List<Pending>();
        var users = await GetAsync(apiKey, "https://api.tailscale.com/api/v2/tailnet/-/users", ct);
        foreach (var u in users?["users"]?.AsArray() ?? new JsonArray())
        {
            if ((string?)u?["status"] != "needs-approval" || (string?)u?["id"] is not { } id || !SafeId(id)) continue;
            list.Add(new Pending("user", id, (string?)u?["displayName"] is { Length: > 0 } dn ? $"{dn} ({(string?)u?["loginName"]})" : (string?)u?["loginName"] ?? "Someone"));
        }
        var devices = await GetAsync(apiKey, "https://api.tailscale.com/api/v2/tailnet/-/devices", ct);
        foreach (var d in devices?["devices"]?.AsArray() ?? new JsonArray())
        {
            if ((bool?)d?["authorized"] != false || ((string?)d?["nodeId"] ?? (string?)d?["id"]) is not { } id || !SafeId(id)) continue;
            list.Add(new Pending("device", id, $"{(string?)d?["hostname"] ?? "A PC"} ({(string?)d?["user"]})"));
        }
        return list;
    }

    /// <summary>Approve one waiting user or PC.</summary>
    public static async Task ApproveAsync(string apiKey, Pending p, CancellationToken ct = default)
    {
        if (!SafeId(p.Id)) throw new InvalidOperationException("Bad id.");
        var (url, body) = p.Kind == "user"
            ? ($"https://api.tailscale.com/api/v2/users/{p.Id}/approve", "{}")
            : ($"https://api.tailscale.com/api/v2/device/{p.Id}/authorized", "{\"authorized\":true}");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await Http.Client.SendAsync(req, ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Tailscale refused the key. Make a new one in Add a friend (keys last up to 90 days).");
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Tailscale said error {(int)res.StatusCode}.");
    }

    static bool SafeId(string id) => id.Length is > 0 and < 100 && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    static async Task<JsonNode?> GetAsync(string apiKey, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var res = await Http.Client.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null;
        try { return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)); } catch { return null; }
    }

    public static bool LooksLikeEmail(string? s) =>
        s is not null && s.Length is > 3 and < 200 && System.Text.RegularExpressions.Regex.IsMatch(s.Trim(), @"^[^@\s]+@[^@\s]+\.[^@\s]+$");

    /// <summary>Only Tailscale's own https pages count as invite links.</summary>
    public static bool IsInviteLink(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == "https"
        && (u.Host == "login.tailscale.com" || u.Host == "tailscale.com" || u.Host.EndsWith(".tailscale.com", StringComparison.Ordinal))
        && u.UserInfo.Length == 0 && u.IsDefaultPort;

    // ------------------------------------------------------------------ the key, encrypted for this Windows user

    public static string Protect(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        return Convert.ToBase64String(Crypt(data, protect: true));
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try { return Encoding.UTF8.GetString(Crypt(Convert.FromBase64String(stored), protect: false)); }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob input, string? desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr p);

    const int UiForbidden = 0x1;

    static byte[] Crypt(byte[] data, bool protect)
    {
        var h = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = h.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref input, "MCserver", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { h.Free(); }
    }
}
