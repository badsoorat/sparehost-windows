using System.Runtime.InteropServices;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// An Ubuntu release Sparehost can make a machine from: Canonical's own ready-made disk ("cloud image"), which starts as it
/// is, with no installer to click through. Sparehost downloads it from Canonical, checks it against Canonical's list of
/// SHA-256 sums, and its first start adds the desktop (UbuntuSetup).
/// </summary>
/// <param name="Version">"26.04"</param>
/// <param name="TypicalBytes">About what the download weighs, for the space check before Canonical's server says so exactly.</param>
public sealed record UbuntuRelease(string Version, long TypicalBytes)
{
    /// <summary>The newest first: a new machine gets the first unless another is chosen.</summary>
    public static readonly IReadOnlyList<UbuntuRelease> All = [new("26.04", 930_000_000), new("24.04", 625_000_000)];
    public static UbuntuRelease Newest => All[0];

    public static UbuntuRelease Named(string? version) => version is null or "" ? Newest
        : All.FirstOrDefault(release => release.Version == version)
          ?? throw new Failure($"Sparehost makes Ubuntu {string.Join(" or ", All.Select(release => release.Version))}, not {version}.");

    /// <summary>"Ubuntu 26.04 LTS"</summary>
    public string Title => FullName(Version);

    public string FileName(bool arm64) => $"ubuntu-{Version}-server-cloudimg-{(arm64 ? "arm64" : "amd64")}.img";
    string Folder => $"https://cloud-images.ubuntu.com/releases/{Version}/release/";
    public Uri Image(bool arm64) => new(Folder + FileName(arm64));
    /// <summary>Canonical's list of sums for that folder: "&lt;64 hex digits&gt; *&lt;file name&gt;" a line.</summary>
    public Uri Sums => new(Folder + "SHA256SUMS");

    /// <summary>
    /// Its name in the cache: the release and the start of its sum, since Canonical renews a release's disk every few weeks
    /// under the same name ("Ubuntu-26.04-7fd0f52ad740.qcow2").
    /// </summary>
    public string CacheName(string checksum) => $"Ubuntu-{Version}-{checksum[..12]}.qcow2";

    /// <summary>Every April of an even year is a long-term release.</summary>
    public static bool IsLts(string version)
    {
        var parts = version.Split('.');
        return parts.Length >= 2 && int.TryParse(parts[0], out var year) && int.TryParse(parts[1], out var month) && year % 2 == 0 && month == 4;
    }

    /// <summary>"Ubuntu 26.04 LTS" from "26.04" or "26.04.1"; "Ubuntu" from nothing.</summary>
    public static string FullName(string? version) => string.IsNullOrEmpty(version) ? "Ubuntu" : $"Ubuntu {version}{(IsLts(version) ? " LTS" : "")}";

    /// <summary>Over a secure connection, on Canonical's server for these disks (its redirects stay on it).</summary>
    public static bool IsCanonicals(Uri address) => address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.Host.Equals("cloud-images.ubuntu.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>The sum Canonical lists for this file: lower-case hex, 64 digits. Null when the list doesn't name the file.</summary>
    public static string? Checksum(string fileName, string sums)
    {
        foreach (var line in sums.Split('\n', StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || parts[1].TrimStart('*') != fileName) continue;
            var sum = parts[0].ToLowerInvariant();
            if (sum.Length == 64 && sum.All(char.IsAsciiHexDigit)) return sum;
        }
        return null;
    }
}
