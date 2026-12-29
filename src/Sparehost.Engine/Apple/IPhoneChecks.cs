namespace Sparehost.Engine.Apple;

/// <summary>What this PC must have for an iPhone, as arithmetic on facts that are passed in.</summary>
public static class IPhoneChecks
{
    /// <summary>The least both tools ask for.</summary>
    public const int LeastMemoryGiB = 16;
    /// <summary>What making one gets from Apple, about.</summary>
    public const long DownloadToMake = 14_000_000_000;
    /// <summary>Making one needs 60 GB more than its download while it works, and some to spare.</summary>
    public const long RoomToMake = 80_000_000_000;

    /// <summary>One sentence when it can't be done on this PC; null when it can.</summary>
    /// <param name="system">Linux: /etc/os-release's ID and VERSION_ID.</param>
    public static string? Refusal(string tool, HostInfo pc, (string? Id, string? Version) system, bool making, long freeBytes)
    {
        if (pc.IsLinux && system.Id == "ubuntu" && Version.TryParse(system.Version, out var version) && version < new Version(25, 4))
            return $"{tool} needs Ubuntu 25.04 or newer. This PC has Ubuntu {system.Version}.";
        // As memory is sold: Linux reports 15.4 for 16.
        if (ResourcePlan.HostGiB(pc.MemoryBytes) is var memory && memory < LeastMemoryGiB)
            return $"An iPhone needs a PC with {LeastMemoryGiB} GB of memory or more. This PC has {memory} GB.";
        if (making && freeBytes < RoomToMake)
            return $"Not enough disk space for a new iPhone: it needs {RoomToMake / 1_000_000_000} GB, and {Math.Max(0, freeBytes) / 1_000_000_000} GB is free.";
        return null;
    }

    /// <summary>Things worth saying that stop nothing.</summary>
    /// <param name="graphics">The names of the graphics cards (asked on Windows only).</param>
    public static IReadOnlyList<string> Warnings(string tool, HostInfo pc, IReadOnlyList<string> graphics)
    {
        var all = new List<string>();
        if (pc.IsLinux && pc.Cores < 8) all.Add($"{tool} asks for 8 or more processor threads; this PC has {pc.Cores}.");
        if (pc.IsWindows && !graphics.Any(name => name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
            all.Add((graphics.Count == 0 ? "Sparehost couldn't read which graphics card this PC has. " : "") + $"Only NVIDIA cards are reported to work with {tool}.");
        return all;
    }
}
