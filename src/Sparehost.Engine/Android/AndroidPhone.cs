using System.Diagnostics;
using Grpc.Core;
using Emulator = Android.Emulation.Control;

namespace Sparehost.Engine.Android;

/// <summary>
/// One Android phone that is on: Google's emulator with no window of its own, its files in the machine's folder (avd/). It
/// starts and works with nobody there: no screen lock, the screen stays on, and it is shut down as a phone is, so apps, files
/// and sign-ins are kept. adb works beside Sparehost, for tools that drive any Android phone.
/// </summary>
public sealed class AndroidPhone : IRunningMachine
{
    readonly HostServices host;
    readonly AndroidFolder folder;
    readonly AndroidDevice device;
    readonly CancellationTokenSource end = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock gate = new();
    RunState state = RunState.Stopped;
    bool started, asked, hears, live;
    Process? process;
    Task emulatorEnded = Task.CompletedTask;
    int port, control;
    AdbLine? adb;
    AndroidScreen? screen;
    AndroidClipboard? clipboard;

    public AndroidPhone(Machine machine, HostServices host)
    {
        (Machine, this.host, Directory) = (machine, host, host.Store.Directory(machine.Name));
        folder = new(Directory);
        device = AndroidEmulator.Device(machine.Device) ?? AndroidEmulator.Devices[0];
    }

    public Machine Machine { get; }
    public string Directory { get; }
    public RunState State { get { lock (gate) return state; } }
    /// <summary>From the first picture on: the person sees Android starting.</summary>
    public IScreen? Screen { get { lock (gate) return live ? screen : null; } }
    public event Action? Changed;
    public Task Stopped => stopped.Task;

    void Set(RunState next) { lock (gate) state = next; Changed?.Invoke(); }
    void Log(string message) => RuntimeLog.Append(Directory, message);

    // MARK: Start

