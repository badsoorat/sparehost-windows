using Sparehost.Engine;
using Sparehost.Engine.Apple;

namespace Sparehost.Demo;

/// <summary>Made-up machines that start, stop, set up, get new names and are deleted, all in memory: nothing is written to disk.</summary>
sealed class DemoLibrary : ILibrary
{
    readonly object gate = new();
    readonly List<Machine> machines = [];
    readonly Dictionary<string, DemoMachine> running = [];
    readonly Dictionary<string, EntryState> states = [];
    readonly List<DemoSetup> setups = [];

    readonly bool noQemu;

    public DemoLibrary(DemoOptions options)
    {
        noQemu = options.NoQemu;
        if (options.Empty) return;
        Add("ubuntu", GuestOS.Ubuntu, "26.04", 4, 4, 64, on: true);
        Add("windows-11", GuestOS.Windows, null, 4, 8, 64);
        Add("android-phone", GuestOS.Android, "14", 4, 4, 16, on: true, device: "Pixel 8");
        Add("work", GuestOS.Ubuntu, "24.04", 4, 4, 128, title: "Work");
        Add("build-server", GuestOS.Ubuntu, "26.04", 2, 4, 64, title: "Build Server", state: EntryState.RunningElsewhere);
        Add("macos", GuestOS.MacOS, "26", 4, 8, 128, on: true, title: "macOS");
        Add("iphone", GuestOS.IOS, null, 8, 8, 64, device: "iPhone 16");
        setups.Add(new DemoSetup(this, new CreateRequest("ubuntu-2", GuestOS.Ubuntu) { DisplayName = "Ubuntu 2", Version = "26.04" }, 0.42, null));
        setups.Add(new DemoSetup(this, new CreateRequest("windows-11-2", GuestOS.Windows) { DisplayName = "Windows 11 2" }, 0.2, "The download stopped: this computer appears to be offline."));
    }

    void Add(string name, GuestOS os, string? version, int cpu, int memory, int disk, bool on = false, string? title = null, string? device = null, EntryState? state = null)
    {
        var machine = new Machine
        {
            Name = name, Os = os, OsVersion = version, Cpu = cpu, MemoryGiB = memory, DiskGiB = disk, Installed = true, DisplayName = title,
            DeviceName = device, Device = device?.ToLowerInvariant().Replace(' ', '_'),
        };
        machines.Add(machine);
        if (state is { } given) states[name] = given;
        if (on) { running[name] = new DemoMachine(machine, started: true); states[name] = EntryState.Running; }
    }

    public Machine? Find(string name) { lock (gate) return machines.FirstOrDefault(m => m.Name == name); }

    public IReadOnlyList<LibraryEntry> Entries
    {
        get { lock (gate) return machines.Select(m => new LibraryEntry(m, Path.Combine(Path.GetTempPath(), "sparehost-demo", m.Name), states.GetValueOrDefault(m.Name))).ToList(); }
    }
    public IReadOnlyList<ISetupJob> Setups { get { lock (gate) return [.. setups]; } }
    public event Action? Changed;
    public void Raise() => Changed?.Invoke();

    static readonly DateTimeOffset Began = DateTimeOffset.Now;
    /// <summary>In the order they were added; one started here comes first.</summary>
    public (DateTimeOffset? Used, DateTimeOffset? Made) Times(string name) { lock (gate) return (used.TryGetValue(name, out var at) ? at : null, Began.AddMinutes(-1 - machines.FindIndex(m => m.Name == name))); }
    readonly Dictionary<string, DateTimeOffset> used = [];
    public long SpaceUsed(string name) => Find(name) switch { { IsWindows: true } => 28_000_000_000, { IsAndroid: true } => 8_400_000_000, { Name: "work" } => 31_000_000_000, null => 0, _ => 12_000_000_000 };

    public IRunningMachine? Running(string name) { lock (gate) return running.GetValueOrDefault(name); }

