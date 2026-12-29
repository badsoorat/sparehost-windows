namespace Sparehost.Engine;

/// <summary>
/// Picks memory and processor cores for a new machine, and checks this computer's disk. Pure arithmetic: what was measured
/// is passed in (<see cref="For"/> measures it).
/// Memory sizes and the machine's disk are whole GiB, shown as "GB". Free and missing disk space are shown in decimal GB, as
/// file managers show them.
/// </summary>
public sealed class ResourcePlan
{
    public sealed record Size(int MemoryGiB, int Cores);

    public enum MemoryStatus
    {
        /// <summary>The starting size fits.</summary>
        Ok,
        /// <summary>Memory was lowered so all machines together stay within their share.</summary>
        Tight,
        /// <summary>With the other machines, even the least goes over the share. This one still gets the least.</summary>
        OverBudget,
        /// <summary>The least is more than the share even alone: this computer is too small for it.</summary>
        NotEnoughMemory,
    }

    public enum DiskStatus { Ok, Low, NotEnough }

    /// <summary>What one kind of machine starts with, the least it runs with, and the room it needs beside its download.</summary>
    public sealed record Needs(Size Start, int MinimumMemoryGiB, int MinimumCores, int HeadroomGiB, int ComfortableGiB, int DefaultDiskGiB, int MinimumDiskGiB, int MaximumDiskGiB);

    // MARK: Named numbers

    public const long BytesPerGiB = 1_073_741_824, BytesPerGB = 1_000_000_000;
    /// <summary>All machines together, this one included, stay within this share of this computer's memory.</summary>
    public const double HostMemoryShare = 0.6;
    /// <summary>A new machine gets at most this share of this computer's cores (never below the least it needs).</summary>
    public const double HostCoreShare = 0.5;
    /// <summary>A machine's disk only takes space here as it fills.</summary>
    public const int VirtualDiskGiB = 64;

    /// <summary>Ubuntu Desktop: what Canonical asks for (4 GB, 2 cores); the desktop takes about 8 GB once it is added.</summary>
    public static readonly Needs Ubuntu = new(new Size(4, 4), 4, 2, 10, 20, VirtualDiskGiB, 32, 2048);
    /// <summary>Windows 11: the least Microsoft allows is 4 GB, 2 cores and 64 GB. It takes 11 GB once installed; its first updates want the rest.</summary>
    public static readonly Needs Windows = new(new Size(8, 4), 4, 2, 21, 31, VirtualDiskGiB, 64, 2048);

    /// <summary>macOS, in reims-ctl: about 80 GB while it is installed. Its disk takes only what macOS uses.</summary>
    public static readonly Needs MacOS = new(new Size(8, 4), 4, 2, 75, 100, 128, 64, 2048);
    /// <summary>
    /// An iPhone that exists in the person's tool: linking it takes no room here. 8 GB is what the tool itself gives a phone, and
    /// 64 GB the storage it makes one with. The processor is imitated, so it gets more cores than the others.
    /// </summary>
    public static readonly Needs IPhone = new(new Size(8, 8), 8, 4, 0, 0, 64, 64, 64);
    /// <summary>A new iPhone, made by the tool on Windows: about 80 GB while it is made.</summary>
    public static readonly Needs NewIPhone = IPhone with { HeadroomGiB = 75, ComfortableGiB = 100 };

    /// <summary>The needs of a kind of machine. A phone's memory and cores depend on this computer.</summary>
    public static Needs NeedsOf(GuestOS os, HostInfo host) => os switch
    {
        GuestOS.Windows => Windows, GuestOS.MacOS => MacOS, GuestOS.IOS => IPhone,
        // Android 14 with Google Play starts and works in 6 GB; the emulator wants 1.2 times a phone's storage free, plus 2 GB.
        GuestOS.Android => new(new Size(host.MemoryBytes > 9_000_000_000 ? 3 : 2, Math.Min(4, Math.Max(2, host.Cores / 2))), 2, 2, 10, 20, 32, 6, 256),
        _ => Ubuntu,
    };

