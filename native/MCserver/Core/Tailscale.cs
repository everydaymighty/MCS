using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <param name="Problem">When the CLI failed or Tailscale isn't connected: what Tailscale said, for the person to see.</param>
/// <param name="BackendState">Tailscale's own state: Running, NeedsLogin, Stopped, Starting, NoState…</param>
public record TailscaleStatus(bool Installed, bool LoggedIn, string? Ip, string? Hostname, string? Account = null, string? Tailnet = null,
    string? Problem = null, string? BackendState = null);

/// <summary>What the Tailscale button should do next.</summary>
public enum TailscaleStep { None, Install, SignIn, Connect }

/// <summary>A one-click fix for a line of the Tailscale check.</summary>
public enum TsFix { None, Install, StartService, StartApp, SignIn, Connect, SwitchNetwork, Retry }

/// <summary>One line of the Tailscale check: what's true (Ok) or what's missing, and its fix.</summary>
public record TsRow(string Text, bool Ok, TsFix Fix = TsFix.None, string? FixLabel = null);

/// <summary>
/// Everything known about Tailscale on this PC, not from the CLI alone: its files, its Windows
/// service ("running", "stopped", "missing" or null when unknown), its tray app, then the CLI.
/// </summary>
public record TsFacts(bool OnDisk, string? Service, bool AppRunning, TailscaleStatus Cli);
public record Peer(string Name, string? Ip, bool Online, string? Os, string? Dns = null, bool Manual = false);

/// <summary>
/// Wraps the Tailscale CLI. Tailscale gives everyone in a tailnet a permanent
/// 100.x.x.x address, which is what lets hosts swap without friends re-adding servers.
/// </summary>
public static class Tailscale
{
    /// <summary>Tests point this at a fake tailscale CLI.</summary>
    public static string? CliOverride { get; set; }
    /// <summary>How long Join waits for Tailscale to say it's connected (tests shorten it).</summary>
    public static int JoinWaitSeconds { get; set; } = 30;

    static string Cmd
    {
        get
        {
            if (CliOverride is { } o) return o;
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

    /// <summary>Tailscale's tray app (it signs in and connects), or null when it isn't on this PC.</summary>
    public static string? TrayApp()
    {
        foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramW6432") ?? "",
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (root.Length == 0) continue;
            var f = Path.Combine(root, "Tailscale", "tailscale-ipn.exe");
            if (File.Exists(f)) return f;
        }
        return null;
    }

    /// <summary>
    /// What to do for someone who isn't connected. Anyone with Tailscale on the PC (seen by the CLI,
    /// or its files or service) is never sent to download it again.
    /// </summary>
    public static TailscaleStep NextStep(TailscaleStatus s, bool onDisk)
    {
        if (s.LoggedIn) return TailscaleStep.None;
        if (!s.Installed && !onDisk) return TailscaleStep.Install;
        return s.BackendState == "Stopped" ? TailscaleStep.Connect : TailscaleStep.SignIn;
    }

    /// <summary>Only install when Tailscale really isn't on the PC (a failing CLI doesn't count).</summary>
    public static bool NeedsInstall(TailscaleStatus s, bool onDisk) => !s.Installed && !onDisk;

    /// <summary>A short "Tailscale says: …" from what the CLI printed, or null.</summary>
    public static string? Says(string? text)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (t.Length == 0) return null;
        return t.Length > 200 ? t[..200] + "…" : t;
    }

    /// <summary>
    /// Get a PC that has Tailscale connected: start its tray app, then sign in (opens Tailscale's
    /// sign-in page) or connect (tailscale up). Never downloads anything. Returns what happened, for a toast.
    /// </summary>
    public static async Task<(bool ok, string message)> ConnectAsync(TailscaleStatus s, Action<string> openUrl)
    {
        if (TrayApp() is { } tray && Process.GetProcessesByName("tailscale-ipn").Length == 0)
            try { Process.Start(new ProcessStartInfo(tray) { UseShellExecute = true }); await Task.Delay(1500); } catch { }
        if (NextStep(s, true) == TailscaleStep.Connect)
        {
            var (code, said) = await RunAsync("up --timeout=20s", 30000);
            if (code == 0) return (true, "Tailscale is connecting. This screen updates by itself.");
            return (false, "Click the Tailscale icon by the clock and press Connect." + (Says(said) is { } w ? " Tailscale says: " + w : ""));
        }
        if (await SwitchNetworkAsync(openUrl)) return (true, "Sign in on the page that opened. This screen updates by itself.");
        return (false, "Click the Tailscale icon by the clock and sign in there." + (s.Problem is { } p ? " Tailscale says: " + p : ""));
    }

