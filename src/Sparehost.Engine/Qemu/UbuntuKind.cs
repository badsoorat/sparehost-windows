namespace Sparehost.Engine.Qemu;

/// <summary>Ubuntu machines: made from Canonical's ready-made disk, which sets itself up at its first start (UbuntuSetup).</summary>
public sealed class UbuntuKind : IMachineKind
{
    /// <summary>What a new machine gets unless `create` says otherwise, as on the Mac.</summary>
    public const int DefaultCpus = 4, DefaultMemoryGiB = 4, DefaultDiskGiB = 64, DefaultWidth = 1440, DefaultHeight = 900;
    public const int MinimumCpus = 2, MinimumMemoryGiB = 3, MinimumDiskGiB = 32;
    /// <summary>Room it takes beside its download: the desktop, the browser, and air to run.</summary>
    const long HeadroomBytes = 10 * QemuImage.GiB;
    /// <summary>No step of the first start is quiet for this long (the longest, the browser's own download, takes minutes).</summary>
    static readonly TimeSpan Patience = TimeSpan.FromMinutes(25);

    public GuestOS Os => GuestOS.Ubuntu;
    public string? Unavailable(HostInfo host) => QemuHost.Problem("Ubuntu", host);
    public IRunningMachine Open(Machine machine, HostServices host) => new UbuntuMachine(machine, host);

    /// <summary>The caller holds the machine's setup lock (Store.SetupLock) all the while.</summary>
    public async Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (Unavailable(host.Info) is { } problem) throw new Failure(problem);
        if (request.Offline) throw new Failure("Ubuntu's first start downloads its desktop, so it needs the internet.");
        var release = UbuntuRelease.Named(request.Version);
        var store = host.Store;
        var machine = Plan(request, release, host.Info);
        var folder = store.Directory(request.Name);
        Private.Folder(store.Root);
        if (Directory.Exists(folder))
        {
            // Only an unfinished Ubuntu of this name is made again, from the start.
            if (!store.Exists(request.Name) || store.Load(request.Name) is not { IsUbuntu: true, Installed: false }) throw new Failure($"“{request.Name}” already exists. Choose another name.");
            Files.DeleteFolder(folder);
        }

