using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Sparehost.Engine;

/// <summary>Versions as the Mac app counts them: 1.2.3, or 1.2.3.4 for a fix, which is newer than 1.2.3 and older than 1.2.4.</summary>
public static partial class UpdateVersion
{
    /// <summary>The running program's, with the fourth number when it has one.</summary>
    public static string Running { get; } = typeof(UpdateVersion).Assembly.GetName().Version is { } version ? version.ToString(version.Revision > 0 ? 4 : 3) : "0.0.0";

    public static bool IsValid(string? text) => text is not null && Shape().IsMatch(text);

    /// <summary>Below 0 when <paramref name="a"/> is older, 0 when they are the same, above 0 when it is newer.</summary>
    public static int Compare(string a, string b)
    {
        var (left, right) = (Numbers(a), Numbers(b));
        for (var i = 0; i < 4; i++) if (left[i] != right[i]) return left[i].CompareTo(right[i]);
        return 0;
    }

    public static bool IsNewer(string version, string than) => Compare(version, than) > 0;

    static int[] Numbers(string text)
    {
        if (!IsValid(text)) throw new Failure($"“{text}” isn't a version of Sparehost.");
        var parts = text.Split('.').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToList();
        while (parts.Count < 4) parts.Add(0);
        return [.. parts];
    }

    // No leading zeros, so one version has one spelling (it is a part of a file's name too).
    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2,3}\z")] private static partial Regex Shape();
}

/// <summary>One .deb in the feed.</summary>
public sealed record UpdatePackage(Uri Address, long Size, string Sha256, byte[] Signature);

/// <summary>
/// update.json, which GitHub's latest release carries (scripts/make-feed.sh writes it):
/// { "format": 1, "version": "0.1.1", "notes": ["…"], "packages": { "arm64": { "url", "size", "sha256", "signature" }, "amd64": … } }
/// The feed itself isn't signed. Whoever could change it can't get anything installed: the package's signature decides.
/// </summary>
public sealed record UpdateFeed(string Version, IReadOnlyList<string> Notes, IReadOnlyDictionary<string, UpdatePackage> Packages)
{
    /// <summary>A package can't be larger than this (packaging/install-update has the same number).</summary>
    public const long MostBytes = 512L << 20;
    const string Unreadable = "Sparehost's list of versions can't be read. Try again later.";

    sealed record File(
        [property: JsonPropertyName("format")] int Format, [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("notes")] List<string>? Notes, [property: JsonPropertyName("packages")] Dictionary<string, Entry>? Packages);
    sealed record Entry(
        [property: JsonPropertyName("url")] string? Url, [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("sha256")] string? Sha256, [property: JsonPropertyName("signature")] string? Signature);

    public static UpdateFeed Parse(string json)
    {
        File? file;
        try { file = JsonSerializer.Deserialize<File>(json); }
        catch (JsonException) { throw new Failure(Unreadable); }
        if (file is not { Format: 1, Packages: { } packages } || !UpdateVersion.IsValid(file.Version)) throw new Failure(Unreadable);
        return new UpdateFeed(file.Version!, file.Notes ?? [], packages.ToDictionary(pair => pair.Key, pair => Package(pair.Value)));
    }

    static UpdatePackage Package(Entry? entry)
    {
        var signature = new byte[64];
        if (entry is not { Url: { } url, Sha256: { Length: 64 } sum, Signature: { } text } || !sum.All(char.IsAsciiHexDigit)
            || !Uri.TryCreate(url, UriKind.Absolute, out var address) || entry.Size is <= 0 or > MostBytes
            || !Convert.TryFromBase64String(text, signature, out var count) || count != 64) throw new Failure(Unreadable);
        return new UpdatePackage(address, entry.Size, sum.ToLowerInvariant(), signature);
    }
}
