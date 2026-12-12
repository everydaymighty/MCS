using System.Diagnostics;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>
/// Runs the Minecraft server as a child process, streams its log, takes
/// console commands, and keeps track of who is online from the join/leave lines.
/// </summary>
public partial class MinecraftServer
{
    Process? _proc;
    bool _starting;
    bool _intentionalStop;
    readonly object _gate = new();
    readonly HashSet<string> _players = new(StringComparer.OrdinalIgnoreCase);

    public string? CurrentSlug { get; private set; }
    public string? CurrentTitle { get; private set; }
    /// <summary>0.9.16: the running pack's memory limit, loader and Minecraft version (for the stats graphs and the TPS command).</summary>
    public int MemoryMb { get; private set; }
    public string? Loader { get; private set; }
    public string? McVersion { get; private set; }
    public bool Ready { get; private set; }
    public bool Running => _proc is not null || _starting;

    public event Action<string>? LogLine;
    /// <summary>(exitCode, intentional)</summary>
    public event Action<int, bool>? Exited;
    public event Action? PlayersChanged;
    public event Action? StateChanged;

    public IReadOnlyList<string> Players { get { lock (_players) return _players.OrderBy(p => p).ToList(); } }

    public async Task StartAsync(string slug, int? memoryMb = null)
    {
        lock (_gate)
        {
            if (_proc is not null || _starting) throw new InvalidOperationException("Server already running");
            _starting = true;
        }
        StateChanged?.Invoke();
        try { await StartInnerAsync(slug, memoryMb); }
        finally { _starting = false; StateChanged?.Invoke(); }
    }

