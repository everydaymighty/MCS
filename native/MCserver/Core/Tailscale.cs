using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MCserver.Core;

public record TailscaleStatus(bool Installed, bool LoggedIn, string? Ip, string? Hostname, string? Account = null, string? Tailnet = null);
public record Peer(string Name, string? Ip, bool Online, string? Os, string? Dns = null, bool Manual = false);

/// <summary>
/// Wraps the Tailscale CLI. Tailscale gives everyone in a tailnet a permanent
/// 100.x.x.x address, which is what lets hosts swap without friends re-adding servers.
/// </summary>
public static class Tailscale
{
    static string Cmd
    {
        get
        {
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
            return File.Exists(pf) ? pf : "tailscale";
        }
    }

    /// <summary>Tailscale's files are on this PC (the usual install, or a 32-bit one).</summary>
    public static bool IsInstalledOnDisk()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                     Environment.GetEnvironmentVariable("ProgramW6432") ?? "" })
        {
            if (root.Length == 0) continue;
            if (File.Exists(Path.Combine(root, "Tailscale", "tailscale.exe")) || File.Exists(Path.Combine(root, "Tailscale", "tailscale-ipn.exe"))) return true;
        }
        // Its Windows service is registered (any install path).
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tailscale");
            if (k is not null) return true;
        }
        catch { }
        return false;
    }

    static async Task<JsonNode?> StatusJsonAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(Cmd, "status --json")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(10000);
            await p.WaitForExitAsync(cts.Token);
            return ParseStatus(text);
        }
        catch { return null; }
    }

    /// <summary>The JSON object in "tailscale status --json" output, or null when there is none.
    /// Some versions print a warning line before the JSON.</summary>
    public static JsonNode? ParseStatus(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var start = text.IndexOf('{');
        if (start < 0) return null;
        try { return JsonNode.Parse(text[start..]) as JsonObject; }
        catch { return null; }
    }

    public static async Task<(TailscaleStatus status, List<Peer> peers)> QueryAsync()
    {
        var data = await StatusJsonAsync();
        // The CLI can fail (service still starting, stopped, or mid-update) while Tailscale is
        // installed. Treat it as installed but not connected, so nobody gets sent to download it again.
        if (data is null) return (new TailscaleStatus(IsInstalledOnDisk(), false, null, null), new());
        var self = data["Self"];
        var userId = self?["UserID"]?.ToString();
        var account = userId is not null ? (string?)data["User"]?[userId]?["LoginName"] : null;
        var tailnet = (string?)data["CurrentTailnet"]?["Name"];
        var status = new TailscaleStatus(
            true,
            (string?)data["BackendState"] == "Running",
            self?["TailscaleIPs"]?.AsArray().FirstOrDefault()?.GetValue<string>(),
            (string?)self?["HostName"], account, tailnet);
        var peers = new List<Peer>();
        if (data["Peer"] is JsonObject po)
        {
            foreach (var (_, p) in po)
            {
                if (p is null) continue;
                peers.Add(new Peer(
                    (string?)p["HostName"] ?? "?",
                    p["TailscaleIPs"]?.AsArray().FirstOrDefault()?.GetValue<string>(),
                    (bool?)p["Online"] ?? false,
                    (string?)p["OS"],
                    ((string?)p["DNSName"])?.TrimEnd('.')));
            }
        }
        return (status, peers);
    }

    /// <summary>
    /// True unless we can tell this account only joined someone else's network.
    /// A personal tailnet is named after its owner's login (bob@gmail.com); a friend who
    /// joined it signs in with their own login, so the names differ. Only owners and admins
    /// can make invite keys, so friends shouldn't be sent to the keys page.
    /// </summary>
    public static bool LooksLikeOwner(TailscaleStatus s)
    {
        if (string.IsNullOrEmpty(s.Tailnet) || string.IsNullOrEmpty(s.Account)) return true;
        if (string.Equals(s.Tailnet, s.Account, StringComparison.OrdinalIgnoreCase)) return true;
        // Company tailnets are named after the domain (example.com); we can't tell roles there.
        return !s.Tailnet.Contains('@') && s.Account.EndsWith("@" + s.Tailnet, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sign in to another network (or another account) without losing the current one:
    /// runs `tailscale login`, which adds a profile, and opens its sign-in page. On that
    /// page Tailscale lets you pick which network to join. Returns false when no page came up.
    /// </summary>
    public static async Task<bool> SwitchNetworkAsync(Action<string> openUrl)
    {
        try
        {
            var psi = new ProcessStartInfo(Cmd, "login --timeout=10m")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            var p = Process.Start(psi)!;
            var found = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Line(string? l)
            {
                if (l is null) return;
                var m = System.Text.RegularExpressions.Regex.Match(l, @"https://login\.tailscale\.com/\S+");
                if (m.Success) found.TrySetResult(m.Value);
            }
            p.OutputDataReceived += (_, e) => Line(e.Data);
            p.ErrorDataReceived += (_, e) => Line(e.Data);
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            _ = p.WaitForExitAsync().ContinueWith(_ => { found.TrySetResult(null); p.Dispose(); });
            var url = await Task.WhenAny(found.Task, Task.Delay(15000)) == found.Task ? found.Task.Result : null;
            if (url is null) return false;
            openUrl(url);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Join a network with a join code (a Tailscale auth key). `tailscale login` adds a new
    /// profile and switches to it, so a friend's own network stays in Tailscale's account list.
    /// Waits until Tailscale is connected. Returns (true, null) or (false, why).
    /// </summary>
    public static async Task<(bool ok, string? error)> JoinWithKeyAsync(string key)
    {
        if (!TailscaleInvites.IsAuthKey(key)) return (false, "That isn't a join code.");
        try
        {
            var psi = new ProcessStartInfo(Cmd)
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            psi.ArgumentList.Add("login");
            psi.ArgumentList.Add("--auth-key=" + key);
            psi.ArgumentList.Add("--timeout=80s");
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (false, "Tailscale took too long. Check it's running (its icon by the clock) and try again."); }
            var said = ((await errTask) + " " + (await outTask)).Trim();
            if (p.ExitCode != 0)
            {
                if (said.Contains("invalid key", StringComparison.OrdinalIgnoreCase) || said.Contains("expired", StringComparison.OrdinalIgnoreCase)
                    || said.Contains("not valid", StringComparison.OrdinalIgnoreCase))
                    return (false, "That code was already used or has expired. Ask your friend for a new one.");
                return (false, said.Length > 0 ? said[..Math.Min(said.Length, 300)] : "Tailscale couldn't join.");
            }
        }
        catch (Exception e) { return (false, "Couldn't run Tailscale: " + e.Message); }

        for (var i = 0; i < 30; i++)
        {
            var (st, _) = await QueryAsync();
            if (st.LoggedIn) return (true, null);
            await Task.Delay(1000);
        }
        return (false, "Tailscale joined but isn't connected yet. Check its icon by the clock.");
    }

    /// <summary>Turn what someone typed (a Tailscale IP, a machine name or its MagicDNS name) into a peer, or null.</summary>
    public static Peer? MatchPeer(string typed, IEnumerable<Peer> peers)
    {
        typed = typed.Trim().TrimEnd('.');
        if (typed.Length == 0) return null;
        return peers.FirstOrDefault(p => p.Ip == typed
            || string.Equals(p.Name, typed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Dns, typed, StringComparison.OrdinalIgnoreCase)
            || (p.Dns is { } d && d.StartsWith(typed + ".", StringComparison.OrdinalIgnoreCase)));
    }
}

