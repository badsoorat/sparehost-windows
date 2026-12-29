namespace Sparehost.Engine;

using Values = IReadOnlyDictionary<string, string>;

/// <summary>
/// Owns one machine that is on, in this process: holds runtime.lock, answers its mailbox (host-control/), keeps its card's
/// picture fresh, and cleans up when it has stopped. The app has one for each machine it runs; `sparehost start` leaves a
/// process behind that has one.
/// </summary>
public sealed class MachineHost : IAsyncDisposable
{
    /// <summary>A card's picture: this many pixels wide, taken this often.</summary>
    const int ThumbnailWidth = 640;
    static readonly TimeSpan FirstThumbnail = TimeSpan.FromSeconds(15), NextThumbnail = TimeSpan.FromSeconds(60);

    readonly HostServices host;
    readonly FileLock running;
    readonly MailboxServer server;
    readonly CancellationTokenSource starting = new(), end = new();
    readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SemaphoreSlim picture = new(1, 1);
    int ending;
    volatile bool ran;

    public string Name { get; }
    public string Folder { get; }
    public IRunningMachine Machine { get; }
    /// <summary>Starting from the moment it is owned, and Stopping until everything of it is let go, whatever the machine itself says.</summary>
    public RunState State => ended.Task.IsCompleted ? RunState.Stopped : Machine.State != RunState.Stopped ? Machine.State : ran ? RunState.Stopping : RunState.Starting;
    /// <summary>Finishes once it has stopped and everything of it is let go (its lock too).</summary>
    public Task Stopped => ended.Task;
    /// <summary>Why it stopped, when that wasn't asked for.</summary>
    public string? Error { get; private set; }
    /// <summary>Its state, its screen, its picture on Home or one of its settings changed. Raised on any thread.</summary>
    public event Action? Changed;

    MachineHost(string name, string folder, FileLock running, IRunningMachine machine, HostServices host)
    {
        (Name, Folder, this.running, Machine, this.host) = (name, folder, running, machine, host);
        machine.Changed += () => Changed?.Invoke();
        Store.Private(Path.Combine(folder, "exchange"));
        server = new MailboxServer(Path.Combine(folder, "host-control"), AnswerAsync, request => request.Action == "drive");
    }

    /// <summary>Takes a stopped machine for this process. Throws Failure if another process has it, or it isn't set up.</summary>
    public static MachineHost Open(string name, IMachineKind kind, HostServices host)
    {
        var machine = host.Store.Load(name);
        if (!machine.Installed) throw new Failure($"“{machine.Title}” isn't set up yet.");
        if (kind.Unavailable(host.Info) is { } why) throw new Failure(why);
        var running = FileLock.Attempt(host.Store.RuntimeLock(name)) ?? throw new Failure($"“{machine.Title}” is already running in another Sparehost window.");
        try { return new MachineHost(name, host.Store.Directory(name), running, kind.Open(machine, host), host); }
        catch { running.Dispose(); throw; }
    }