    void Set(string name, EntryState state) { lock (gate) states[name] = state; Raise(); }

    public async Task<IRunningMachine> StartAsync(string name, CancellationToken cancel = default)
    {
        DemoMachine machine;
        if (noQemu && !DemoHost.HasQemu) throw new Failure("Ubuntu machines need QEMU, which isn't on this computer yet.");
        lock (gate) used[name] = DateTimeOffset.Now;
        lock (gate) running[name] = machine = new DemoMachine(Find(name) ?? throw new Failure($"VM '{name}' does not exist."), started: false);
        Set(name, EntryState.Starting);
        await machine.StartAsync(cancel);
        Set(name, EntryState.Running);
        _ = machine.Stopped.ContinueWith(_ => { lock (gate) running.Remove(name); Set(name, EntryState.Stopped); }, TaskScheduler.Default);
        return machine;
    }

    public async Task StopAsync(string name, bool force = false)
    {
        Set(name, EntryState.Stopping);
        if (Running(name) is { } machine) { await (force ? machine.TurnOffAsync() : machine.RequestStopAsync()); await machine.Stopped; }
        else await Task.Delay(1200);
        lock (gate) running.Remove(name);
        Set(name, EntryState.Stopped);
    }

    public ISetupJob Create(CreateRequest request)
    {
        var job = new DemoSetup(this, request, 0, null);
        lock (gate) setups.Add(job);
        Raise();
        return job;
    }

    public void Finish(DemoSetup job, bool made)
    {
        lock (gate) setups.Remove(job);
        var r = job.Request;
        if (made) lock (gate) Add(r.Name, r.Os, Version(r), r.Cpus ?? 4, r.MemoryGiB ?? 4, r.DiskGiB ?? 64, title: r.DisplayName, device: r.LinkedPhone() is null ? PhoneModel.Find(r.Device)?.Name ?? r.Device : null);
        Raise();
    }

    static string? Version(CreateRequest r) => r.Os switch
    {
        GuestOS.MacOS => MacOffer.Releases.FirstOrDefault(release => release.Word == r.Version)?.Version, GuestOS.IOS => PhoneModel.Find(r.Device)?.Ios, _ => r.Version,
    };

    public Task DeleteAsync(string name) { lock (gate) machines.RemoveAll(m => m.Name == name); Raise(); return Task.CompletedTask; }
    public void Rename(string name, string? displayName) { lock (gate) if (Find(name) is { } m) m.DisplayName = displayName; Raise(); }
    public void Refresh() => Raise();
    public void Dispose() { foreach (var machine in running.Values) (machine.Screen as IDisposable)?.Dispose(); }
}

sealed class DemoMachine : IRunningMachine
{
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    DemoScreen? screen;

    public DemoMachine(Machine machine, bool started)
    {
        Machine = machine;
        if (started) (State, screen) = (RunState.Running, Picture(machine));
    }

    static DemoScreen? Picture(Machine machine) => Words.HasOwnWindow(machine.Guest) ? null : new DemoScreen(machine.Guest);

    public Machine Machine { get; }
    public string Directory => Path.GetTempPath();
    public RunState State { get; private set; } = RunState.Starting;
    public IScreen? Screen => screen;
    public event Action? Changed;
    public Task Stopped => stopped.Task;

    public async Task StartAsync(CancellationToken cancel = default)
    {
        await Task.Delay(2500, cancel);
        (State, screen) = (RunState.Running, Picture(Machine));
        Changed?.Invoke();
    }

