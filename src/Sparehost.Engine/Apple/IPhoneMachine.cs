using System.Diagnostics;

namespace Sparehost.Engine.Apple;

/// <summary>
/// One iPhone that is on, in the tool's own window. Sparehost starts it with the tool's command, asks every few seconds
/// whether it is still on (a person can close it in that window), and stops it with the tool's command.
/// </summary>
internal sealed class IPhoneMachine : IRunningMachine
{
    readonly HostServices host;
    readonly VPhoneTool tool;
    readonly PhoneEntry phone;
    readonly IAppleHost pc;
    readonly IToolRunner runner;
    readonly IPhoneTimes times;
    readonly Func<PhoneLine, IPhoneService> open;
    /// <summary>Cancelled: before it is up, the start is given up; later, nothing looks at the phone any more.</summary>
    readonly CancellationTokenSource end = new();
    readonly CancellationTokenSource startEnds = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock gate = new();
    RunState state = RunState.Stopped;
    bool started, asked, turningOff;
    string location = "";
    /// <summary>The emulator, as the tool named it last, and the one that was ended from here.</summary>
    int? process, killed;
    Task startCommand = Task.CompletedTask;
    IPhoneService? service;
    PhoneClipboard? clipboard;
    TaskCompletionSource<string>? refusal;

    public IPhoneMachine(Machine machine, HostServices host, VPhoneTool tool, PhoneEntry phone, IAppleHost pc, IToolRunner runner, IPhoneTimes times, Func<PhoneLine, IPhoneService> open)
    {
        (Machine, this.host, this.tool, this.phone, this.pc, this.runner, this.times, this.open) = (machine, host, tool, phone, pc, runner, times, open);
        Directory = host.Store.Directory(machine.Name);
    }