    // MARK: Result

    public int MemoryGiB { get; }
    public int Cores { get; }
    public int DiskGiB { get; }
    public MemoryStatus Memory { get; }
    public DiskStatus Disk { get; }
    /// <summary>How much more would reach the comfortable amount (Low) or the least (NotEnough); 0 when Ok.</summary>
    public long MissingBytes { get; }
    public long FreeDiskBytes { get; }
    /// <summary>What is still to download (0 when it is already here).</summary>
    public long DownloadBytes { get; }
    readonly int headroomGiB;

    public ResourcePlan(Needs needs, long hostMemoryBytes, int hostCores, long freeDiskBytes, long downloadBytes = 0, int otherMachinesGiB = 0)
    {
        // Cores: the starting number, at least the least, at most half of this computer's (unless the least needs more).
        var coreCap = Math.Max(needs.MinimumCores, (int)(Math.Max(hostCores, 0) * HostCoreShare));
        Cores = Math.Min(Math.Max(needs.Start.Cores, needs.MinimumCores), coreCap);

        var wanted = Math.Max(needs.Start.MemoryGiB, needs.MinimumMemoryGiB);
        var budget = hostMemoryBytes * HostMemoryShare / BytesPerGiB;
        var room = (int)Math.Floor(budget - Math.Max(otherMachinesGiB, 0));
        (MemoryGiB, Memory) =
            wanted <= room ? (wanted, MemoryStatus.Ok)
            : needs.MinimumMemoryGiB <= room ? (room, MemoryStatus.Tight)
            : needs.MinimumMemoryGiB <= budget ? (needs.MinimumMemoryGiB, MemoryStatus.OverBudget)
            : (needs.MinimumMemoryGiB, MemoryStatus.NotEnoughMemory);

        DiskGiB = needs.DefaultDiskGiB;
        FreeDiskBytes = freeDiskBytes;
        DownloadBytes = Math.Max(downloadBytes, 0);
        headroomGiB = needs.HeadroomGiB;
        (Disk, MissingBytes) = CheckDisk(freeDiskBytes, downloadBytes, needs.HeadroomGiB, needs.ComfortableGiB);
    }

    /// <summary>The plan for a new machine on this computer, in this store. <paramref name="otherMachinesGiB"/>: memory of the machines that are on.</summary>
    public static ResourcePlan For(GuestOS os, HostInfo host, Store store, long downloadBytes = 0, int otherMachinesGiB = 0)
    {
        var plan = NeedsOf(os, host);
        var free = DiskSpace.Free(store.Root);
        if (os == GuestOS.Android) plan = plan with { DefaultDiskGiB = NewSizes(os, free).LastOrDefault(size => size <= 32, plan.MinimumDiskGiB) };
        return new(plan, host.MemoryBytes, host.Cores, free, downloadBytes, otherMachinesGiB);
    }

    // MARK: Disk

    /// <summary>The one disk rule for a new machine: disk space is the only limit on how many a computer keeps.</summary>
    public static (DiskStatus Status, long MissingBytes) CheckDisk(long freeBytes, long downloadBytes, int headroomGiB, int comfortableGiB)
    {
        var download = Math.Max(downloadBytes, 0);
        long least = download + headroomGiB * BytesPerGiB, comfortable = download + comfortableGiB * BytesPerGiB;
        return freeBytes < least ? (DiskStatus.NotEnough, least - freeBytes) : freeBytes < comfortable ? (DiskStatus.Low, comfortable - freeBytes) : (DiskStatus.Ok, 0);
    }

    /// <summary>The refusal when this computer's disk can't hold another machine; null when it can.</summary>
    public static string? DiskRefusal(GuestOS os, HostInfo host, long freeBytes, long downloadBytes)
    {
        var needs = NeedsOf(os, host);
        var (status, missing) = CheckDisk(freeBytes, downloadBytes, needs.HeadroomGiB, needs.ComfortableGiB);
        return status != DiskStatus.NotEnough ? null
            : $"Not enough disk space for another virtual machine: {Gb(freeBytes, up: false)} GB free; free at least {Gb(missing, up: true)} GB more.";
    }

