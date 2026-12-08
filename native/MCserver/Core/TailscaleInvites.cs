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