    static async Task<(int code, string said)> RunAsync(string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(Cmd, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "it took too long"); }
            return (p.ExitCode, ((await e) + " " + (await o)).Trim());
        }
        catch (Exception x) { return (-1, x.Message); }
    }

    static async Task<(JsonNode? data, string? said)> StatusJsonAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(Cmd, "status --json")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var errTask = p.StandardError.ReadToEndAsync();
            var text = await p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(10000);
            await p.WaitForExitAsync(cts.Token);
            var data = ParseStatus(text);
            var err = await errTask;
            return (data, data is null ? Says(err + " " + text) ?? $"tailscale status ended with code {p.ExitCode}" : null);
        }
        catch (Exception e) { return (null, e is System.ComponentModel.Win32Exception ? "the tailscale command wasn't found" : Says(e.Message)); }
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
        var (data, said) = await StatusJsonAsync();
        // The CLI can fail (service still starting, stopped, or mid-update) while Tailscale is
        // installed. Treat it as installed but not connected, so nobody gets sent to download it again.
        if (data is null)
        {
            // "status --json" failed. A connected Tailscale still answers "tailscale ip -4".
            var (code, ipText) = await RunAsync("ip -4", 8000);
            var ip = code == 0 ? System.Text.RegularExpressions.Regex.Match(ipText, @"100\.\d+\.\d+\.\d+").Value : "";
            if (ip.Length > 0 && SafePath.IsTrustedPeer(ip))
                return (new TailscaleStatus(true, true, ip, Environment.MachineName, Problem: said, BackendState: "Running"), new());
            return (new TailscaleStatus(IsInstalledOnDisk(), false, null, null, Problem: said), new());
        }
        var self = data["Self"];
        var userId = self?["UserID"]?.ToString();
        var account = userId is not null ? (string?)data["User"]?[userId]?["LoginName"] : null;
        var tailnet = (string?)data["CurrentTailnet"]?["Name"];
        var backend = (string?)data["BackendState"];
        var health = data["Health"] is JsonArray ha ? Says(string.Join(" ", ha.Select(h => h is JsonValue v && v.TryGetValue<string>(out var x) ? x : ""))) : null;
        var status = new TailscaleStatus(
            true,
            backend == "Running",
            self?["TailscaleIPs"]?.AsArray().FirstOrDefault()?.GetValue<string>(),
            (string?)self?["HostName"], account, tailnet,
            Problem: backend == "Running" ? null : health ?? (backend is null ? null : $"it's {backend}"),
            BackendState: backend);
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
        var r = await JoinAsync(key);
        return (r.Ok, r.Error);
    }

    public record JoinResult(bool Ok, string? Error, bool NeedsAdmin = false);

    /// <summary>Tailscale refused because this Windows user isn't allowed to change it (another user owns it, or it needs admin).</summary>
    public static bool LooksLikeNeedsAdmin(string? said)
    {
        var t = said ?? "";
        return t.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) || t.Contains("access denied", StringComparison.OrdinalIgnoreCase)
            || t.Contains("not the server owner", StringComparison.OrdinalIgnoreCase) || t.Contains("checkprefs access denied", StringComparison.OrdinalIgnoreCase)
            || t.Contains("requires elevation", StringComparison.OrdinalIgnoreCase) || t.Contains("run as administrator", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Join with a join code (`tailscale login --auth-key`), then wait until connected.</summary>
    public static async Task<JoinResult> JoinAsync(string key)
    {
        if (!TailscaleInvites.IsAuthKey(key)) return new(false, "That isn't a join code.");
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
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return new(false, "Tailscale took too long. Check it's running (its icon by the clock) and try again."); }
            var said = ((await errTask) + " " + (await outTask)).Trim();
            if (p.ExitCode != 0)
            {
                if (said.Contains("invalid key", StringComparison.OrdinalIgnoreCase) || said.Contains("expired", StringComparison.OrdinalIgnoreCase)
                    || said.Contains("not valid", StringComparison.OrdinalIgnoreCase))
                    return new(false, "That code was already used or has expired. Ask your friend for a new one.");
                if (LooksLikeNeedsAdmin(said))
                    return new(false, "Windows only lets an admin change Tailscale on this PC.", NeedsAdmin: true);
                return new(false, Says(said) ?? "Tailscale couldn't join.");
            }
        }
        catch (Exception e) { return new(false, "Couldn't run Tailscale: " + e.Message); }
        return await WaitConnectedAsync();
    }

    /// <summary>The same join, run as admin: Windows shows its "allow changes" box first.</summary>
    public static async Task<JoinResult> JoinElevatedAsync(string key)
    {
        if (!TailscaleInvites.IsAuthKey(key)) return new(false, "That isn't a join code.");
        try
        {
            var psi = new ProcessStartInfo(Cmd, $"login --auth-key={key} --timeout=80s") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi);
            if (p is not null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                try { await p.WaitForExitAsync(cts.Token); } catch { }
            }
        }
        catch (System.ComponentModel.Win32Exception) { return new(false, "Windows didn't get the OK, so Tailscale wasn't changed. Try Join again and choose Yes."); }
        catch (Exception e) { return new(false, "Couldn't run Tailscale: " + e.Message); }
        return await WaitConnectedAsync();
    }

    static async Task<JoinResult> WaitConnectedAsync()
    {
        for (var i = 0; i < JoinWaitSeconds; i++)
        {
            var (st, _) = await QueryAsync();
            if (st.LoggedIn) return new(true, null);
            await Task.Delay(1000);
        }
        return new(false, "Tailscale joined but isn't connected yet. Check its icon by the clock.");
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

    /// <summary>Tailscale's Windows service: "running", "stopped", "missing", or null when Windows won't say.</summary>
    public static string? ServiceState()
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", "query Tailscale") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return ParseServiceState(o, p.ExitCode);
        }
        catch { return null; }
    }

    /// <summary>Read "sc query Tailscale": exit 1060 means no such service.</summary>
    public static string? ParseServiceState(string? scOutput, int exitCode)
    {
        if (exitCode == 1060) return "missing";
        var m = System.Text.RegularExpressions.Regex.Match(scOutput ?? "", @"STATE\s*:\s*\d+\s+(\w+)");
        if (!m.Success) return null;
        return m.Groups[1].Value.ToUpperInvariant() switch
        {
            "RUNNING" => "running",
            "STOPPED" => "stopped",
            "START_PENDING" or "CONTINUE_PENDING" => "running",
            _ => "stopped",
        };
    }

    public static bool AppRunning()
    {
        try { return Process.GetProcessesByName("tailscale-ipn").Length > 0; } catch { return false; }
    }

    public static TsFacts Facts(TailscaleStatus cli) => new(IsInstalledOnDisk(), ServiceState(), AppRunning(), cli);

    /// <summary>
    /// What's true and what's missing, top to bottom; the first line that isn't Ok is the thing to fix.
    /// <paramref name="ownNetwork"/>: this account owns the network it's on (see LooksLikeOwner).
    /// </summary>
    public static List<TsRow> Checklist(TsFacts f, bool ownNetwork, int peersOnline = -1, int friendsWithApp = -1, int peersTotal = -1)
    {
        var c = f.Cli;
        var rows = new List<TsRow>();
        var installed = f.OnDisk || c.Installed || f.Service is "running" or "stopped";
        if (!installed) { rows.Add(new("Tailscale isn't installed on this PC", false, TsFix.Install, "Install")); return rows; }
        rows.Add(new("Tailscale is installed", true));
        if (f.Service == "stopped")
        {
            rows.Add(new("Tailscale's service is stopped", false, TsFix.StartService, "Start it"));
            return rows;
        }
        if (f.Service == "running") rows.Add(new("Tailscale's service is running", true));
        rows.Add(f.AppRunning ? new("The Tailscale app is open", true)
            : new("The Tailscale app isn't open (its icon by the clock)", !(c.LoggedIn), TsFix.StartApp, "Open it"));
        if (c.BackendState is null && !c.LoggedIn)
        {
            rows.Add(new("Tailscale didn't answer" + (c.Problem is { } p ? $". Tailscale says: {p}" : ""), false,
                f.AppRunning ? TsFix.Retry : TsFix.StartApp, f.AppRunning ? "Try again" : "Open it"));
            return rows;
        }
        if (c.BackendState is "NeedsLogin" or "NoState" or "NeedsMachineAuth")
        {
            rows.Add(c.BackendState == "NeedsMachineAuth"
                ? new("Signed in, waiting for the network's owner to approve this PC", false, TsFix.Retry, "Check again")
                : new("Signed out of Tailscale", false, TsFix.SignIn, "Sign in"));
            return rows;
        }
        rows.Add(new(c.Account is { } a ? $"Signed in as {a}" : "Signed in", true));
        if (c.BackendState == "Stopped") { rows.Add(new("Not connected (Tailscale is switched off)", false, TsFix.Connect, "Connect")); return rows; }
        if (c.BackendState == "Starting") { rows.Add(new("Connecting…", false, TsFix.Retry, "Check again")); return rows; }
        rows.Add(new(c.Ip is { } ip ? $"Connected · {ip}" : "Connected", true));
        if (c.Tailnet is { } t)
            rows.Add(ownNetwork
                ? new($"On your own network ({t})", true)
                : new($"On {t}'s network", true));
        // What to do next, once Tailscale itself is fine.
        if (friendsWithApp > 0) rows.Add(new(friendsWithApp == 1 ? "A friend with MCserver is here. You're all set." : $"{friendsWithApp} friends with MCserver are here. You're all set.", true));
        else if (peersTotal == 0 || (peersTotal < 0 && peersOnline == 0))
            rows.Add(new("Nobody else is on this network yet. Joining a friend? Paste their invite message in MCserver, or switch to their network.", false, TsFix.SwitchNetwork, "Switch network"));
        else if (peersOnline == 0) rows.Add(new("Your friends' PCs are off right now. They show up here when they're on.", true));
        else if (peersOnline > 0) rows.Add(new("Your friends are on the network, but MCserver isn't open on their PCs. Ask them to open it.", false));
        return rows;
    }

    /// <summary>Run one fix (not Install: the window downloads that with progress). Returns what happened, for a toast.</summary>
    public static async Task<(bool ok, string message)> FixAsync(TsFix fix, TailscaleStatus s, Action<string> openUrl)
    {
        switch (fix)
        {
            case TsFix.StartService:
            {
                var (code, said) = await RunToolAsync("sc.exe", "start Tailscale", 15000);
                if (code == 0 || said.Contains("1056")) return (true, "Tailscale's service is starting.");
                if (code == 5 || said.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
                {
                    // Starting a service needs admin: Windows asks first.
                    try { Process.Start(new ProcessStartInfo("sc.exe", "start Tailscale") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }); return (true, "Starting a Windows service needs an admin's OK: say Yes in the box Windows shows."); }
                    catch { return (false, "Starting Tailscale's service needs an admin. Open the Tailscale app from the Start menu instead."); }
                }
                return (false, "Couldn't start Tailscale's service." + (Says(said) is { } w ? " Windows says: " + w : ""));
            }
            case TsFix.StartApp:
                if (TrayApp() is not { } tray) return (false, "Couldn't find the Tailscale app. Open it from the Start menu.");
                try { Process.Start(new ProcessStartInfo(tray) { UseShellExecute = true }); return (true, "The Tailscale app is starting (its icon is by the clock)."); }
                catch (Exception e) { return (false, "Couldn't open the Tailscale app: " + e.Message); }
            case TsFix.SignIn:
            case TsFix.Connect:
                return await ConnectAsync(s with { BackendState = fix == TsFix.Connect ? "Stopped" : s.BackendState == "Stopped" ? null : s.BackendState }, openUrl);
            case TsFix.SwitchNetwork:
                return await SwitchNetworkAsync(openUrl)
                    ? (true, "Sign in on the page that opened and pick your friend's network.")
                    : (false, "Click the Tailscale icon by the clock, then Switch account and pick your friend's network.");
            default:
                return (true, "Checked again.");
        }
    }

    static async Task<(int code, string said)> RunToolAsync(string exe, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "it took too long"); }
            return (p.ExitCode, ((await e) + " " + (await o)).Trim());
        }
        catch (Exception x) { return (-1, x.Message); }
    }

}