    async Task StartInnerAsync(string slug, int? memoryMb)
    {
        var packDir = Path.Combine(Paths.Packs, slug);
        var meta = Packs.ReadMeta(packDir) ?? throw new InvalidOperationException($"Pack \"{slug}\" isn't installed. Install it first.");
        var mem = memoryMb ?? meta.MemoryMb ?? 4096;
        var launch = meta.Launch ?? new LaunchInfo { Kind = "jar", Jar = meta.ServerJar ?? "server.jar" };
        var launchArgs = ResolveLaunchArgs(launch, packDir);

        var requiredJava = Deps.RequiredJavaFor(meta.McVersion);
        var java = await Deps.EnsureJavaAsync(requiredJava, d => Emit($"[mcserver] {d}"));

        WriteEula(packDir);
        EnsureServerProperties(packDir);
        // Our own mod adds blocks and a dimension, so the server needs it as well as the players.
        try { ClientPack.PlaceOwnMod(Path.Combine(packDir, "mods"), meta); } catch (Exception e) { Emit($"[mcserver] couldn't add the MCserver mod: {e.Message}"); }
        // A live map (BlueMap) only renders once its config accepts Mojang's download: say yes for the host.
        if (BlueMap.IsInstalled(packDir))
        {
            try
            {
                if (BlueMap.AcceptDownload(packDir) is { } did) Emit($"[mcserver] live map: {did}");
                Emit($"[mcserver] live map: http://localhost:{BlueMap.ReadPort(packDir)}/ once the server is up");
            }
            catch (Exception e) { Emit($"[mcserver] couldn't set up the live map (BlueMap): {e.Message}"); }
        }

        Emit($"[mcserver] starting \"{meta.Title ?? slug}\" ({meta.Loader} {meta.McVersion}) with {mem} MB…");
        Emit($"[mcserver] java {requiredJava}: {java}");

        var psi = new ProcessStartInfo(java)
        {
            WorkingDirectory = packDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add($"-Xmx{mem}M");
        psi.ArgumentList.Add($"-Xms{mem / 2}M");
        foreach (var a in launchArgs) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("nogui");

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) HandleLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) HandleLine(e.Data); };
        p.Exited += (_, _) => OnExit(p);
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        _proc = p;
        CurrentSlug = slug;
        CurrentTitle = meta.Title ?? slug;
        MemoryMb = mem; Loader = meta.Loader; McVersion = meta.McVersion;
        _lastCpuAt = default;
        Ready = false;
        _intentionalStop = false;
        lock (_players) _players.Clear();
        PlayersChanged?.Invoke();
    }

    void OnExit(Process p)
    {
        var code = 0;
        try { code = p.ExitCode; } catch { }
        var intentional = _intentionalStop;
        Emit($"[mcserver] exited with code {code}{(intentional ? "" : " (unexpected)")}");
        if (!intentional && code != 0)
            Emit("[mcserver] ⚠ The server stopped unexpectedly. Check the log above. Common causes: wrong Java version, a mod crash, missing dependencies, or port 25565 already in use.");
        _proc = null;
        CurrentSlug = null;
        CurrentTitle = null;
        Ready = false;
        lock (_players) _players.Clear();
        PlayersChanged?.Invoke();
        StateChanged?.Invoke();
        Exited?.Invoke(code, intentional);
    }

    /// <summary>save-all, then stop, then wait for the process (hard kill after 30 s).</summary>
    public async Task StopAsync()
    {
        var local = _proc;
        if (local is null) return;
        _intentionalStop = true;
        SendCommand("save-all");
        await Task.Delay(2000);
        SendCommand("stop");
        var exited = local.WaitForExitAsync();
        if (await Task.WhenAny(exited, Task.Delay(30_000)) != exited)
        {
            try { local.Kill(entireProcessTree: true); } catch { }
        }
        // Give the Exited handler a moment to run.
        for (int i = 0; i < 20 && _proc == local; i++) await Task.Delay(100);
    }

    // ------------------------------------------------------------------ 0.9.16: live backups and stats

    TaskCompletionSource<bool>? _saved;
    TimeSpan _lastCpu;
    DateTime _lastCpuAt;

    /// <summary>
    /// Get the world safe to copy while the server runs: stop autosaving, flush everything to disk and wait
    /// for "Saved the game". Call ResumeSaves when the copy is done (always, even when this returns false).
    /// </summary>
    public async Task<bool> PauseSavesAsync(TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _saved = tcs;
        try
        {
            if (!SendCommand("save-off") || !SendCommand("save-all flush")) return false;
            return await Task.WhenAny(tcs.Task, Task.Delay(timeout)) == tcs.Task;
        }
        finally { _saved = null; }
    }

    public void ResumeSaves() => SendCommand("save-on");

    /// <summary>The server's memory (working set) and CPU use since the last call, as % of the whole PC. Null when it isn't running.</summary>
    public (long ramBytes, double cpuPct)? Sample()
    {
        var p = _proc;
        if (p is null) return null;
        try
        {
            p.Refresh();
            var now = DateTime.UtcNow;
            var cpu = p.TotalProcessorTime;
            double pct = 0;
            if (_lastCpuAt != default && now > _lastCpuAt)
                pct = (cpu - _lastCpu).TotalMilliseconds / ((now - _lastCpuAt).TotalMilliseconds * Environment.ProcessorCount) * 100;
            _lastCpu = cpu; _lastCpuAt = now;
            return (p.WorkingSet64, Math.Clamp(pct, 0, 100));
        }
        catch { return null; }
    }

    public bool SendCommand(string line)
    {
        var p = _proc;
        if (p is null) return false;
        try { p.StandardInput.WriteLine(line); p.StandardInput.Flush(); return true; }
        catch { return false; }
    }

    public static string[] ResolveLaunchArgs(LaunchInfo launch, string packDir)
    {
        if (launch.Kind == "jar")
        {
            var jar = launch.Jar ?? "server.jar";
            if (!File.Exists(Path.Combine(packDir, jar))) throw new FileNotFoundException($"Server JAR missing at {Path.Combine(packDir, jar)}");
            return new[] { "-jar", jar };
        }
        if (launch.Kind == "args" && launch.Base is { } b)
        {
            var rel = $"{b}/win_args.txt";
            if (!File.Exists(Path.Combine(packDir, b, "win_args.txt")))
                throw new FileNotFoundException($"Launch args file missing at {rel}. The {(b.Contains("neoforge") ? "NeoForge" : "Forge")} install may be incomplete — try reinstalling the pack.");
            return new[] { "@" + rel };
        }
        throw new InvalidDataException($"Unknown launch kind: {launch.Kind}");
    }

    [GeneratedRegex(@"Done \([0-9.]+s\)!")] private static partial Regex DoneRx();
    [GeneratedRegex(@"\]: (?:\[[^\]]*\] )?([A-Za-z0-9_]{2,16}) joined the game")] private static partial Regex JoinRx();
    [GeneratedRegex(@"\]: (?:\[[^\]]*\] )?([A-Za-z0-9_]{2,16}) left the game")] private static partial Regex LeftRx();

    void HandleLine(string line)
    {
        if (_saved is { } saved && line.Contains("Saved the game")) saved.TrySetResult(true);
        if (!Ready && DoneRx().IsMatch(line))
        {
            Ready = true;
            Emit("[mcserver] ✓ server is ready for players");
            StateChanged?.Invoke();
        }
        var j = JoinRx().Match(line);
        if (j.Success) { lock (_players) _players.Add(j.Groups[1].Value); PlayersChanged?.Invoke(); }
        var l = LeftRx().Match(line);
        if (l.Success) { lock (_players) _players.Remove(l.Groups[1].Value); PlayersChanged?.Invoke(); }
        Emit(line);
    }

    void Emit(string line) => LogLine?.Invoke(line);

    static void WriteEula(string packDir) => File.WriteAllText(Path.Combine(packDir, "eula.txt"),
        "# Mojang EULA accepted via MCserver — by using this app you agree to https://aka.ms/MinecraftEULA\neula=true\n");

    static void EnsureServerProperties(string packDir)
    {
        var path = Path.Combine(packDir, "server.properties");
        if (File.Exists(path)) return;
        File.WriteAllText(path, string.Join("\n",
            "server-port=25565", "online-mode=true", "enable-rcon=false",
            "motd=An MCserver-hosted pack", "max-players=10", "view-distance=10",
            "difficulty=normal", "gamemode=survival", ""));
    }
}
