using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MCserver.Core;

public record TailscaleStatus(bool Installed, bool LoggedIn, string? Ip, string? Hostname, string? Account = null, string? Tailnet = null);
public record Peer(string Name, string? Ip, bool Online, string? Os);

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
            return JsonNode.Parse(text);
        }
        catch { return null; }
    }

    public static async Task<(TailscaleStatus status, List<Peer> peers)> QueryAsync()
    {
        var data = await StatusJsonAsync();
        if (data is null) return (new TailscaleStatus(false, false, null, null), new());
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
                    (string?)p["OS"]));
            }
        }
        return (status, peers);
    }
}