    static readonly int[] DesktopSizes = [32, 40, 48, 56, 64, 72, 80, 96, 112, 128, 160, 192, 256, 384, 512, 768, 1024];
    static readonly int[] PhoneSizes = [6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 256];

    /// <summary>What is added has to fit on this computer, with 2 GB to spare.</summary>
    static bool Fits(int size, int over, long freeBytes) => size <= over || (double)(size - over) * BytesPerGiB + 2e9 < freeBytes;

    /// <summary>The least storage a desktop can have.</summary>
    static int LeastDisk(GuestOS os) => (os switch { GuestOS.Windows => Windows, GuestOS.MacOS => MacOS, _ => Ubuntu }).MinimumDiskGiB;

    /// <summary>The storage sizes a new machine can have. A desktop's usual 64 GB is always there (a disk takes only what is used).</summary>
    public static IReadOnlyList<int> NewSizes(GuestOS os, long freeBytes) => os == GuestOS.Android
        ? PhoneSizes.Where(size => size * 1.2 * BytesPerGiB + 2e9 < freeBytes).ToList()
        : os == GuestOS.IOS ? [IPhone.DefaultDiskGiB]
        : DesktopSizes.Where(size => size >= LeastDisk(os) && Fits(size, os == GuestOS.MacOS ? MacOS.DefaultDiskGiB : VirtualDiskGiB, freeBytes)).ToList();

    /// <summary>The storage sizes a machine can be raised to, with the one it has.</summary>
    public static IReadOnlyList<int> RaisedSizes(GuestOS os, int current, long freeBytes) =>
        os == GuestOS.IOS ? [current] : (os == GuestOS.Android ? PhoneSizes : DesktopSizes).Where(size => size > current && Fits(size, current, freeBytes)).Prepend(current).ToList();

    /// <summary>Why a machine can't have that storage; null when it can. Storage only goes up.</summary>
    public static string? StorageRefusal(GuestOS os, int size, int current, long freeBytes)
    {
        if (size == current) return null;
        if (Apple.AppleFeatures.Refusal("storage", os) is { } fixedSize && os == GuestOS.IOS) return fixedSize;
        var least = os == GuestOS.Android ? 6 : LeastDisk(os);
        if (size < least) return $"{(os == GuestOS.Android ? "An Android phone" : os == GuestOS.Windows ? "Windows 11" : os == GuestOS.MacOS ? "macOS" : "Ubuntu")} needs at least {least} GB.";
        if (size < current) return $"Its storage can't go below {current} GB, the size it has. For less, make a new one.";
        return Fits(size, current, freeBytes) ? null : "This computer doesn't have enough free disk space for that.";
    }

    // MARK: Memory of a machine that exists

    /// <summary>
    /// This computer's memory in whole GB, as it is sold: Linux keeps a little back and reports 15.4 for 16, so it is rounded up.
    /// </summary>
    public static int HostGiB(long hostMemoryBytes) => (int)((hostMemoryBytes + BytesPerGiB - 1) / BytesPerGiB);

    /// <summary>What a machine may be given. A desktop: at least 4 GB, and this computer keeps 4 for itself. An Android phone: 2 to half. An iPhone: a desktop's, but at least 8.</summary>
    public static (int Least, int Most) MemoryRange(GuestOS os, long hostMemoryBytes) => os == GuestOS.Android
        ? (2, Math.Max(4, HostGiB(hostMemoryBytes) / 2))
        : os == GuestOS.IOS ? (IPhone.MinimumMemoryGiB, Math.Max(IPhone.MinimumMemoryGiB, HostGiB(hostMemoryBytes) - 4))
        : (4, Math.Max(4, HostGiB(hostMemoryBytes) - 4));