    public Task RequestStopAsync()
    {
        State = RunState.Stopping;
        Changed?.Invoke();
        _ = Task.Delay(1500).ContinueWith(_ => TurnOffAsync(), TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public Task TurnOffAsync()
    {
        screen?.Dispose();
        (State, screen) = (RunState.Stopped, null);
        Changed?.Invoke();
        stopped.TrySetResult();
        return Task.CompletedTask;
    }

    // As the real ones do: the clipboard changes at once, sound and the microphone at the next start.
    public Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default) => Task.FromResult(name is not (Switches.Sound or Switches.Microphone));
    public Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    public ValueTask DisposeAsync() { screen?.Dispose(); return ValueTask.CompletedTask; }
}

/// <summary>A setup that takes half a minute, or one that has failed already.</summary>
sealed class DemoSetup : ISetupJob
{
    readonly DemoLibrary library;
    readonly Timer? timer;
    double done;

    public DemoSetup(DemoLibrary library, CreateRequest request, double done, string? error)
    {
        (this.library, Request, this.done) = (library, request, done);
        State = error is null ? Progress() : new SetupState("Setup stopped", null, null, error, false);
        if (error is null) timer = new Timer(_ => Step(), null, 250, 250);
    }

    public CreateRequest Request { get; }
    public string Name => Request.Name;
    public GuestOS Os => Request.Os;
    public SetupState State { get; private set; }
    public event Action? Changed;

    SetupState Progress()
    {
        if (Os == GuestOS.MacOS) return new SetupState("Downloading the macOS Tahoe 26 recovery image", done * 100, $"{done * 100:0}% of 850 MB", null, false);
        if (Os == GuestOS.IOS) return new SetupState(Request.LinkedPhone() is null ? "Making the phone" : $"Finding {Words.Tool(Os)}…", Request.LinkedPhone() is null ? done * 100 : null, null, null, false);
        var system = Os switch { GuestOS.Windows => "Windows 11", GuestOS.Android => $"Android {Request.Version}", _ => $"Ubuntu {Request.Version} LTS" };
        var (from, size) = Os switch { GuestOS.Android => ("Google", 1.9), GuestOS.Windows => ("Microsoft", 8.5), _ => ("Canonical", 0.9) };
        return done < 0.6
            ? new SetupState($"Step 1 of 2: downloading {system} from {from}", done / 0.6 * 100, FormattableString.Invariant($"{done / 0.6 * size:0.0} GB of {size:0.0} GB · {done / 0.6 * 100:0}%"), null, false)
            : new SetupState(Os == GuestOS.Ubuntu ? "Step 2 of 2: adding Ubuntu's desktop" : $"Step 2 of 2: installing {system}", (done - 0.6) / 0.4 * 100, $"{(done - 0.6) / 0.4 * 100:0}% done", null, false);
    }

    void Step()
    {
        done += Request.LinkedPhone() is null ? 0.0015 : 0.2;   // a phone that exists is only linked
        if (done >= 1) { timer?.Dispose(); State = State with { Finished = true }; library.Finish(this, made: true); return; }
        State = Progress();
        Changed?.Invoke();
    }

