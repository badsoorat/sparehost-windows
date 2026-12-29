using System.Text.RegularExpressions;

namespace Sparehost.Engine.Android;

/// <summary>
/// An Android phone's own files: machines/NAME/avd/. Its storage is made at its first start and can go up once later, by
/// joining one added disk to it: Android joins added storage only once and never gives any back.
/// </summary>
public sealed partial class AndroidFolder(string machine)
{
    public string Machine => machine;
    public string Home => Path.Combine(machine, "avd");
    public string Avd => Path.Combine(Home, AndroidEmulator.Avd + ".avd");
    public string Config => Path.Combine(Avd, "config.ini");
    string PortFile => Path.Combine(Home, "port");

    /// <summary>The console port it got at its first start; its name for adb comes from it.</summary>
    public int? Port
    {
        get => int.TryParse(Text(PortFile)?.Trim(), out var port) ? port : null;
        set => File.WriteAllText(PortFile, $"{value}\n");
    }

    /// <summary>The ports the other Android phones keep.</summary>
    public static IReadOnlySet<int> OtherPorts(Store store, string name) =>
        store.All().Where(other => other.IsAndroid && other.Name != name).Select(other => new AndroidFolder(store.Directory(other.Name)).Port).OfType<int>().ToHashSet();

    public void Write(string config, string api)
    {
        Store.Private(Home);
        Store.Private(Avd);
        File.WriteAllText(Config, config);
        WritePointer(api);
    }

    /// <summary>
    /// The emulator finds a phone through this small file, which holds its full path: written again at each start, so a moved or
    /// restored machine still works.
    /// </summary>
    public void WritePointer(string api) =>
        File.WriteAllText(Path.Combine(Home, AndroidEmulator.Avd + ".ini"), $"avd.ini.encoding=UTF-8\npath={Avd}\npath.rel=avd/{AndroidEmulator.Avd}.avd\ntarget=android-{api}\n");