    public Machine Machine { get; }
    public string Directory { get; }
    public RunState State { get { lock (gate) return state; } }
    /// <summary>Always null: the picture is in the tool's window, and no way to read it from here was ever tried.</summary>
    public IScreen? Screen => null;
    public event Action? Changed;
    public Task Stopped => stopped.Task;
    public Task<string>? StopRefused { get { lock (gate) return refusal?.Task; } }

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
        var ours = false;
        try
        {
            var found = await tool.LookAsync(either.Token);   // it may have been changed since the machine was made
            if (found.Problem is { } problem) throw new Failure(problem);
            if (found.Warning is { } warning) Log("iPhone: " + warning);
            location = found.Location!;
            if (!tool.IsFinished(phone.Folder)) throw new Failure($"The phone isn't there any more: {phone.Folder}");
            var now = await tool.StateAsync(location, phone, either.Token);
            if (now.On == true) Log($"iPhone: “{phone.Name}” is on already in {tool.Name}. Its memory and processors are what it was started with.");
            else
            {
                ours = true;
                now = await BringUpAsync(either.Token);
            }
            lock (gate)
            {
                either.Token.ThrowIfCancellationRequested();
                (state, process) = (RunState.Running, now.Process);
            }
            Changed?.Invoke();
            Log($"iPhone: “{phone.Name}” is on, in {tool.Name}'s own window. iOS needs some minutes to start.");
            _ = WatchAsync();
            _ = GreetAsync(now.Line);
        }
        catch
        {
            if (ours) await GiveUpAsync();
            await LetGoAsync();
            Set(RunState.Stopped);
            stopped.TrySetResult();
            throw;
        }
    }

    /// <summary>
    /// Runs the tool's start and returns once the emulator is up. The Windows tool's command ends then; the Linux one goes on
    /// until iOS is unlocked, up to a quarter of an hour, so it isn't waited for.
    /// </summary>
    async Task<PhoneState> BringUpAsync(CancellationToken cancel)
    {
        Log($"iPhone: starting “{phone.Name}” with {tool.Name}: {Machine.Cpu} processors, {Machine.MemoryGiB} GB memory.");
        var command = runner.RunAsync(tool.Start(location, phone, Machine.Cpu, Machine.MemoryGiB), line => Log($"{tool.Name}: {line}"), startEnds.Token);
        startCommand = command.ContinueWith(_ => { }, TaskScheduler.Default);
        var since = Stopwatch.StartNew();
        TimeSpan? ended = null;
        while (true)
        {
            var over = command.IsCompleted;   // asked before looking, so a phone that came up just then isn't missed
            if (over && await command is { ExitCode: not 0 } refused) throw new Failure($"{tool.Name} didn't start the phone: {VPhoneTool.LastWords(refused)}");
            PhoneState now;
            try { now = await tool.StateAsync(location, phone, cancel); }
            catch (Failure e) { Log("iPhone: " + e.Message); now = new(null); }
            if (now.On == true) return now;
            if (over) ended ??= since.Elapsed;
            if (since.Elapsed - ended > times.Appear) throw new Failure($"{tool.Name} said it started the phone, but it isn't on. Its last words: {VPhoneTool.LastWords(await command)}");
            if (since.Elapsed > times.Start) throw new Failure($"{tool.Name} is taking too long to start the phone.");
            await Task.WhenAny(over ? Task.Delay(times.Look, cancel) : command, Task.Delay(times.Look, cancel));
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>A start that failed or was called off leaves no emulator behind.</summary>
    async Task GiveUpAsync()
    {
        await startEnds.CancelAsync();
        await startCommand;
        try
        {
            using var limit = new CancellationTokenSource(times.QuickStop);
            if (await tool.StateAsync(location, phone, limit.Token) is { On: true } left) EndProcess(left.Process);
        }
        catch (Exception e) when (e is Failure or OperationCanceledException) { Log("iPhone: " + e.Message); }
    }

    // MARK: While it runs

    /// <summary>Waits for iOS to answer, checks that it is the service this code knows, and only then uses it.</summary>
    async Task GreetAsync(PhoneLine? line)
    {
        try
        {
            if (line is null) { Log($"iPhone: {tool.Name} doesn't say how to reach the phone's control service, so the clipboard can't be shared."); return; }
            await Task.Delay(times.FirstHello, end.Token);
            var found = open(line);
            var use = false;
            var why = "";
            try
            {
                while (!use)
                {
                    try
                    {
                        var health = await found.HealthAsync(end.Token);
                        if (health.Problem is { } problem) { Log($"iPhone: {problem} The clipboard can't be shared."); return; }
                        if (health.IsReady && !health.Can("clipboard")) { Log("iPhone: iOS has started. This phone's control service has no clipboard."); return; }
                        use = health.IsReady;
                        if (use) Log($"iPhone: iOS {health.Ios} has started.");
                    }
                    catch (Failure e) when (e.Message != why) { Log($"iPhone: waiting for iOS. {why = e.Message}"); }
                    catch (Failure) { }   // still starting
                    if (!use) await Task.Delay(times.Hello, end.Token);
                }
                lock (gate)
                {
                    if (end.IsCancellationRequested) { use = false; return; }
                    service = found;
                }
            }
            finally { if (!use) (found as IDisposable)?.Dispose(); }
            if (host.Switches.IsOn(Machine, Switches.Clipboard)) await Clipboard().SetAsync(true);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("iPhone: " + e.Message); }
    }

    PhoneClipboard Clipboard() { lock (gate) return clipboard ??= new(host.Clipboard, () => { lock (gate) return service; }, Log, times.Clipboard); }

    async Task WatchAsync()
    {
        var off = 0;
        try
        {
            // Twice in a row, so one odd answer doesn't end a phone that is on.
            while (off < 2)
            {
                await Task.Delay(off == 0 ? times.Look : times.Look / 3, end.Token);
                off = await IsOnAsync() ? 0 : off + 1;
            }
        }
        catch (OperationCanceledException) { return; }
        bool wasAsked;
        lock (gate) (wasAsked, state) = (asked, RunState.Stopping);
        var crash = wasAsked ? null : tool.CrashWords(phone);
        await LetGoAsync();
        Log(wasAsked ? "iPhone: stopped." : $"iPhone: it isn't on any more in {tool.Name}.");
        Set(RunState.Stopped);
        // Closing the tool's window turns the phone off: a normal end, unless the tool noted a breakdown.
        if (crash is null) stopped.TrySetResult(); else stopped.TrySetException(new Failure($"The phone broke down. {tool.Name} says: {crash}"));
    }

    /// <summary>Only a clear answer says it is off. Without one, the emulator's process decides, if it is known.</summary>
    async Task<bool> IsOnAsync()
    {
        // Its process was just ended here: no need to wait for a tool that may be stuck.
        lock (gate) if (killed is { } ended && !pc.ProcessAlive(ended, VPhoneTool.Emulator)) return false;
        try
        {
            var now = await tool.StateAsync(location, phone, end.Token);
            if (now.Process is { } number) lock (gate) process = number;
            if (now.On is { } on) return on;
        }
        catch (Failure e) { Log("iPhone: " + e.Message); }
        int? last;
        lock (gate) last = process;
        return last is not { } known || pc.ProcessAlive(known, VPhoneTool.Emulator);
    }

    async Task LetGoAsync()
    {
        await end.CancelAsync();
        await startEnds.CancelAsync();
        (PhoneClipboard? copies, IPhoneService? line) = (null, null);
        lock (gate) { (copies, line) = (clipboard, service); (clipboard, service) = (null, null); }
        if (copies is not null) await copies.DisposeAsync();
        (line as IDisposable)?.Dispose();
    }

    // MARK: Stop

    public Task RequestStopAsync()
    {
        lock (gate)
        {
            if (state == RunState.Starting) { end.Cancel(); return Task.CompletedTask; }
            if (state != RunState.Running) return Task.CompletedTask;
            (state, asked, refusal) = (RunState.Stopping, true, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        Changed?.Invoke();
        Log("iPhone: shutting down.");
        _ = ShutDownAsync();
        return Task.CompletedTask;
    }

    /// <summary>The tool's stop waits up to two minutes for iOS. If that takes far longer or fails the phone is still on, and says so.</summary>
    async Task ShutDownAsync()
    {
        string? why = null;
        try
        {
            var said = await runner.RunAsync(tool.Stop(location, phone), tool.Name, times.Stop, end.Token);
            if (said.ExitCode != 0) why = VPhoneTool.LastWords(said);
        }
        catch (OperationCanceledException) { return; }   // it is off
        catch (Failure e) { why = e.Message; }
        try
        {
            // The tool can fail after the phone went off, and can say "stopped" while it is still on: only the phone's own state counts.
            if (why is null && await Task.WhenAny(stopped.Task, Task.Delay(times.Gone)) == stopped.Task) return;
            if (!await IsOnAsync()) return;   // the watch ends it
        }
        catch (OperationCanceledException) { return; }
        why ??= "it says the phone stopped, but it is still on";
        TaskCompletionSource<string>? refused;
        lock (gate)
        {
            if (state != RunState.Stopping || turningOff) return;
            (state, asked, refused) = (RunState.Running, false, refusal);
        }
        why = $"{tool.Name} couldn't shut it down: {why}";
        Log("iPhone: " + why);
        refused?.TrySetResult(why);
        Changed?.Invoke();
    }

    public async Task TurnOffAsync()
    {
        bool starting, stopping;
        lock (gate)
        {
            if (state == RunState.Stopped) return;
            starting = state == RunState.Starting;
            stopping = state == RunState.Stopping;
            (asked, turningOff) = (true, true);
            if (starting) end.Cancel(); else state = RunState.Stopping;
            // Whoever waits for a shutdown from now on hears how this ends, not how an earlier try ended.
            if (!starting && refusal is null or { Task.IsCompleted: true }) refusal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Changed?.Invoke();
        if (!starting)
        {
            if (tool.StopsAtOnce && !stopping) await QuickStopAsync();
            if (!stopped.Task.IsCompleted) await EndEmulatorAsync();
            if (await Task.WhenAny(stopped.Task, Task.Delay(times.Gone)) != stopped.Task)
            {
                var why = $"The phone couldn't be turned off. Close it in {tool.Name}'s own window.";
                TaskCompletionSource<string>? refused;
                lock (gate)
                {
                    if (state == RunState.Stopping) (state, asked, turningOff) = (RunState.Running, false, false);
                    refused = refusal;
                }
                refused?.TrySetResult(why);   // whoever still waits for the shutdown before this
                Changed?.Invoke();
                throw new Failure(why);
            }
        }
        await stopped.Task.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    async Task QuickStopAsync()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
        limit.CancelAfter(times.QuickStop);
        try { await runner.RunAsync(tool.Stop(location, phone), cancel: limit.Token); }
        catch (Exception e) when (e is Failure or OperationCanceledException) { }   // its process is ended next
    }

    async Task EndEmulatorAsync()
    {
        var now = new PhoneState(null);
        try { now = await tool.StateAsync(location, phone, end.Token); }
        catch (OperationCanceledException) { return; }   // it is off
        catch (Failure e) { Log("iPhone: " + e.Message); }   // the tool is stuck; its emulator's process is known from before
        int? last;
        lock (gate) last = process;
        if (now.On != false) EndProcess(now.Process ?? last);
    }

    /// <summary>Only a process that is still the emulator: the number may be some other program by now.</summary>
    void EndProcess(int? number)
    {
        if (number is not { } known || !pc.ProcessAlive(known, VPhoneTool.Emulator)) return;
        Log($"iPhone: ending the emulator (process {known}).");
        lock (gate) killed = known;
        pc.Kill(known);
    }

    public async ValueTask DisposeAsync()
    {
        try { await TurnOffAsync(); }
        finally { await LetGoAsync(); }
    }

    // MARK: Questions

    /// <summary>The clipboard changes at once. The phone has no other switch.</summary>
    public async Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default)
    {
        if (name != Switches.Clipboard || State != RunState.Running) return false;
        await Clipboard().SetAsync(on);
        return true;
    }

    public Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default)
    {
        if (action == "status")
        {
            bool ready;
            lock (gate) ready = service is not null;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["tool"] = tool.Name, ["phone"] = phone.Name, ["window"] = AppleWords.OwnWindow(tool.Name), ["clipboard-ready"] = ready ? "true" : "false",
            });
        }
        if (GuestDrive.Verbs.Contains(action)) throw new Failure(AppleWords.NoScreen(tool.Name));
        throw new Failure($"An iPhone in Sparehost doesn't know “{action}”.");
    }
}