    /// <summary>Starts it. Returns when it is running; throws Failure if it can't start, and then it is let go already.</summary>
    public async Task StartAsync(CancellationToken cancel = default)
    {
        Log($"Starting: {Machine.Machine.Cpu} cores, {Machine.Machine.MemoryGiB} GB memory.");
        MarkUsed();
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel, starting.Token);
            await Machine.StartAsync(both.Token);
        }
        catch (Exception e)
        {
            var words = e is OperationCanceledException ? "It was shut down before it had started." : e.Message;
            await EndAsync($"It didn't start: {words}", words);
            throw e is Failure ? e : new Failure(words);
        }
        ran = true;
        _ = WatchAsync();
        _ = TakePicturesAsync();
        Changed?.Invoke();
    }

    /// <summary>Asks it to shut down, as its own power button would. Before it has started, it doesn't start.</summary>
    public async Task RequestStopAsync()
    {
        if (State == RunState.Starting) { starting.Cancel(); return; }
        if (State == RunState.Stopping) throw new Failure("Shutdown is already in progress");
        await SavePictureAsync();   // the screen as it was, for its card
        await Machine.RequestStopAsync();
        Changed?.Invoke();
    }

    /// <summary>Waits for a shutdown that was asked for. Throws Failure with the reason when it couldn't be done and the machine is still on.</summary>
    public async Task ShutDownAsync()
    {
        if (Machine.StopRefused is { } refused && await Task.WhenAny(Stopped, refused) == refused && Machine.State != RunState.Stopped) throw new Failure(await refused);
        await Stopped;
    }

    /// <summary>In a status: why the last shutdown couldn't be done.</summary>
    const string StopRefused = "stop-refused";

    /// <summary>
    /// The same for a machine that another process owns.
    /// </summary>
    /// <param name="canRefuse">It is asked every second whether it stays on. Only a macOS or iPhone machine ever says so.</param>
    internal static async Task ShutDownElsewhereAsync(Store store, string name, bool canRefuse, TimeSpan? limit = null)
    {
        var since = System.Diagnostics.Stopwatch.StartNew();
        for (var look = 1; store.IsRunning(name) && !(since.Elapsed > limit); look++)
        {
            await Task.Delay(200);
            if (!canRefuse || look % 5 != 0) continue;
            Values now;
            try { now = await Mailbox.AskAsync(MachineSettings.HostControl(store, name), "status", new Dictionary<string, string>(), TimeSpan.FromSeconds(10), () => store.IsRunning(name)); }
            catch (Failure) { continue; }   // it is busy, or just gone
            if (now.TryGetValue(StopRefused, out var why)) throw new Failure(why);
        }
    }

    /// <summary>Turns it off now, like pulling the plug.</summary>
    public async Task TurnOffAsync()
    {
        Log("Turning it off.");
        starting.Cancel();
        await Machine.TurnOffAsync();
    }

    async Task WatchAsync()
    {
        string? error = null;
        try { await Machine.Stopped; } catch (Exception e) { error = e.Message; }
        await EndAsync(error is null ? "It has shut down." : $"It stopped: {error}", error);
    }

    async Task EndAsync(string words, string? error)
    {
        if (Interlocked.Exchange(ref ending, 1) != 0) { await Stopped; return; }
        Error = error;
        end.Cancel();
        Log(words);
        await server.DisposeAsync();
        try { await Machine.DisposeAsync(); } catch (Exception e) { Log($"Cleaning up: {e.Message}"); }
        MarkUsed();
        running.Dispose();
        ended.TrySetResult();
        Changed?.Invoke();
    }

    /// <summary>Turns it off if it is still on.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!Stopped.IsCompleted && Machine.State != RunState.Stopped) try { await TurnOffAsync(); } catch (Exception e) { Log($"Turning it off: {e.Message}"); }
        await EndAsync("It is let go.", null);
    }

    void Log(string words) => RuntimeLog.Append(Folder, words);
    void MarkUsed() { try { using var switches = new MachineSwitches(host.Store); switches.MarkUsed(Name); } catch (Exception e) when (e is Failure or IOException) { } }

    // MARK: Its card's picture

    async Task TakePicturesAsync()
    {
        try
        {
            await Task.Delay(FirstThumbnail, end.Token);
            while (true) { await SavePictureAsync(); await Task.Delay(NextThumbnail, end.Token); }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Writes thumbnail.png now. Nothing happens while there is no picture.</summary>
    public async Task SavePictureAsync()
    {
        if (Machine.Screen is not { } screen) return;
        await picture.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                byte[] frame = [];
                var (width, height) = screen.CopyFrame(ref frame);
                if (width <= 0 || height <= 0) return;
                var small = Png.Shrink(frame, width, height, ThumbnailWidth);
                var part = Path.Combine(Folder, "thumbnail.png.part");
                File.WriteAllBytes(part, Png.Encode(small.Picture, small.Width, small.Height));
                Files.Put(part, Path.Combine(Folder, "thumbnail.png"));
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Log($"thumbnail: {e.Message}"); return; }
        finally { picture.Release(); }
        Changed?.Invoke();
    }

    // MARK: Its mailbox

    async Task<Values> AnswerAsync(MailRequest request)
    {
        var arguments = request.Arguments;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
        switch (request.Action)
        {
            case "status":
                var values = new Dictionary<string, string>
                {
                    ["name"] = Name, ["state"] = Word(State), ["pid"] = Environment.ProcessId.ToString(), ["os"] = Machine.Machine.Guest.Word(),
                };
                if (State == RunState.Running && Machine.StopRefused is { IsCompletedSuccessfully: true } refused) values[StopRefused] = refused.Result;
                await AddKindsOwnAsync(values, limit);
                return values;

            case "drive":
                if (State is not (RunState.Running or RunState.Stopping)) throw new Failure($"It is {Word(State)}.");
                var verb = arguments.GetValueOrDefault("verb") ?? "";
                if (Machine.Machine.Guest is GuestOS.MacOS or GuestOS.IOS && Machine.Screen is null)
                {
                    // Its picture is in the window of the tool that runs it. The kind says so, in a Failure.
                    if (verb != "status") return await Machine.AskAsync(verb, arguments, end.Token);
                    var plain = new Dictionary<string, string> { ["driver"] = "none", ["os"] = Machine.Machine.Guest.Word(), ["version"] = AppVersion.Text };
                    await AddKindsOwnAsync(plain, limit);
                    return plain;
                }
                var done = await GuestDrive.RunAsync(verb, arguments, Machine.Screen, Machine.Machine, Path.Combine(Folder, "exchange"), end.Token);
                if (verb == "status") await AddKindsOwnAsync(done, limit);
                return done;

            case "stop":
                if (arguments.GetValueOrDefault("force") == "true") { await TurnOffAsync(); return new Dictionary<string, string> { ["state"] = "stopped" }; }
                await RequestStopAsync();
                return new Dictionary<string, string> { ["state"] = "shutdown-requested" };

            case "set":
            {
                if (SettingsCatalog.Refusal(arguments.GetValueOrDefault("setting") ?? "", Machine.Machine.Guest) is { } why) throw new Failure(why);
                var setting = SettingsCatalog.Named(arguments["setting"], SettingScope.Machine);
                var value = SettingsCatalog.Value(arguments.GetValueOrDefault("value") ?? "", setting);
                MachineSettings.Apply(host, Machine.Machine, setting, value);
                var live = setting.Kind == SettingKind.Switch && State == RunState.Running && await Machine.ApplySwitchAsync(setting.Name, value == "on", end.Token);
                Changed?.Invoke();
                return new Dictionary<string, string> { ["value"] = value, ["live"] = live ? "true" : "false" };
            }

            default:
                // "companion" is the Mac app's envelope for its helper's questions; the kind gets the question itself.
                if (State != RunState.Running) throw new Failure($"It is {Word(State)}.");
                limit.CancelAfter(request.Left);
                var action = request.Action == "companion" ? arguments.GetValueOrDefault("verb") ?? "" : request.Action;
                try { return await Machine.AskAsync(action, arguments.Where(pair => pair.Key != "verb" || request.Action != "companion").ToDictionary(), limit.Token); }
                catch (OperationCanceledException) { throw new Failure("Sparehost's helper inside it took too long to answer."); }
        }
    }

    /// <summary>What this kind of machine adds to its status, such as a phone's adb address. Most add nothing.</summary>
    async Task AddKindsOwnAsync(Dictionary<string, string> values, CancellationTokenSource limit)
    {
        if (State != RunState.Running) return;
        limit.CancelAfter(2000);
        try { foreach (var (key, value) in await Machine.AskAsync("status", new Dictionary<string, string>(), limit.Token)) values.TryAdd(key, value); }
        catch (Exception e) when (e is Failure or OperationCanceledException or NotSupportedException) { }
    }

    /// <summary>"stopped", "starting", "running", "stopping".</summary>
    public static string Word(RunState state) => state.ToString().ToLowerInvariant();
}