        var (image, turn) = await DiskAsync(release, host, say, cancel);
        say($"Installing Ubuntu {release.Version} in “{request.Name}”: {machine.Cpu} cores, {machine.MemoryGiB} GB memory.");
        try { await InstallAsync(machine, folder, image, turn, host, say, cancel); }
        catch
        {
            turn.Dispose();
            // Nothing half-made stays. Canonical's disk does, so the next try doesn't download it again.
            try { Files.DeleteFolder(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        if (!request.KeepInstaller && FileLock.Attempt(LockFor(image)) is { } free)
            using (free) { Files.Delete(image); Files.Delete(LockFor(image)); say("Deleted Canonical's disk; it was only needed to install."); }
        say(Say.Installed("Ubuntu"));
    }

    internal static Machine Plan(CreateRequest request, UbuntuRelease release, HostInfo host)
    {
        Store.ValidateName(request.Name);
        static int In(string option, int? asked, int usual, int least, int most) =>
            asked is { } value ? value >= least && value <= most ? value : throw new Failure($"--{option} must be in {least}...{most}") : usual;
        var cores = Math.Max(MinimumCpus, host.Cores);
        return new Machine
        {
            Name = request.Name, Os = GuestOS.Ubuntu, OsVersion = release.Version, Network = true, Scale = 1,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            Cpu = In("cpus", request.Cpus, Math.Min(DefaultCpus, cores), MinimumCpus, cores),
            MemoryGiB = In("memory", request.MemoryGiB, DefaultMemoryGiB, MinimumMemoryGiB, Math.Max(DefaultMemoryGiB, ResourcePlan.HostGiB(host.MemoryBytes))),
            DiskGiB = In("disk", request.DiskGiB, DefaultDiskGiB, MinimumDiskGiB, 2048),
            Width = In("width", request.Width, DefaultWidth, 800, 3840),
            Height = In("height", request.Height, DefaultHeight, 600, 2160),
        };
    }

    // MARK: Canonical's disk

    static string LockFor(string image) => image + ".lock";

    /// <summary>
    /// Canonical's disk for this computer, in the cache and checked against Canonical's sum: used again, continued or
    /// downloaded. It comes with its lock, so that another setup that is done with it can't delete it before it is copied.
    /// </summary>
    static async Task<(string File, IDisposable Turn)> DiskAsync(UbuntuRelease release, HostServices host, Action<string> say, CancellationToken cancel)
    {
        var arm64 = host.Info.IsArm64;
        var download = new Download("Ubuntu", "Ubuntu disk", UbuntuRelease.IsCanonicals);
        say(Say.Finding($"Ubuntu {release.Version}"));
        var sums = await download.TextAsync(release.Sums, cancel) ?? throw new Failure("Canonical's server didn't answer. Check this computer's internet connection, then try again.");
        var sum = UbuntuRelease.Checksum(release.FileName(arm64), sums) ?? throw new Failure($"Canonical's list has no {release.Title} for {(arm64 ? "Arm64" : "x64")} now. Try again later.");

        var cache = host.Store.CacheFolder;
        Private.Folder(cache);
        var file = Path.Combine(cache, release.CacheName(sum));
        var have = File.Exists(file) ? release.TypicalBytes : File.Exists(file + ".part") ? new FileInfo(file + ".part").Length : 0;
        if (DiskRefusal(new DriveInfo(cache).AvailableFreeSpace, Math.Max(0, release.TypicalBytes - have)) is { } refusal) throw new Failure(refusal);

        FileLock? turn;
        var waiting = false;
        while ((turn = FileLock.Attempt(LockFor(file))) == null)
        {
            if (!waiting) say("Waiting for the other setup's download of Ubuntu…");
            waiting = true;
            await Task.Delay(2000, cancel);
        }
        try
        {
            if (File.Exists(file))
            {
                say(Say.Checking("Ubuntu disk"));
                if (await Download.Sha256Async(file, cancel) == sum) { say("Using the cached Ubuntu disk."); return (file, turn); }
                Files.Delete(file);
            }
            await download.RunAsync(release.Image(arm64), file, sum, "The download didn't match Canonical's checksum, so it was deleted. Try again.",
                say, (done, total) => say(Say.Downloading("Ubuntu", done, total)), cancel);
            return (file, turn);
        }
        catch { turn.Dispose(); throw; }
    }

    /// <summary>Null when the disk can hold another machine; sizes in GB as the computer shows them (1,000,000,000 bytes).</summary>
    internal static string? DiskRefusal(long freeBytes, long downloadBytes)
    {
        var missing = downloadBytes + HeadroomBytes - freeBytes;
        return missing <= 0 ? null : $"Not enough disk space for another virtual machine: {freeBytes / 1_000_000_000} GB free; free at least {(missing + 999_999_999) / 1_000_000_000} GB more.";
    }

    // MARK: The first start

    static async Task InstallAsync(Machine machine, string folder, string image, IDisposable turn, HostServices host, Action<string> say, CancellationToken cancel)
    {
        Private.Folder(folder);
        host.Store.Save(machine);
        // Held while anything uses the disk, as when it runs.
        using var use = FileLock.Attempt(host.Store.RuntimeLock(machine.Name)) ?? throw new Failure("VM is already running");
        string At(string name) => Path.Combine(folder, name);

        // Canonical's disk as it is, then as long as asked for: it takes only what is used.
        await using (var from = File.OpenRead(image))
        await using (var to = File.Open(At(UbuntuMachine.Disk), Private.NewFile)) await from.CopyToAsync(to, 1 << 20, cancel);
        turn.Dispose();
        if (QemuImage.VirtualSize(At(UbuntuMachine.Disk)) is not { } size || size > machine.DiskGiB * QemuImage.GiB)
            throw new Failure($"Canonical's disk is larger than the {machine.DiskGiB} GB asked for.");
        await QemuImage.GrowAsync(At(UbuntuMachine.Disk), machine.DiskGiB, cancel);
        var firmware = QemuHost.FindFirmware(host.Info.IsArm64)!;
        UbuntuMachine.CopyNotes(firmware, At(UbuntuMachine.FirmwareNotes));
        var setup = new UbuntuSetup(UbuntuSetup.AccountFor(machine.Name), machine.DisplayName ?? machine.Name, UbuntuSetup.HostnameFor(machine.Name), QemuHost.LinuxTimeZone);
        await using (var seed = File.Open(At(UbuntuMachine.Seed), Private.NewFile))
            await seed.WriteAsync(FatImage.Make(setup.Files($"sparehost-{Guid.NewGuid()}"), UbuntuSetup.DiskLabel), cancel);
        await using (File.Open(At(UbuntuMachine.SerialLog), Private.NewFile)) { }

        var sockets = QemuHost.NewSocketFolder(host.Store);
        var command = UbuntuMachine.Command(machine, host.Info.IsArm64, firmware, sockets, QemuHost.IsNested) with
        {
            Accelerator = QemuHost.Accelerator, Seed = UbuntuMachine.Seed, ProgressLog = UbuntuMachine.SerialLog,
        };
        await using var qemu = await QemuProcess.StartAsync(command, folder, sockets, cancel: cancel);
        say(Say.Installing("Ubuntu", 0));
        var ready = await WatchAsync(qemu, At(UbuntuMachine.SerialLog), say, cancel);

        machine.Installed = true;
        if (ready.Length > 0) machine.OsVersion = ready;
        host.Store.Save(machine);
        Files.Delete(At(UbuntuMachine.Seed));
    }

    /// <summary>Reports how far the first start is until the machine turned itself off; gives the version it said.</summary>
    static async Task<string> WatchAsync(QemuProcess qemu, string console, Action<string> say, CancellationToken cancel)
    {
        var shown = 0;
        var lastChange = Environment.TickCount64;
        while (true)
        {
            var over = qemu.Exited.IsCompleted;
            UbuntuSetup.Progress progress;
            await using (var file = File.Open(console, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(file)) progress = UbuntuSetup.ReadConsole(await reader.ReadToEndAsync(cancel));
            if (progress.Failure is { } failure) throw new Failure(failure.Length == 0 ? "Ubuntu's first start didn't finish." : failure);
            if ((int)progress.Percent > shown)
            {
                shown = (int)progress.Percent;
                lastChange = Environment.TickCount64;
                say(Say.Installing("Ubuntu", Math.Min(shown, 99)));
            }
            if (progress.ReadyVersion is { } version)
            {
                // It turns itself off next; a minute and a half is plenty.
                if (await Task.WhenAny(qemu.Exited, Task.Delay(TimeSpan.FromSeconds(90), cancel)) != qemu.Exited) await qemu.QuitAsync();
                cancel.ThrowIfCancellationRequested();
                return version;
            }
            if (over) throw qemu.EndError() ?? new Failure("Ubuntu turned itself off before its first start finished. Try again.");
            if (Environment.TickCount64 - lastChange > Patience.TotalMilliseconds)
                throw new Failure($"Ubuntu's first start made no progress for {Patience.TotalMinutes:0} minutes, so it was stopped. Check this computer's internet connection, then try again.");
            await Task.WhenAny(qemu.Exited, Task.Delay(1000, cancel));
            cancel.ThrowIfCancellationRequested();
        }
    }
}