    /// <summary>The sizes Settings offers, with the one it has now whatever that is.</summary>
    public static IReadOnlyList<int> MemoryChoices(GuestOS os, long hostMemoryBytes, int current)
    {
        var (least, most) = MemoryRange(os, hostMemoryBytes);
        int[] sizes = os == GuestOS.Android ? [2, 3, 4, 6, 8] : [4, 6, 8, 10, 12, 16, 20, 24, 32, 48, 64, 96, 128];
        return sizes.Where(size => size >= least && size <= most).Append(current).Distinct().Order().ToList();
    }

    /// <summary>What Sparehost would give it on this computer, with nothing else running.</summary>
    public static int RecommendedMemory(GuestOS os, HostInfo host) => new ResourcePlan(NeedsOf(os, host), host.MemoryBytes, host.Cores, 0).MemoryGiB;

    public static string? MemoryRefusal(Machine machine, int size, long hostMemoryBytes)
    {
        var (least, most) = MemoryRange(machine.Guest, hostMemoryBytes);
        return size >= least && size <= most ? null
            : $"“{machine.Name}” can have {(least == most ? $"only {least}" : $"{least} to {most}")} GB on this computer, which keeps {(machine.IsAndroid ? "the rest" : "4 GB")} for itself.";
    }

    /// <summary>Said when a size leaves this computer little; null when it leaves enough.</summary>
    public static string? MemoryCaution(int memoryGiB, long hostMemoryBytes) =>
        (double)memoryGiB * BytesPerGiB <= hostMemoryBytes * HostMemoryShare ? null
            : $"This computer keeps {Math.Max(0, HostGiB(hostMemoryBytes) - memoryGiB)} GB for itself, so it may slow down while this runs.";

    // MARK: Words

    /// <summary>"4 GB memory, 2 cores, up to 64 GB disk. 52 GB free on this computer."</summary>
    public string Summary => $"{MemoryGiB} GB memory, {Cores} {(Cores == 1 ? "core" : "cores")}, up to {DiskGiB} GB disk. {Gb(FreeDiskBytes, up: false)} GB free on this computer.";
    /// <summary>What it takes to start: the download (if any) and the room to install and run.</summary>
    public long NeededBytes => DownloadBytes + headroomGiB * BytesPerGiB;
    /// <summary>"Needs about 33 GB free to start · 158 GB free on this computer"</summary>
    public string SpaceLine => $"Needs about {Gb(NeededBytes, up: true)} GB free to start · {Gb(FreeDiskBytes, up: false)} GB free on this computer";
    /// <summary>"Needs 35 GB · 158 GB available"</summary>
    public string NeedLine => $"Needs {Gb(NeededBytes, up: true)} GB · {Gb(FreeDiskBytes, up: false)} GB available";
    /// <summary>How much of the free space it takes, 0 to 1.</summary>
    public double SpaceFraction => FreeDiskBytes > 0 ? Math.Min(1, (double)NeededBytes / FreeDiskBytes) : 1;

    /// <summary>One short line about space, only when it is low or too little.</summary>
    public string? DiskWarning => Disk switch
    {
        DiskStatus.Low => $"Free about {Gb(MissingBytes, up: true)} GB more to be comfortable.",
        DiskStatus.NotEnough => $"Free at least {Gb(MissingBytes, up: true)} GB more to make it.",
        _ => null,
    };

    /// <summary>One short line about memory, only when it is tight or too little.</summary>
    public string? MemoryWarning => Memory switch
    {
        MemoryStatus.Tight => $"Memory is tight: it gets {MemoryGiB} GB so this computer keeps enough.",
        MemoryStatus.OverBudget => "Memory is tight: with two running, this computer may slow down.",
        MemoryStatus.NotEnoughMemory => "This computer has too little memory for it.",
        _ => null,
    };

    /// <summary>One word for the space line: Enough, Low or Not enough.</summary>
    public string SpaceWord => Disk switch { DiskStatus.Low => "Low", DiskStatus.NotEnough => "Not enough", _ => "Enough" };

    /// <summary>Whole decimal GB: rounded down for free space (never overstate it), up for missing space (never understate it).</summary>
    static long Gb(long bytes, bool up) => (Math.Max(bytes, 0) + (up ? BytesPerGB - 1 : 0)) / BytesPerGB;
}
