using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>Guards for anything that arrives from a zip, a manifest or the network.</summary>
public static partial class SafePath
{
    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.IgnoreCase)]
    private static partial Regex SlugRx();

    /// <summary>Slugs become folder names and arrive over the network, so constrain them hard.</summary>
    public static bool IsSafeSlug(string? slug) =>
        slug is { Length: > 0 and <= 128 } && SlugRx().IsMatch(slug) && !slug.Contains("..");

    /// <summary>Path.Combine that refuses to leave baseDir (absolute paths, "..", drive letters).</summary>
    public static string SafeJoin(string baseDir, string rel)
    {
        var root = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar);
        var cleaned = (rel ?? "").Replace('\\', '/');
        if (cleaned.StartsWith('/') || cleaned.Contains(':'))
            throw new InvalidDataException($"Refusing unsafe path: {rel}");
        var full = Path.GetFullPath(Path.Combine(root, cleaned));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Refusing unsafe path: {rel}");
        return full;
    }

    /// <summary>Extract every file of a zip under destDir, refusing zip-slip entries.</summary>
    public static void SafeExtract(ZipArchive zip, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            var outPath = SafeJoin(destDir, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            entry.ExtractToFile(outPath, overwrite: true);
        }
    }

    /// <summary>
    /// Only Tailscale (100.64.0.0/10, fd7a:115c:a1e0::/48) and loopback peers may talk
    /// to the coordination and world-sync ports, so a stranger on the same Wi-Fi can't.
    /// </summary>
    public static bool IsTrustedPeer(IPAddress? addr)
    {
        if (addr is null) return false;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (IPAddress.IsLoopback(addr)) return true;
        var b = addr.GetAddressBytes();
        if (b.Length == 4) return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        return b.Length == 16 && b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
    }

    public static bool IsTrustedPeer(string? ip) => IPAddress.TryParse(NormalizeIp(ip), out var a) && IsTrustedPeer(a);

    public static string NormalizeIp(string? ip) =>
        Regex.Replace(ip ?? "", "^::ffff:", "", RegexOptions.IgnoreCase);

    public static string IpOf(EndPoint? ep)
    {
        if (ep is not IPEndPoint ip) return "";
        var a = ip.Address.IsIPv4MappedToIPv6 ? ip.Address.MapToIPv4() : ip.Address;
        return a.ToString();
    }
}
