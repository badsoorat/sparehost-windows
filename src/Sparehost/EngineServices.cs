using Sparehost.Engine;
using Sparehost.Engine.Android;
using Sparehost.Engine.Apple;
using Sparehost.Engine.Qemu;

namespace Sparehost;

// The real engine behind what the windows ask for (AppServices.cs). Each class only passes a question on.

sealed class EngineSizes(HostServices host, Library library, AndroidDesk desk) : ISizeAdvice
{
    // About what Microsoft's disc weighs; the server says exactly when the download starts.
    const long WindowsDisc = 8_530_000_000;

    HostInfo Info => host.Info;
    long Free => DiskSpace.Free(host.Store.Root);
    SizeRange Cores(GuestOS os, int recommended)
    {
        var least = ResourcePlan.NeedsOf(os, Info).MinimumCores;
        return new(least, Math.Max(least, Info.Cores), recommended);
    }

    long Download(GuestOS os, string? version, bool isHere) => os switch
    {
        GuestOS.Windows => isHere ? 0 : WindowsDisc,
        GuestOS.Ubuntu when Directory.Exists(host.Store.CacheFolder) && Directory.EnumerateFiles(host.Store.CacheFolder, $"Ubuntu-{UbuntuRelease.Named(version).Version}-*.qcow2").Any() => 0,
        GuestOS.Ubuntu => UbuntuRelease.Named(version).TypicalBytes,
        GuestOS.Android => desk.DownloadBytes(version),
        _ => 0,
    };

    public SizePlan ForNew(GuestOS os, string? version, bool isHere)
    {
        var plan = ResourcePlan.For(os, Info, host.Store, Download(os, version, isHere), library.MemoryInUseGiB);
        var (least, most) = ResourcePlan.MemoryRange(os, Info.MemoryBytes);
        var sizes = ResourcePlan.NewSizes(os, plan.FreeDiskBytes);
        // A phone's download unpacks to about twice its size, so its kind asks for more room than the others; say the same here.
        var phone = os == GuestOS.Android && plan.DownloadBytes > 0;
        var apple = os == GuestOS.MacOS || (os == GuestOS.IOS && !isHere);
        var needed = phone ? AndroidEmulator.Needs(plan.DownloadBytes) : apple ? os == GuestOS.MacOS ? MacChecks.LeastFreeBytes : IPhoneChecks.RoomToMake : plan.NeededBytes;
        return new SizePlan(Cores(os, plan.Cores), new(least, most, plan.MemoryGiB), new(sizes.FirstOrDefault(plan.DiskGiB), sizes.LastOrDefault(plan.DiskGiB), plan.DiskGiB))
        {
            DownloadBytes = os == GuestOS.IOS && apple ? IPhoneChecks.DownloadToMake : plan.DownloadBytes, NeededBytes = needed, FreeBytes = plan.FreeDiskBytes,
            DiskWarning = plan.DiskWarning, MemoryWarning = plan.MemoryWarning,
            Blocked = phone || apple ? plan.FreeDiskBytes < needed : plan.Disk == ResourcePlan.DiskStatus.NotEnough,
        };
    }

    public SizePlan ForExisting(Machine machine)
    {
        var plan = ResourcePlan.For(machine.Guest, Info, host.Store);
        var (least, most) = ResourcePlan.MemoryRange(machine.Guest, Info.MemoryBytes);
        return new SizePlan(Cores(machine.Guest, plan.Cores), new(Math.Min(least, machine.MemoryGiB), Math.Max(most, machine.MemoryGiB), ResourcePlan.RecommendedMemory(machine.Guest, Info)),
            new(machine.DiskGiB, ResourcePlan.RaisedSizes(machine.Guest, machine.DiskGiB, Free)[^1], machine.DiskGiB));
    }

    public string? MemoryCaution(int memoryGiB) => ResourcePlan.MemoryCaution(memoryGiB, Info.MemoryBytes);
    public void Save(string name, int? cores, int? memoryGiB, int? storageGiB) => library.SaveSizes(name, cores, memoryGiB, storageGiB);
}

sealed class EngineSettings(Sparehost.Engine.AppSettings settings) : IAppSettings
{
    public bool AskBeforeClosingTab { get => settings.AskBeforeClosingTab; set => settings.AskBeforeClosingTab = value; }
    public bool KeepToolbarInFullScreen { get => settings.ToolbarInFullScreen; set => settings.ToolbarInFullScreen = value; }
    public bool CheckForUpdates { get => settings.CheckUpdates; set => settings.CheckUpdates = value; }
    public bool InstallUpdates { get => settings.InstallUpdates; set => settings.InstallUpdates = value; }
    public string? Remembered(string key) => settings.Remembered(key);
    public void Remember(string key, string? value) => settings.Remember(key, value);
}

sealed class EngineInside(Store store) : IInsideSwitches
{
    public Task<GuestState?> StateAsync(Machine machine) => GuestSwitches.StateAsync(store, machine.Name);
    public (bool Current, bool New) Needs(Machine machine, string name, bool on, GuestState state) => GuestSwitches.Needs(machine, name, on, state);

    public async Task<GuestState> ChangeAsync(Machine machine, string name, bool on, string password, string newPassword)
    {
        var (state, steps) = await GuestSwitches.ChangeAsync(store, machine.Name, name, on, password, newPassword);
        if (state.IsOn(name) != on) throw new Failure(steps.LastOrDefault(step => step.StartsWith('!'))?[1..].Trim() ?? "It couldn't be changed.");
        return state;
    }
}

sealed class EngineCatalog(AndroidDesk desk) : ICatalog
{
    public IReadOnlyList<VersionChoice> Versions(GuestOS os) => os switch
    {
        GuestOS.Ubuntu => [.. UbuntuRelease.All.Select(release => new VersionChoice(release.Version, release.Title, release == UbuntuRelease.Newest))],
        GuestOS.Android => [.. desk.Versions.Select(version => new VersionChoice(version.Name, version.Title, version == desk.Recommended))],
        GuestOS.MacOS => [.. MacOffer.Releases.Select(release => new VersionChoice(release.Word, release.Title, release == MacOffer.Releases[0]))],
        _ => [],
    };
    public IReadOnlyList<string> Phones => [.. AndroidDesk.Devices.Select(device => device.Name)];
}

/// <summary>Google's terms, from Google's own list.</summary>
sealed class EngineTerms(AndroidDesk desk) : IAndroidTerms
{
    public bool Agreed => desk.Agreed;
    public string Address => desk.Address;
    public Task<string> TextAsync(CancellationToken cancel = default) => desk.TextAsync(cancel);
    public void Agree() => desk.Agree();
}

/// <summary>The updater (UpdateService.cs), as Settings and Home show it.</summary>
sealed class EngineUpdates : IUpdates
{
    public string Version => UpdateService.Version;
    public string Status => UpdateService.Status;
    public string? ReadyVersion => UpdateService.ReadyVersion;
    public event Action? Changed { add => UpdateService.Changed += value; remove => UpdateService.Changed -= value; }
    public Task CheckAsync() => UpdateService.CheckNowAsync();
}
