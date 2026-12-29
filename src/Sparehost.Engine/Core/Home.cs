using System.Runtime.InteropServices;

namespace Sparehost.Engine;

// The rules behind Home: how names count up, the order of the cards, the line on top, and space on disk.

/// <summary>Default names count up: "Ubuntu", then "Ubuntu 2", "Ubuntu 3"...</summary>
public static class NameMaker
{
    public static string Unique(string wanted, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(wanted)) return wanted;
        var n = 2;
        while (taken.Contains($"{wanted} {n}")) n++;
        return $"{wanted} {n}";
    }

    /// <summary>A folder name (the machine's ID) from what the person called it: "Work PC" gives "work-pc", then "work-pc-2".</summary>
    public static string Id(string title, IReadOnlySet<string> taken)
    {
        var plain = new System.Text.StringBuilder();
        foreach (var c in title.ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') plain.Append(c);
            else if (plain.Length > 0 && plain[^1] != '-') plain.Append('-');
        var wanted = plain.ToString().Trim('-');
        if (wanted.Length > 40) wanted = wanted[..40].Trim('-');
        if (wanted.Length == 0) wanted = "machine";
        if (!taken.Contains(wanted) && !Store.IsReserved(wanted)) return wanted;
        var n = 2;
        while (taken.Contains($"{wanted}-{n}")) n++;
        return $"{wanted}-{n}";
    }
}

/// <summary>Home's order: most recently used first. Never used: newest made first, then by title.</summary>
public static class HomeOrder
{
    public sealed record Entry(string Name, string Title, DateTimeOffset? LastUsed, DateTimeOffset? Made);

    public static IReadOnlyList<Entry> Sorted(IEnumerable<Entry> entries) =>
        entries.OrderByDescending(e => e.LastUsed ?? e.Made ?? DateTimeOffset.MinValue).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ToList();
}

public static class HomeSummary
{
    /// <summary>"8 virtual machines · 152 GB · 2 running · 149 GB free on this computer" (the running part only while one runs).</summary>
    public static string Line(int count, long usedBytes, long freeBytes, int running = 0)
    {
        var free = $"{Gb(freeBytes)} free on this computer";
        if (count == 0) return free;
        return $"{count} {(count == 1 ? "virtual machine" : "virtual machines")} · {Gb(usedBytes)}{(running > 0 ? $" · {running} running" : "")} · {free}";
    }

    /// <summary>"22 GB"; "0.4 GB" under 1 GB; "5 MB" under 0.1 GB; "0 GB" for nothing. Decimal, as file managers show it.</summary>
    public static string Gb(long bytes)
    {
        var value = Math.Max(bytes, 0) / 1e9;
        if (value is > 0 and < 0.1) return $"{Math.Max(1, (int)Math.Round(value * 1000, MidpointRounding.AwayFromZero))} MB";
        if (value is > 0 and < 1) return FormattableString.Invariant($"{value:0.0} GB");
        return $"{(long)Math.Round(value, MidpointRounding.AwayFromZero)} GB";
    }
}

public static partial class DiskSpace
{
    /// <summary>Free space where this folder is, or will be: the nearest folder above it that exists is asked.</summary>
    public static long Free(string path)
    {
        var probe = Path.GetFullPath(path);
        while (!Directory.Exists(probe) && Path.GetDirectoryName(probe) is { } above) probe = above;
        try { return new DriveInfo(probe).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    /// <summary>What a folder really takes. A disk file can be longer than the space it uses, so blocks are counted, not length.</summary>
    public static long Used(string folder)
    {
        if (!Directory.Exists(folder)) return 0;
        long total = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try { foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options)) total += Allocated(file); }
        catch (IOException) { }   // a file went away meanwhile
        return total;
    }

    static long Allocated(FileInfo file)
    {
        if (OperatingSystem.IsLinux())
        {
            // statx's layout is the same on every kind of processor (stat's is not). 48: how many 512-byte blocks it takes.
            Span<byte> answer = stackalloc byte[256];
            unsafe
            {
                fixed (byte* place = answer)
                    if (statx(-100, file.FullName, 0x100, 0x400, place) == 0) return BitConverter.ToInt64(answer[48..]) * 512;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            // Of a file that is sparse or compressed, what it really takes; of any other, its length.
            var low = GetCompressedFileSizeW(file.FullName, out var high);
            if (low != uint.MaxValue || Marshal.GetLastPInvokeError() == 0) return (long)high << 32 | low;
        }
        try { return file.Length; } catch (IOException) { return 0; }
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int statx(int folder, string path, int flags, uint mask, byte* answer);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetCompressedFileSizeW(string path, out uint high);
}
