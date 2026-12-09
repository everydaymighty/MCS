namespace MCserver.Core;

/// <summary>
/// 0.9.11: the player's game runs inside a launcher (Prism), not as MCserver's own process, so its crash
/// is found in its files: logs/latest.log and crash-reports/. Watched live for a while after Play, and
/// read again before the next Play in case MCserver was closed when the game stopped.
/// </summary>
public static class GameLogWatch
{
    public static readonly TimeSpan WatchFor = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Every = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The game's log lines and any crash report written after `since`, when they show mod version errors.
    /// Null when there's nothing written since then, or no such errors.
    /// </summary>
    public static List<string>? ReadSince(string gameDir, DateTime sinceUtc)
    {
        var lines = new List<string>();
        try
        {
            var log = Path.Combine(gameDir, "logs", "latest.log");
            if (File.Exists(log) && File.GetLastWriteTimeUtc(log) >= sinceUtc)
                lines.AddRange(LoaderErrors.ReadTail(log).Split('\n'));
            var crashes = Path.Combine(gameDir, "crash-reports");
            if (Directory.Exists(crashes))
                foreach (var f in new DirectoryInfo(crashes).GetFiles("*.txt").Where(f => f.LastWriteTimeUtc >= sinceUtc).OrderByDescending(f => f.LastWriteTimeUtc).Take(2))
                    lines.AddRange(LoaderErrors.ReadTail(f.FullName, 512 * 1024).Split('\n'));
        }
        catch { return null; }
        return lines.Count > 0 && LoaderErrors.Parse(lines).Count > 0 ? lines : null;
    }

    /// <summary>
    /// Watch a game that was just started from this folder. Returns the log once it shows mod version errors
    /// (the loader stops the game there), or null when the game got past loading, the time ran out or it was cancelled.
    /// </summary>
    public static async Task<List<string>?> WatchAsync(string gameDir, DateTime startedUtc, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + WatchFor;
        var log = Path.Combine(gameDir, "logs", "latest.log");
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            try { await Task.Delay(Every, ct); } catch { return null; }
            if (ReadSince(gameDir, startedUtc) is { } bad)
            {
                // Give the loader a moment to finish writing its list.
                try { await Task.Delay(1500, ct); } catch { }
                return ReadSince(gameDir, startedUtc) ?? bad;
            }
            // Past loading: joined a world or a server, so no loader error is coming.
            try
            {
                if (File.Exists(log) && File.GetLastWriteTimeUtc(log) >= startedUtc)
                {
                    var tail = LoaderErrors.ReadTail(log, 256 * 1024);
                    if (tail.Contains("Connecting to ", StringComparison.Ordinal) || tail.Contains("joined the game", StringComparison.Ordinal)) return null;
                }
            }
            catch { }
        }
        return null;
    }
}
