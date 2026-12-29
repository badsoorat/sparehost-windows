namespace Sparehost.Engine.Qemu;

/// <summary>
/// Windows 11 machines: made from Microsoft's own disc (a file here, or Microsoft's download link), installed with no window
/// and nobody clicking (WindowsSetup says how).
/// </summary>
public sealed class WindowsKind : IMachineKind
{
    public GuestOS Os => GuestOS.Windows;
    public string? Unavailable(HostInfo host) => WindowsHost.Problem(host) ?? WindowsHost.TooLittleMemory(host);
    /// <summary>One or two sentences to show before a Windows is made on this computer (no security chip, on Windows); null when there is nothing to say.</summary>
    public static string? Notice => WindowsHost.Notice(WindowsHost.HasTpm);
    public IRunningMachine Open(Machine machine, HostServices host) => new WindowsMachine(machine, host);

    /// <summary>The caller holds the machine's setup lock (Store.SetupLock) all the while.</summary>
    public async Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (Unavailable(host.Info) is { } problem) throw new Failure(problem);
        var store = host.Store;
        var machine = Plan(request, host.Info);
        var folder = store.Directory(request.Name);
        Private.Folder(store.Root);
        if (Directory.Exists(folder))
        {
            // Only an unfinished Windows of this name is made again, from the start.
            if (!store.Exists(request.Name) || store.Load(request.Name) is not { IsWindows: true, Installed: false }) throw new Failure($"“{request.Name}” already exists. Choose another name.");
            Files.DeleteFolder(folder);
        }

        var (disc, turn) = await DiscAsync(request, host, say, cancel);
        try
        {
            var image = WindowsImage.ReadDisc(disc, host.Info.IsArm64);
            var edition = image.Preferred!;
            if (ResourcePlan.DiskRefusal(GuestOS.Windows, host.Info, DiskSpace.Free(store.Root), 0) is { } refusal) throw new Failure(refusal);
            machine.OsBuild = image.Build;
            var setup = new WindowsSetup(host.Info.IsArm64, edition.Index, image.Language ?? "en-US",
                WindowsSetup.AccountFor(machine.Name), WindowsSetup.ComputerNameFor(machine.Name), QemuHost.WindowsTimeZone, WindowsHost.HasTpm);
            var drivers = await WindowsDrivers.GetAsync(store, host.Info.IsArm64, say, cancel);
            say($"Installing {edition.Name} {image.Build} ({setup.Language}) in “{machine.Name}”: {machine.Cpu} cores, {machine.MemoryGiB} GB memory.");
            await new WindowsInstall(machine, folder, disc, setup, host, say).RunAsync(drivers, () => turn?.Dispose(), cancel);
        }
        catch
        {
            // Nothing half-made stays. Microsoft's disc does, so the next try doesn't download it again.
            try { Files.DeleteFolder(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        finally { turn?.Dispose(); }

        // The disc Sparehost downloaded goes, unless the person chose to keep it; their own file is theirs.
        if (request.IsoPath == null && !request.KeepInstaller && FileLock.Attempt(disc + ".lock") is { } free)
            using (free) { Files.Delete(disc); Files.Delete(disc + ".lock"); say("Deleted the Windows disc; it was only needed to install."); }
        say(Say.Installed("Windows"));
    }

    /// <summary>The person's own disc, or Microsoft's download with its lock.</summary>
    static async Task<(string File, IDisposable? Turn)> DiscAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (request.IsoPath is { } path)
        {
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new Failure($"There is no file at {path}");
            if (OperatingSystem.IsWindows()) path = PcHost.ForQemu(path, host.Store.Directory(request.Name));
            say(Say.Checking("Windows disc"));
            return (path, null);
        }
        if (request.IsoUrl is { } link) return await WindowsDownload.GetAsync(link, host, say, cancel);
        throw new Failure($"Provide --iso /path/to/Windows.iso: Windows 11 for {(host.Info.IsArm64 ? "Arm64" : "x64")}, from {WindowsDownload.Page(host.Info.IsArm64)}");
    }

    internal static Machine Plan(CreateRequest request, HostInfo host)
    {
        Store.ValidateName(request.Name);
        static int In(string option, int? asked, int usual, int least, int most) =>
            asked is { } value ? value >= least && value <= most ? value : throw new Failure($"--{option} must be in {least}...{most}") : usual;
        var needs = ResourcePlan.Windows;
        var usual = new ResourcePlan(needs, host.MemoryBytes, host.Cores, 0);
        return new Machine
        {
            Name = request.Name, Os = GuestOS.Windows, OsVersion = "11", Network = !request.Offline, Scale = 1,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            Cpu = In("cpus", request.Cpus, usual.Cores, needs.MinimumCores, Math.Max(needs.MinimumCores, Math.Min(64, host.Cores))),
            MemoryGiB = In("memory", request.MemoryGiB, usual.MemoryGiB, needs.MinimumMemoryGiB, Math.Max(needs.MinimumMemoryGiB, ResourcePlan.HostGiB(host.MemoryBytes))),
            DiskGiB = In("disk", request.DiskGiB, needs.DefaultDiskGiB, needs.MinimumDiskGiB, needs.MaximumDiskGiB),
            Width = In("width", request.Width, 1440, 800, 3840),
            Height = In("height", request.Height, 900, 600, 2160),
        };
    }
}