    public void Cancel() { timer?.Dispose(); library.Finish(this, made: false); }
}

sealed class DemoSwitches : IMachineSwitches
{
    readonly Dictionary<(string, string), bool> kept = [];
    public bool IsOn(Machine machine, string name) => kept.TryGetValue((machine.Name, name), out var on) ? on : name is Switches.Sound or Switches.Awake or Switches.Passwordless || (name == Switches.Clipboard && machine.Name == "ubuntu");
    public void Set(Machine machine, string name, bool on) => kept[(machine.Name, name)] = on;
}

sealed class DemoInside(DemoLibrary library) : IInsideSwitches
{
    GuestState state = new(Passwordless: true, Awake: true, HasPassword: false, Account: null);
    public Task<GuestState?> StateAsync(Machine machine) => Task.FromResult(library.Running(machine.Name)?.State == RunState.Running ? state : null);
    public (bool Current, bool New) Needs(Machine machine, string name, bool on, GuestState now) => (false, name == Switches.Passwordless && !on);
    public async Task<GuestState> ChangeAsync(Machine machine, string name, bool on, string password, string newPassword)
    {
        await Task.Delay(400);
        return state = name == Switches.Passwordless ? state with { Passwordless = on, HasPassword = !on } : state with { Awake = on };
    }
}

sealed class DemoSettings : IAppSettings
{
    public bool AskBeforeClosingTab { get; set; } = true;
    public bool KeepToolbarInFullScreen { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    public bool InstallUpdates { get; set; } = true;
    readonly Dictionary<string, string?> kept = [];
    public string? Remembered(string key) => kept.GetValueOrDefault(key);
    public void Remember(string key, string? value) => kept[key] = value;
}

sealed class DemoUpdates(bool ready) : IUpdates
{
    public string Version => "0.1.0";
    public string Status { get; private set; } = ready ? "Version 0.1.1 installs when Sparehost quits." : "Up to date. Last checked today.";
    public string? ReadyVersion => ready ? "0.1.1" : null;
    public event Action? Changed;
    public async Task CheckAsync()
    {
        if (ready) return;
        Status = "Checking…";
        Changed?.Invoke();
        await Task.Delay(1500);
        Status = "Up to date. Last checked just now.";
        Changed?.Invoke();
    }
}

/// <summary>A computer where something is missing. Its fix only waits a moment: nothing is run.</summary>
static class DemoHost
{
    static bool done;
    public static IReadOnlyList<HostFinding> Findings() =>
    [
        new("demo", done, "Windows Hypervisor Platform is off", "Sparehost can turn on this part of Windows; then restart this computer.", "Turn on", new HostFix("nothing", "", NeedsAdmin: true, NeedsRestart: true)),
    ];
    public static IReadOnlyList<HostFinding> NoQemu() =>
    [
        new("qemu", done, "QEMU isn't on this computer", "Ubuntu and Windows machines run on this free program; Sparehost can get it with winget, and Windows asks for your permission.", "Get QEMU", new HostFix("nothing", "", NeedsAdmin: false, NeedsRestart: false)),
    ];
    public static bool HasQemu => done;
    public static async Task<bool> Fix(HostFix fix) { await Task.Delay(2500); return done = true; }
}

sealed class DemoCatalog : ICatalog
{
    public IReadOnlyList<string> Phones => ["Pixel 8", "Pixel 9 Pro XL", "Pixel Tablet"];
    public IReadOnlyList<VersionChoice> Versions(GuestOS os) => os switch
    {
        GuestOS.Ubuntu => [new("26.04", "Ubuntu 26.04 LTS", true), new("24.04", "Ubuntu 24.04 LTS", false)],
        GuestOS.MacOS => [.. MacOffer.Releases.Select(release => new VersionChoice(release.Word, release.Title, release == MacOffer.Releases[0]))],
        GuestOS.Android => [new("16", "Android 16", false), new("15", "Android 15", false), new("14", "Android 14", true), new("13", "Android 13", false)],
        _ => [],
    };
}

sealed class DemoTerms(DemoOptions options) : IAndroidTerms
{
    public bool Agreed { get; private set; } = !options.Terms;
    public string Address => "https://developer.android.com/studio/terms";
    public Task<string> TextAsync(CancellationToken cancel = default) =>
        Task.FromResult("Google's own text appears here, word for word, when Sparehost has fetched it.\n\nThis is a demo, so nothing was fetched and there is nothing to agree to. The link below opens the terms on Google's website.");
    public void Agree() => Agreed = true;
}

/// <summary>As if both tools were on this computer.</summary>
sealed class DemoApple(DemoOptions options) : IAppleDesk
{
    readonly HashSet<string> installed = [];
    public bool Agreed { get; private set; } = !options.Terms;
    public void Agree() => Agreed = true;

