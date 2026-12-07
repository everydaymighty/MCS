using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>
/// Gets the outside programs MCserver needs, so friends don't have to.
///  - Java: downloaded from Eclipse Temurin into our own data folder when the
///    Java on PATH is missing or the wrong version. No admin rights needed.
///  - Tailscale: needs its real installer (it adds a network driver), so we
///    download the official installer and open it; the user clicks through.
/// </summary>
public static partial class Deps
{
    const string Adoptium = "https://api.adoptium.net/v3/binary/latest";
    const string TailscaleInstaller = "https://pkgs.tailscale.com/stable/tailscale-setup-latest.exe";

    static readonly Dictionary<int, string> Cache = new();
    static readonly SemaphoreSlim JavaLock = new(1, 1);

    /// <summary>Pre-1.17 → 8, 1.17–1.20.4 → 17, 1.20.5–1.21.x → 21, year versions (26.1+) → 25.</summary>
    public static int RequiredJavaFor(string? mcVersion)
    {
        if (string.IsNullOrEmpty(mcVersion)) return 21;
        var p = mcVersion.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
        int maj = p.ElementAtOrDefault(0), min = p.ElementAtOrDefault(1), patch = p.ElementAtOrDefault(2);
        if (maj >= 26) return 25;
        if (maj < 1 || (maj == 1 && min < 17)) return 8;
        if (maj == 1 && (min < 20 || (min == 20 && patch < 5))) return 17;
        return 21;
    }

    [GeneratedRegex("version\\s+\"(\\d+)(?:\\.(\\d+))?")]
    private static partial Regex JavaVersionRx();

    /// <summary>"openjdk version \"21.0.4\"" → 21, "java version \"1.8.0_421\"" → 8.</summary>
    public static int? ParseJavaMajor(string? text)
    {
        var m = JavaVersionRx().Match(text ?? "");
        if (!m.Success) return null;
        var a = int.Parse(m.Groups[1].Value);
        return a == 1 && m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
    }

    public static async Task<int?> JavaMajorOfAsync(string cmd)
    {
        try
        {
            var psi = new ProcessStartInfo(cmd, "-version")
            {
                RedirectStandardError = true, RedirectStandardOutput = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var outp = p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(15000);
            await p.WaitForExitAsync(cts.Token);
            var text = await err;
            return ParseJavaMajor(text.Length > 0 ? text : await outp);
        }
        catch { return null; }
    }

    public static string LocalJavaPath(int major) => Path.Combine(Paths.Java, $"jre-{major}", "bin", "java.exe");

    /// <summary>
    /// A java command that can run Minecraft needing Java <paramref name="major"/>.
    /// Order: our own downloaded copy → Java on PATH if it's the right version → download now.
    /// </summary>
    public static async Task<string> EnsureJavaAsync(int major, Action<string>? onProgress = null)
    {
        await JavaLock.WaitAsync();
        try
        {
            if (Cache.TryGetValue(major, out var cached)) return cached;
            var local = LocalJavaPath(major);
            if (File.Exists(local) && await JavaMajorOfAsync(local) == major) return Cache[major] = local;

            var onPath = await JavaMajorOfAsync("java");
            var pathOk = onPath is int v && (major == 8 ? v == 8 : v >= major && v < major + 8);
            if (pathOk) return Cache[major] = "java";

            await DownloadJavaAsync(major, onProgress);
            if (await JavaMajorOfAsync(local) != major)
                throw new InvalidOperationException($"Downloaded Java {major}, but it won't run. Try installing Java {major} from https://adoptium.net/ yourself.");
            return Cache[major] = local;
        }
        finally { JavaLock.Release(); }
    }

    static async Task DownloadJavaAsync(int major, Action<string>? onProgress)
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "aarch64" : "x64";
        var url = $"{Adoptium}/{major}/ga/windows/{arch}/jre/hotspot/normal/eclipse";
        Directory.CreateDirectory(Paths.Java);
        var archive = Path.Combine(Paths.Java, $"_download-{major}.zip");
        onProgress?.Invoke($"Downloading Java {major} (about 50 MB, one time only)…");
        await Http.DownloadToAsync(url, archive, pct => onProgress?.Invoke($"Downloading Java {major}… {pct}%"));

        onProgress?.Invoke($"Unpacking Java {major}…");
        var staging = Path.Combine(Paths.Java, $"_unpack-{major}");
        TryDeleteDir(staging);
        try
        {
            using (var zip = ZipFile.OpenRead(archive)) SafePath.SafeExtract(zip, staging);
            var top = Directory.GetDirectories(staging);
            if (top.Length != 1) throw new InvalidDataException("Unexpected Java download layout");
            var dest = Path.Combine(Paths.Java, $"jre-{major}");
            TryDeleteDir(dest);
            Directory.Move(top[0], dest);
        }
        finally
        {
            TryDeleteDir(staging);
            try { File.Delete(archive); } catch { }
        }
        onProgress?.Invoke($"Java {major} is ready.");
    }

    /// <summary>Download Tailscale's official installer and open it. False means: open the download page instead.</summary>
    public static async Task<(bool ok, string? reason)> InstallTailscaleAsync(Action<string>? onProgress = null)
    {
        try
        {
            var dest = Path.Combine(Path.GetTempPath(), "tailscale-setup-latest.exe");
            onProgress?.Invoke("Downloading Tailscale…");
            await Http.DownloadToAsync(TailscaleInstaller, dest, pct => onProgress?.Invoke($"Downloading Tailscale… {pct}%"));
            Process.Start(new ProcessStartInfo(dest) { UseShellExecute = true });
            return (true, null);
        }
        catch (Exception e)
        {
            OpenUrl("https://tailscale.com/download");
            return (false, e.Message);
        }
    }

    public static void OpenUrl(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
