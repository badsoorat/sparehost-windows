namespace Sparehost.Engine;

public sealed partial class Machine
{
    /// <summary>What its tab and card say: the name it was given, else its system ("Ubuntu", "Windows 11", "Android phone").</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Title => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Guest switch
    {
        GuestOS.Ubuntu => UbuntuName.Title,
        GuestOS.Windows => WindowsName.Title,
        GuestOS.Android => IsTablet ? "Android tablet" : "Android phone",
        GuestOS.IOS => DeviceName?.StartsWith("iPad", StringComparison.Ordinal) == true ? "iPad" : "iPhone",
        _ => Name == "default" ? "macOS" : Name,
    };

    /// <summary>"Ubuntu 26.04 LTS", "Windows 11 26H2", "Android 14"; null before the version is known.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? VersionTitle => Guest switch
    {
        GuestOS.Windows => WindowsName.Full(OsBuild),
        GuestOS.Ubuntu => OsVersion is { } version ? UbuntuName.Full(version) : null,
        GuestOS.Android => OsVersion is { } version ? $"Android {version}" : null,
        GuestOS.IOS => OsVersion is { } version ? $"iOS {version}" : null,
        _ => OsVersion is { } version ? $"macOS {version}" : null,
    };

    /// <summary>Google's tablets have "tablet" in their model's name ("pixel_tablet"); no phone does.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTablet => Device?.Contains("tablet", StringComparison.OrdinalIgnoreCase) == true;
}

public static class UbuntuName
{
    public const string Title = "Ubuntu";

    /// <summary>Every April of an even year is a long-term release.</summary>
    public static bool IsLTS(string version)
    {
        var parts = version.Split('.');
        return parts.Length >= 2 && int.TryParse(parts[0], out var year) && int.TryParse(parts[1], out var month) && year % 2 == 0 && month == 4;
    }

    /// <summary>"Ubuntu 26.04 LTS" from "26.04" or "26.04.1".</summary>
    public static string Full(string? version) => string.IsNullOrEmpty(version) ? Title : $"{Title} {version}{(IsLTS(version) ? " LTS" : "")}";
}

/// <summary>"Windows 11 26H2" from a build number such as "26300.9457".</summary>
public static class WindowsName
{
    public const string Title = "Windows 11";
    static readonly Dictionary<int, string> Releases = new()
    {
        [22000] = "21H2", [22621] = "22H2", [22631] = "23H2", [26100] = "24H2", [26200] = "25H2", [26300] = "26H2", [28000] = "26H1",
    };

    public static string Full(string? build) =>
        build is not null && int.TryParse(build.Split('.')[0], out var major) && Releases.TryGetValue(major, out var release) ? $"{Title} {release}" : Title;
}

/// <summary>The name of a kind of machine's system, as progress lines and messages say it.</summary>
public static class SystemName
{
    public static string Of(GuestOS os) => os switch
    {
        GuestOS.Ubuntu => "Ubuntu", GuestOS.Windows => "Windows", GuestOS.Android => "Android", GuestOS.IOS => "iOS", _ => "macOS",
    };
}

public sealed partial class Store
{
    /// <summary>
    /// The machine a command means when it names none: "default" if it is there, else the first by name, else "default".
    /// </summary>
    public string DefaultName => Exists("default") ? "default" : All().FirstOrDefault()?.Name ?? "default";
}
