namespace Sparehost.Engine.Android;

/// <summary>
/// Android phones and tablets with Google Play, on Google's own Android Emulator. The emulator and the Androids come from
/// Google's server to this computer, after the person agreed to Google's terms in the New dialog (AndroidOffer).
/// </summary>
public sealed class AndroidKind : IMachineKind
{
    internal static string NoEmulator(bool windows) => $"Google does not offer its Android Emulator for Arm computers running {(windows ? "Windows" : "Linux")} yet, so Android phones can't be made on this computer.";
    internal static string NoAdb(bool windows) => windows ? "Google's Android tools aren't all on this computer any more. Make a new Android phone with New, which downloads them again; then this one starts too."
        : "Android phones need adb. Install it with: sudo apt install adb";
    internal const string NotAgreed = "Google's terms for Android aren't agreed yet: in Sparehost, choose New Virtual Machine, then Android, read them and click Agree. Only a person can.";

    public GuestOS Os => GuestOS.Android;

    public string? Unavailable(HostInfo host) => Problem(host, AndroidSdk.OwnEmulator is not null, () => AndroidHost.Adb is not null, AndroidHost.HypervisorProblem);

    internal static string? Problem(HostInfo host, bool hasOwnEmulator, Func<bool> hasAdb, Func<string?> kvm) =>
        !host.IsLinux && !host.IsWindows ? "Android phones can't be made on this computer yet."
        : host.IsArm64 && !hasOwnEmulator ? NoEmulator(host.IsWindows)
        // On Windows adb is one of Google's packages, downloaded with the emulator.
        : host.IsLinux && !hasAdb() ? NoAdb(windows: false)
        : kvm();

    public IRunningMachine Open(Machine machine, HostServices host) => new AndroidPhone(machine, host);

    /// <summary>The caller holds the machine's setup lock (Store.SetupLock) all the while.</summary>
    public async Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (Unavailable(host.Info) is { } problem) throw new Failure(problem);
        if (request.Offline) throw new Failure("Android comes from Google, so making a phone needs the internet.");
        Store.ValidateName(request.Name);
        var device = request.Device is null ? AndroidEmulator.Devices[0] : AndroidEmulator.Device(request.Device)
            ?? throw new Failure($"No such device: {request.Device}. Devices: {string.Join(", ", AndroidEmulator.Devices.Select(one => one.Name))}.");
        var (least, most) = ResourcePlan.MemoryRange(GuestOS.Android, host.Info.MemoryBytes);
        if (request.MemoryGiB is { } asked && (asked < least || asked > most)) throw new Failure($"--memory must be in {least}...{most}");
        if (request.DiskGiB is < AndroidStorage.LeastGiB or > 256) throw new Failure($"--disk must be in {AndroidStorage.LeastGiB}...256");
        var store = host.Store;
        var directory = store.Directory(request.Name);
        store.Prepare();
        if (store.Exists(request.Name) && store.Load(request.Name) is not { IsAndroid: true, Installed: false }) throw new Failure($"“{request.Name}” already exists. Choose another name.");

        say(Say.Finding("Android"));
        var offer = await AndroidOffer.LoadAsync(host.Info, cancel);
        var version = AndroidEmulator.Pick(offer.Versions, request.Version)
            ?? throw new Failure($"Google has no Android {request.Version} with Google Play for this computer. Versions: {string.Join(", ", offer.Versions.Select(one => one.Name))}.");
        if (offer.Terms(version).Count > 0) throw new Failure(NotAgreed);

        // Google's files and the phones can be on different disks.
        long needs = offer.NeedBytes(version), free = Math.Min(DiskSpace.Free(store.Root), DiskSpace.Free(AndroidSdk.Root));
        if (free <= needs) throw new Failure(FormattableString.Invariant($"Not enough disk space for an Android phone: it needs {needs / 1e9:0} GB, and {free / 1e9:0} GB is free."));
        if (offer.Missing(version) is { Count: > 0 } missing) await AndroidSdk.InstallAsync(missing, say, cancel);

        var fits = AndroidStorage.Most(DiskSpace.Free(store.Root)) ?? throw new Failure("Not enough disk space left for the phone itself. Free at least 10 GB and try again; nothing downloads twice.");
        var plan = ResourcePlan.For(GuestOS.Android, host.Info, store);
        var density = device.Density / 160.0;
        var machine = new Machine
        {
            Name = request.Name, Os = GuestOS.Android, OsVersion = version.Name, OsBuild = version.Api, Device = device.Id, DeviceName = device.Name,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            Cpu = plan.Cores, MemoryGiB = request.MemoryGiB ?? plan.MemoryGiB, DiskGiB = request.DiskGiB ?? fits,
            Width = (int)(device.Width / density), Height = (int)(device.Height / density), Installed = true,
        };
        cancel.ThrowIfCancellationRequested();
        Store.Private(directory);
        new AndroidFolder(directory).Write(AndroidEmulator.Config(device, version, host.Info.IsArm64, machine.MemoryGiB, machine.Cpu, machine.DiskGiB, AndroidHost.Graphics()[0]), version.Api);
        store.Save(machine);
        say($"Android is ready: {device.Name} on Android {version.Name} in “{machine.Name}”.");
    }
}