    internal static string? Text(string file)
    {
        try { return File.ReadAllText(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // MARK: Storage

    /// <summary>
    /// The added disk: an empty file of its full size that takes no space; what the phone writes goes into a .qcow2 the emulator
    /// makes beside it. The phone has it from its next start on once this file is here.
    /// </summary>
    public string Added => Path.Combine(Avd, "sparehost-storage.img");
    /// <summary>Written once Android has joined it; holds Android's own name for it. Joining erases a disk, so never again after this.</summary>
    string Joined => Path.Combine(Avd, "sparehost-storage.joined");
    public bool HasStarted => File.Exists(Path.Combine(Avd, "userdata-qemu.img"));
    public bool HasAdded => File.Exists(Added);
    /// <summary>What Android's own disk was made with, in GB.</summary>
    public int? OwnDiskGiB => Text(Config) is { } config ? AndroidStorage.OwnDiskGiB(config) : null;
    /// <summary>What it really has now: its own disk and the added one.</summary>
    public int? DiskGiB => OwnDiskGiB is { } own ? own + (HasAdded ? AddedGiB() : 0) : null;

    int AddedGiB() => (int)(new FileInfo(Added).Length / ResourcePlan.BytesPerGiB);

    /// <summary>Makes the added disk, before the start that brings it.</summary>
    internal void AddStorage(int gigabytes)
    {
        var fresh = Added + ".new";
        try
        {
            using (var file = File.Create(fresh))
            {
                // Windows gives a file all its space at once, unless it is told not to.
                if (OperatingSystem.IsWindows()) Qemu.PcProcess.MakeSparse(file.SafeFileHandle);
                file.SetLength(gigabytes * ResourcePlan.BytesPerGiB);
            }
            File.Move(fresh, Added);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { throw new Failure("Couldn't make the added storage. Check the free disk space and try again."); }
    }

    /// <summary>
    /// Once Android runs: joins the added disk to its internal storage the first time, and moves the phone's files there.
    /// Whatever didn't finish goes on at the next start.
    /// </summary>
    internal async Task JoinStorageAsync(AdbLine adb, Action<string> log, CancellationToken cancel)
    {
        if (!HasAdded) return;
        async Task<string?> VolumeAsync(int tries)
        {
            for (var i = 0; i < tries; i++)
            {
                if (i > 0) await Task.Delay(1000, cancel);
                if (AndroidStorage.JoinedVolume((await adb.ShellAsync("sm list-volumes private", 60, cancel)).Text) is { } id) return id;
            }
            return null;
        }
        var volume = await VolumeAsync(10);
        if (volume is null && !File.Exists(Joined))
        {
            // Joining erases the disk. One that Android knows already, only not ready yet, is left alone.
            var volumes = (await adb.ShellAsync("sm list-volumes private", 60, cancel)).Text;
            if (!volumes.Contains("private mounted") || AndroidStorage.HasAddedVolume(volumes)) { log("Android: the added storage isn't ready yet. It is used from the next start."); return; }
            if (AndroidStorage.AddedDisk((await adb.ShellAsync("dumpsys mount", 60, cancel)).Text, AddedGiB()) is not { } disk) { log("Android: the added storage isn't there yet."); return; }
            await adb.ShellAsync($"sm partition {disk} private", 120, cancel);
            volume = await VolumeAsync(20);
        }
        if (volume is null) { log("Android: the added storage didn't join. Shut the phone down and start it again."); return; }
        if (!File.Exists(Joined))
        {
            File.WriteAllText(Joined, volume + "\n");
            log("Android: the added storage joined.");
        }
        if ((await adb.ShellAsync("sm get-primary-storage-uuid", 60, cancel)).Text == volume) return;
        var moved = (await adb.ShellAsync($"pm move-primary-storage {volume}", 1800, cancel)).Text;
        log(moved.Contains("Success") ? "Android: the phone's files are on the added storage now." : $"Android: the phone's files stay where they were. {moved}");
    }
}

/// <summary>The rules for a phone's storage, and Android's own words about disks.</summary>
public static partial class AndroidStorage
{
    public const int LeastGiB = 6;

    /// <summary>
    /// Why this phone can't have that much storage (whole GB); null when it can. Settings and `sparehost set NAME storage` ask
    /// here before they write diskGiB; the phone gets it at its next start.
    /// </summary>
    public static string? Refusal(Store store, Machine machine, int size)
    {
        var folder = new AndroidFolder(store.Directory(machine.Name));
        return Refusal(size, machine.DiskGiB, folder.OwnDiskGiB, folder.HasStarted, folder.HasAdded, DiskSpace.Free(folder.Machine));
    }

    internal static string? Refusal(int size, int current, int? own, bool hasStarted, bool hasAdded, long freeBytes)
    {
        const string full = "This computer doesn't have enough free disk space for that.";
        if (size == current) return null;
        if (hasAdded) return $"Its storage was raised once already, to {current} GB, and Android joins added storage only once. For more, make a new phone.";
        if (own is not { } made) return "This phone's settings file is missing.";
        if (size < LeastGiB) return $"An Android phone needs at least {LeastGiB} GB.";
        if (!hasStarted) return FitsNew(size, freeBytes) ? null : full;
        if (size < made) return $"Its storage can't go below {made} GB, the size it was made with: Android can't give storage back. For less, make a new phone.";
        return size == made || FitsRaised(size, made, freeBytes) ? null : full;
    }

    /// <summary>The sizes to offer in Settings. One size: it can't change (it was raised already, or there is no room).</summary>
    public static IReadOnlyList<int> Choices(Store store, Machine machine)
    {
        var folder = new AndroidFolder(store.Directory(machine.Name));
        if (folder.HasAdded || folder.OwnDiskGiB is not { } own) return [machine.DiskGiB];
        var free = DiskSpace.Free(folder.Machine);
        return (folder.HasStarted ? ResourcePlan.RaisedSizes(GuestOS.Android, own, free) : ResourcePlan.NewSizes(GuestOS.Android, free)).Append(machine.DiskGiB).Distinct().Order().ToList();
    }

    /// <summary>Google's emulator wants 1.2 times the whole of a new phone's storage free before its first start.</summary>
    internal static bool FitsNew(int size, long freeBytes) => size * 1.2 * ResourcePlan.BytesPerGiB + 2e9 < freeBytes;
    /// <summary>More storage for a phone that has started: what is added has to fit, with 2 GB to spare.</summary>
    internal static bool FitsRaised(int size, int own, long freeBytes) => (double)(size - own) * ResourcePlan.BytesPerGiB + 2e9 < freeBytes;
    /// <summary>The most a new phone's storage is by itself: 32 GB, or less when the disk is fuller. Null: not even the smallest fits.</summary>
    internal static int? Most(long freeBytes) => ResourcePlan.NewSizes(GuestOS.Android, freeBytes).Where(size => size <= 32).Cast<int?>().LastOrDefault();

    /// <summary>The size of Android's own disk, from config.ini.</summary>
    internal static int? OwnDiskGiB(string config) =>
        AndroidEmulator.Values(config).TryGetValue("disk.dataPartition.size", out var size) && size.EndsWith("G", StringComparison.OrdinalIgnoreCase) && int.TryParse(size[..^1], out var own) ? own : null;

    /// <summary>Android's name for a disk joined to its internal storage, from `sm list-volumes private`: "private:253,82 mounted ID".</summary>
    internal static string? JoinedVolume(string list) =>
        list.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words is [var volume, "mounted", var id] && volume.StartsWith("private:", StringComparison.Ordinal) && Guid.TryParse(id, out _)).Select(words => words[2]).FirstOrDefault();
    /// <summary>Whether Android has a joined disk at all, ready or not.</summary>
    internal static bool HasAddedVolume(string list) => list.Contains("private:", StringComparison.Ordinal);
    /// <summary>
    /// The added disk, from `dumpsys mount`: "disk:253,80". It is known by its size: the emulator can bring a disk of its own that
    /// looks the same (an empty memory card of 1 GB), and joining erases. Null when it isn't there, or two have that size.
    /// </summary>
    internal static string? AddedDisk(string mount, int gigabytes) =>
        DiskPattern().Matches(mount).Where(match => match.Groups[2].Value == $"{gigabytes * ResourcePlan.BytesPerGiB}").Select(match => match.Groups[1].Value).ToList() is [var only] ? only : null;

    [GeneratedRegex(@"DiskInfo\{(disk:\d+,\d+)\}:\s+flags=\S*ADOPTABLE\S*\s+size=(\d+)")] private static partial Regex DiskPattern();
}