    public async Task<AppleLook> LookAsync(GuestOS os, CancellationToken cancel = default)
    {
        await Task.Delay(800, cancel);
        return os == GuestOS.MacOS
            ? new(MacOffer.Tool, MacOffer.Page, true, "2026-12-28.5b25cbd", null, [], [])
            : new(Words.Tool(os), "", true, "0.6.1", null, ["Only NVIDIA cards are reported to work with vphone-windows."], [new("work", @"C:\demo\work", "iPhone17,3"), new("first", @"C:\demo\first", "iPhone17,3", UsedBy: "iphone")]);
    }

    public bool InstallPending(Machine machine) => machine.Guest == GuestOS.MacOS && !installed.Contains(machine.Name);
    public IReadOnlyList<string> ToDo(Machine machine, IRunningMachine? running) => InstallPending(machine) ? MacKind.InstallSteps(machine.Name) : [];
    public Task<string> FinishInstallAsync(string name) { installed.Add(name); return Task.FromResult("installer removed"); }
    public bool IsInside(Machine machine) => false;
}

/// <summary>The Mac app's arithmetic (port-map 8.3), on this computer's real memory and a made-up free space.</summary>
sealed class DemoSizes(DemoLibrary library) : ISizeAdvice
{
    const long GiB = 1L << 30;
    static readonly HostInfo Host = HostInfo.Current;
    static int HostGiB => (int)Math.Round((double)Host.MemoryBytes / GiB, MidpointRounding.AwayFromZero);

    static (int Cores, int Memory, int Storage, int LeastStorage, int Room, long Download) Start(GuestOS os, string? version) => os switch
    {
        GuestOS.Windows => (4, 8, 64, 64, 21, 8_530_000_000),
        GuestOS.Android => (4, 4, 16, 6, 8, 1_900_000_000),
        GuestOS.MacOS => (4, 8, 128, 64, 75, 0),
        GuestOS.IOS => (8, 8, 64, 64, 61, 14_000_000_000),
        _ => (4, 4, 64, 32, 10, version == "24.04" ? 605_000_000 : 930_000_000),
    };

    static SizeRange Cores(int wanted) => new(1, Host.Cores, Math.Clamp(wanted, 2, Math.Max(2, Host.Cores / 2)));
    static SizeRange Memory(GuestOS os, int wanted) => os == GuestOS.Android
        ? new(2, Math.Max(4, HostGiB / 2), wanted) : Desktop(os == GuestOS.IOS ? 8 : 4, wanted);
    static SizeRange Desktop(int least, int wanted) => new(least, Math.Max(least, HostGiB - 4), Math.Min(wanted, Math.Max(least, HostGiB - 4)));

    public SizePlan ForNew(GuestOS os, string? version, bool discIsHere)
    {
        var (cores, memory, storage, least, room, download) = Start(os, version);
        if (discIsHere) download = 0;
        return new SizePlan(Cores(cores), Memory(os, memory), new(least, 1024, storage)) { DownloadBytes = download, NeededBytes = download + room * GiB, FreeBytes = 149_000_000_000 };
    }

    public SizePlan ForExisting(Machine machine)
    {
        var (cores, memory, _, _, _, _) = Start(machine.Guest, machine.OsVersion);
        return new SizePlan(Cores(cores), Memory(machine.Guest, memory), new(machine.DiskGiB, 1024, machine.DiskGiB)) { FreeBytes = 149_000_000_000 };
    }

    public string? MemoryCaution(int memoryGiB) => memoryGiB * GiB <= Host.MemoryBytes * 0.6 ? null
        : $"This computer keeps {Math.Max(0, HostGiB - memoryGiB)} GB for itself, so it may slow down while this runs.";

    public void Save(string name, int? cores, int? memoryGiB, int? storageGiB)
    {
        if (library.Find(name) is not { } machine) return;
        machine.Cpu = cores ?? machine.Cpu;
        machine.MemoryGiB = memoryGiB ?? machine.MemoryGiB;
        machine.DiskGiB = storageGiB ?? machine.DiskGiB;
        library.Raise();
    }
}