    public async Task StartAsync(CancellationToken cancel = default)
    {
        lock (gate)
        {
            if (started) throw new Failure("This phone was started already.");
            started = true;
        }
        Set(RunState.Starting);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, end.Token);
        try
        {
            await BringUpAsync(either.Token);
            lock (gate)
            {
                either.Token.ThrowIfCancellationRequested();
                if (emulatorEnded.IsCompleted) throw new Failure("Android didn't start. " + LastWords());
                state = RunState.Running;
            }
            Changed?.Invoke();
            _ = WatchAsync();
            Log($"Android: {device.Name} is running as {adb!.Serial}.");
        }
        catch
        {
            await EndEmulatorAsync();
            await LetGoAsync();
            Set(RunState.Stopped);
            stopped.TrySetResult();
            throw;
        }
        _ = AfterStartAsync();
    }

    async Task BringUpAsync(CancellationToken cancel)
    {
        var emulator = AndroidSdk.EmulatorProgram;
        if (!File.Exists(emulator)) throw new Failure("Google's Android tools aren't on this computer any more. Make a new Android phone with New, which downloads them again; then this one starts too.");
        var program = AndroidHost.Adb ?? throw new Failure(AndroidKind.NoAdb(OperatingSystem.IsWindows()));
        var config = AndroidFolder.Text(folder.Config) ?? throw new Failure("This phone's settings file is missing.");
        var image = AndroidEmulator.Values(config).GetValueOrDefault("image.sysdir.1") ?? "";
        if (!File.Exists(Path.Combine(AndroidSdk.Root, image, "system.img")))
            throw new Failure($"{Machine.VersionTitle ?? "Its Android"} isn't on this computer any more. Make a new phone with that Android, which downloads it again; then this one starts too.");

        var changes = new Dictionary<string, string> { ["hw.ramSize"] = $"{Machine.MemoryGiB * 1024}", ["hw.cpu.ncore"] = $"{Machine.Cpu}" };
        PrepareStorage(changes);
        changes["hw.sdCard"] = folder.HasAdded ? "yes" : "no";   // with "no" the emulator leaves the added storage out
        await EndLeftoverAsync(cancel);

        port = AndroidEmulator.Port(folder.Port, AndroidFolder.OtherPorts(host.Store, Machine.Name), one => AndroidHost.IsFree(one) && AndroidHost.IsFree(one + 1))
            ?? throw new Failure("Too many Android phones are running on this computer.");
        folder.Port = port;
        folder.WritePointer(Machine.OsBuild ?? "");
        adb = new(program, AndroidEmulator.Serial(port));
        var media = Media();
        foreach (var (key, value) in media.Config) changes[key] = value;
        AndroidHost.PrepareSdk(program);
        await AndroidHost.StartAdbAsync(program, cancel);

        var ways = AndroidHost.Graphics();
        for (var i = 0; ; i++)
        {
            changes["hw.gpu.mode"] = ways[i];
            File.WriteAllText(folder.Config, AndroidEmulator.Changing(AndroidFolder.Text(folder.Config) ?? config, changes));
            control = AndroidHost.AnyFreePort();
            Log($"Android: starting {device.Name} on {Machine.VersionTitle ?? "Android"} as {adb.Serial}, drawn by {(ways[i] == AndroidHost.Software ? "the processor" : "the graphics chip")}.");
            (process, emulatorEnded) = await AndroidHost.LaunchAsync(emulator, AndroidEmulator.Arguments(port, control, ways[i], media, folder.HasAdded ? folder.Added : null), folder.Home, Directory);
            if (screen is null)
            {
                screen = new(device, AndroidHost.PictureFile(adb.Serial), Connect, TypeAsync, Log);
                screen.Live += () => { lock (gate) live = true; Changed?.Invoke(); };
            }
            // A first start prepares its storage and apps: a minute, and much longer when the processor draws the pictures.
            if (await HasBootedAsync(TimeSpan.FromMinutes(ways[i] == AndroidHost.Software ? 12 : 4), cancel)) break;
            if (i + 1 == ways.Count) throw new Failure($"Android didn't start. {LastWords()}");
            Log($"Android: the emulator ended at once ({LastWords()}); trying again without the graphics chip.");
        }
        await KeepAwakeAsync(cancel);
    }

    /// <summary>True once Android has started; false when the emulator ended instead.</summary>
    async Task<bool> HasBootedAsync(TimeSpan patience, CancellationToken cancel)
    {
        var since = Stopwatch.StartNew();
        while (!emulatorEnded.IsCompleted)
        {
            if ((await adb!.ShellAsync("getprop sys.boot_completed", 5, cancel)).Text == "1") return true;
            if (since.Elapsed > patience) throw new Failure("Android is taking too long to start. Try again; if it stays like this, make a new phone.");
            await Task.WhenAny(emulatorEnded, Task.Delay(1000, cancel));
            cancel.ThrowIfCancellationRequested();
        }
        return false;
    }

    void PrepareStorage(Dictionary<string, string> changes)
    {
        var free = DiskSpace.Free(Directory);
        if (folder.HasStarted)
        {
            // More storage was chosen since its last start.
            if (folder.OwnDiskGiB is not { } own || Machine.DiskGiB == folder.DiskGiB) return;
            if (folder.HasAdded || Machine.DiskGiB < own)
            {
                // It can't be had: storage goes up once and never down. machine.json says what the phone really has.
                Log($"Android: its storage can't change to {Machine.DiskGiB} GB: it can be raised only once, and never lowered. It stays {folder.DiskGiB} GB.");
                Machine.DiskGiB = folder.DiskGiB!.Value;
                host.Store.Save(Machine);
            }
            else if (AndroidStorage.FitsRaised(Machine.DiskGiB, own, free)) folder.AddStorage(Machine.DiskGiB - own);
            else Log($"Android: this computer has too little free space for {Machine.DiskGiB} GB of storage now. The phone starts with the {own} GB it has.");
            return;
        }
        // Its storage is made now: smaller if the disk filled up since the phone was made.
        if (!AndroidStorage.FitsNew(Machine.DiskGiB, free))
        {
            Machine.DiskGiB = Math.Min(Machine.DiskGiB, AndroidStorage.Most(free) ?? throw new Failure("Not enough disk space for its first start. Free at least 10 GB on this computer and try again."));
            host.Store.Save(Machine);
        }
        changes["disk.dataPartition.size"] = $"{Machine.DiskGiB}G";
    }

    /// <summary>This start's sound, microphone and camera, read once, so the file and the arguments say the same.</summary>
    AndroidMedia Media()
    {
        bool On(string name) => host.Switches.IsOn(Machine, name);
        bool sound = On(Switches.Sound), camera = On(Switches.Camera);
        if (camera && AndroidHost.CameraProblem is { } problem) { camera = false; Log("Android: " + problem); }
        hears = sound && On(Switches.Microphone);
        return AndroidEmulator.Media(sound, hears, camera);
    }

    /// <summary>
    /// A Sparehost that crashed can leave this phone's emulator behind, holding the phone's disk. The emulator's own lock on the
    /// phone names its process.
    /// </summary>
    async Task EndLeftoverAsync(CancellationToken cancel)
    {
        var words = AndroidFolder.Text(Path.Combine(folder.Avd, "hardware-qemu.ini.lock")) ?? "";
        if (!int.TryParse(string.Concat(words.TakeWhile(char.IsAsciiDigit)), out var old) || old <= 1) return;
        // The same number may be some other program by now.
        bool IsThere() => AndroidHost.ProgramOf(old)?.StartsWith(new DirectoryInfo(AndroidSdk.EmulatorFolder).FullName + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == true;
        if (!IsThere()) return;
        Log("Android: an earlier start of this phone is still there; shutting it down first.");
        await AndroidHost.AskToEndAsync(old, folder.Port is { } its ? AndroidEmulator.Serial(its) : null);
        for (var i = 0; i < 40 && IsThere(); i++)
        {
            if (i == 30) AndroidHost.End(old);
            await Task.Delay(500, cancel);
        }
    }

    /// <summary>The emulator says its own reason in its log.</summary>
    string LastWords() => AndroidEmulator.LastWords(AndroidFolder.Text(Path.Combine(Directory, "emulator.log")) ?? "");

    ControlLine? Connect() => control != 0 && !emulatorEnded.IsCompleted && AndroidHost.ControlToken(control) is { } token ? new(control, token) : null;

    /// <summary>No lock screen, and the screen never turns off by itself: agents and timed jobs find the phone ready.</summary>
    async Task KeepAwakeAsync(CancellationToken cancel)
    {
        const string script = "locksettings set-disabled true; svc power stayon true; settings put system screen_off_timeout 2147483647; input keyevent 224; wm dismiss-keyguard";
        var (status, _) = await adb!.ShellAsync(script, 60, cancel);
        if (status != 0) Log($"Android: couldn't turn the lock screen off ({status}).");
    }

    async Task AfterStartAsync()
    {
        try
        {
            lock (gate) clipboard ??= new(host.Clipboard, Connect, Log);
            if (host.Switches.IsOn(Machine, Switches.Clipboard)) await clipboard.SetAsync(true);
            await folder.JoinStorageAsync(adb!, Log, end.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("Android: " + e.Message); }
    }

    // MARK: Stop

    /// <summary>Shuts the phone down as its own power menu does, so everything is saved.</summary>
    public Task RequestStopAsync()
    {
        lock (gate)
        {
            if (state == RunState.Starting) { end.Cancel(); return Task.CompletedTask; }
            if (state != RunState.Running) return Task.CompletedTask;
            (state, asked) = (RunState.Stopping, true);
        }
        Changed?.Invoke();
        Log("Android: shutting down.");
        _ = ShutDownAsync();
        return Task.CompletedTask;
    }

    async Task ShutDownAsync()
    {
        // The connection to adb breaks as the phone goes, so what adb answers says nothing.
        await adb!.ShellAsync("reboot -p", 10);
        if (await Task.WhenAny(emulatorEnded, Task.Delay(TimeSpan.FromSeconds(60))) != emulatorEnded) Log("Android is taking long to shut down.");
    }

    public async Task TurnOffAsync()
    {
        bool starting;
        lock (gate)
        {
            if (state == RunState.Stopped) return;
            starting = state == RunState.Starting;
            asked = true;
            if (starting) end.Cancel(); else state = RunState.Stopping;
        }
        Changed?.Invoke();
        if (!starting) await EndEmulatorAsync();
        await stopped.Task.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>The emulator closes the phone's disk when it is asked to end; one that doesn't within ten seconds is ended.</summary>
    async Task EndEmulatorAsync()
    {
        if (process is null || emulatorEnded.IsCompleted) return;
        await AndroidHost.AskToEndAsync(process.Id, adb?.Serial);
        if (await Task.WhenAny(emulatorEnded, Task.Delay(TimeSpan.FromSeconds(10))) == emulatorEnded) return;
        AndroidHost.End(process.Id);
        await emulatorEnded;
    }

    async Task WatchAsync()
    {
        await emulatorEnded;
        bool wasAsked;
        lock (gate) (wasAsked, state) = (asked, RunState.Stopping);
        await LetGoAsync();
        Log("Android: stopped.");
        Set(RunState.Stopped);
        if (wasAsked) stopped.TrySetResult(); else stopped.TrySetException(new Failure("Android turned off by itself."));
    }

    async Task LetGoAsync()
    {
        await end.CancelAsync();
        (AndroidScreen? picture, AndroidClipboard? copies) = (null, null);
        lock (gate) { (picture, copies) = (screen, clipboard); (screen, clipboard, live) = (null, null, false); }
        if (copies is not null) await copies.DisposeAsync();
        if (picture is not null) await picture.DisposeAsync();
        process?.Dispose();
        process = null;
    }

    public async ValueTask DisposeAsync() { await TurnOffAsync(); end.Dispose(); }

    // MARK: While it runs

    /// <summary>What a US keyboard doesn't have goes over the clipboard.</summary>
    async Task TypeAsync(string text, CancellationToken cancel)
    {
        if (AndroidScreen.IsTypeable(text))
        {
            if ((await adb!.ShellAsync(AndroidScreen.TypingCommand(text), 120, cancel)).Status != 0) throw new Failure("Couldn't type the text. Part of it may be there.");
            return;
        }
        AndroidClipboard line;
        lock (gate) line = clipboard ??= new(host.Clipboard, Connect, Log);
        await line.PutAsync(text, cancel);
        await Task.Delay(300, cancel);
        if ((await adb!.ShellAsync("input keyevent 279", 30, cancel)).Status != 0) throw new Failure("Couldn't paste the text. Nothing was typed.");
    }

    /// <summary>
    /// The clipboard changes at once, and so does the microphone in a phone that started with it. The rest is an argument of the
    /// emulator: it counts from the next start.
    /// </summary>
    public async Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default)
    {
        if (State != RunState.Running) return false;
        switch (name)
        {
            case Switches.Clipboard:
                AndroidClipboard line;
                lock (gate) line = clipboard ??= new(host.Clipboard, Connect, Log);
                await line.SetAsync(on);
                return true;
            case Switches.Microphone when hears:
                using (var to = Connect())
                {
                    if (to is null) return false;
                    try { await to.Client.setMicrophoneStateAsync(new() { RealAudioEnabled = on }, to.Options(cancel, 5)); return true; }
                    catch (RpcException) { return false; }
                }
            default: return false;
        }
    }

    public Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default) => action == "status"
        ? Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["device"] = device.Name, ["serial"] = AndroidEmulator.Serial(port), ["adb"] = adb?.Program ?? "" })
        : throw new Failure($"An Android phone in Sparehost doesn't know “{action}”.");
}
