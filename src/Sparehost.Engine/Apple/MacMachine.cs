namespace Sparehost.Engine.Apple;

/// <summary>
/// One macOS machine that is on. reims-ctl runs it, in its own window; Sparehost starts and stops it with the tool's commands
/// and looks at the tool's list every few seconds, so a Mac that was shut down in that window shows as stopped here too.
/// </summary>
public sealed class MacMachine : IRunningMachine
{
    readonly HostServices host;
    readonly MacKind kind;
    readonly CancellationTokenSource end = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock gate = new();
    RunState state = RunState.Stopped;
    bool started, asked;
    /// <summary>The tool was told to start it, and hasn't said how that went.</summary>
    bool unclear;
    /// <summary>The polite shutdown that is going on, or the last one.</summary>
    CancellationTokenSource? polite;
    TaskCompletionSource<string>? refusal;
    ReimsCtlTool? tool;
    string vm = "";
    IReadOnlyList<string> notes = [];

    internal MacMachine(Machine machine, HostServices host, MacKind kind) =>
        (Machine, this.host, this.kind, Directory) = (machine, host, kind, host.Store.Directory(machine.Name));

    internal TimeSpan Every { get; init; } = TimeSpan.FromSeconds(3);

    public Machine Machine { get; }
    public string Directory { get; }
    public RunState State { get { lock (gate) return state; } }
    /// <summary>Always null: the picture is in the tool's own window.</summary>
    public IScreen? Screen => null;
    public event Action? Changed;
    public Task Stopped => stopped.Task;
    public Task<string>? StopRefused { get { lock (gate) return refusal?.Task; } }

    /// <summary>What the person has to do inside macOS now, one line each: after its storage was raised, or for Apple's installer.</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            var toDo = MacKind.ToDo(host.Store, Machine.Name);
            lock (gate) return [.. notes, .. toDo];
        }
    }

    void Log(string message) => RuntimeLog.Append(Directory, message);
    void Note(string line) { Log("macOS: " + line); lock (gate) notes = [.. notes, line]; }

    // MARK: Start

    public async Task StartAsync(CancellationToken cancel = default)
    {
        lock (gate)
        {
            if (started) throw new Failure("This machine was started already.");
            (started, state) = (true, RunState.Starting);
        }
        Changed?.Invoke();
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, end.Token);
        try
        {
            await BringUpAsync(either.Token);
            lock (gate)
            {
                either.Token.ThrowIfCancellationRequested();
                state = RunState.Running;
            }
        }
        catch (Exception e)
        {
            // Stopped half way, the tool may have the machine on already.
            if ((e is OperationCanceledException || unclear) && tool is { } known) try { await known.RunAsync(ReimsCtl.Stop(vm, force: true)); } catch (Failure) { }
            Finish(null);
            throw;
        }
        Changed?.Invoke();
        Log($"macOS: it runs in {ReimsCtl.Name}'s own window as {vm}.");
        _ = WatchAsync();
    }

    async Task BringUpAsync(CancellationToken cancel)
    {
        (_, vm) = MacKind.Kept(Directory);
        var found = await kind.ToolAsync(host, cancel);
        var entry = await found.EntryAsync(vm, cancel);
        if (ReimsCtl.EntryProblem(entry) is { } problem) throw new Failure(problem);
        tool = found;
        if (entry!.IsOn) { Log("macOS: it was on already."); return; }
        // A suspended one goes on where it was, with the settings it had.
        if (entry.State == ReimsCtlState.Suspended) Log("macOS: it was suspended. New settings wait until it has been shut down.");
        else { await ApplySizesAsync(found, cancel); await ApplySwitchesAsync(found, cancel); }

        unclear = true;
        var result = await found.RunAsync(ReimsCtl.Start(vm), cancel);
        unclear = false;
        foreach (var line in result.Errors) Log(line);
        // It can be on in spite of an error: someone was faster, or only its window didn't come.
        if (result.ExitCode == 0 || ReimsCtl.SaysAlreadyRuns(result) || await found.EntryAsync(vm, cancel) is { IsOn: true }) return;
        throw new Failure(ReimsCtl.LastWords(result));
    }

    /// <summary>Memory, cores and storage as Sparehost's settings say now.</summary>
    async Task ApplySizesAsync(ReimsCtlTool with, CancellationToken cancel)
    {
        var sizes = await with.RunAsync(ReimsCtl.SetSizes(vm, Machine.Cpu, Machine.MemoryGiB), cancel);
        if (sizes.ExitCode != 0) throw new Failure(ReimsCtl.LastWords(sizes));

        var (file, _) = MacKind.Kept(Directory);
        if (file.ToolDiskGiB is not { } has || Machine.DiskGiB <= has) return;
        var grown = await with.RunAsync(ReimsCtl.Resize(vm, Machine.DiskGiB), cancel);
        if (grown.ExitCode == 0)
        {
            IReadOnlyList<string> steps =
            [
                $"Its disk is {Machine.DiskGiB} GB now. macOS uses the new space only after the commands {ReimsCtl.Name} gives here are typed in Terminal inside macOS:",
                .. grown.Output.Where(line => line.Trim().Length > 0).Select(line => ReimsCtl.Own(vm, line) ?? line.Trim()),
            ];
            (file with { ToolDiskGiB = Machine.DiskGiB, DiskSteps = steps }).Save(Directory);
            foreach (var step in steps) Log("macOS: " + step);
            return;
        }
        // machine.json says what the machine really has.
        Machine.DiskGiB = has;
        host.Store.Save(Machine);
        Note($"Its storage stays {has} GB. {ReimsCtl.LastWords(grown)}");
    }

    /// <summary>One the tool refuses (no camera on this PC, for example) doesn't keep macOS from starting.</summary>
    async Task ApplySwitchesAsync(ReimsCtlTool with, CancellationToken cancel)
    {
        foreach (var name in (string[])[Switches.Sound, Switches.Microphone, Switches.Camera])
        {
            var result = await with.RunAsync(ReimsCtl.SetSwitch(vm, name, host.Switches.IsOn(Machine, name))!, cancel);
            if (result.ExitCode != 0) Log($"macOS: {name}: {ReimsCtl.LastWords(result)}");
        }
    }

    // MARK: While it runs

    async Task WatchAsync()
    {
        int silent = 0, lost = 0;
        while (!stopped.Task.IsCompleted)
        {
            await Task.WhenAny(stopped.Task, Task.Delay(Every));
            if (stopped.Task.IsCompleted) return;
            if (State == RunState.Stopping) continue;   // the stop command says how that ends
            IReadOnlyList<ReimsCtlEntry>? list;
            try { list = await tool!.ListAsync(); } catch (Failure) { list = null; }
            // No list says nothing about the machine: it is asked again.
            if (list is null) { if (++silent == 3) Log($"macOS: {ReimsCtl.Name} doesn't say what its machines do."); continue; }
            silent = 0;
            var entry = list.FirstOrDefault(one => one.Name == vm);
            if (entry?.IsOff == true) { Finish(entry.Why); return; }
            // Twice in a row, because the tool may be writing that very file.
            if (ReimsCtl.EntryProblem(entry) is not { } problem) lost = 0;
            else if (++lost == 2) { Finish(problem); return; }
        }
    }

    /// <summary>It is off. <paramref name="why"/>: what went wrong, if something did.</summary>
    void Finish(string? why)
    {
        lock (gate)
        {
            if (state == RunState.Stopped) return;
            state = RunState.Stopped;
            if (why is not null) Log("macOS: " + why);
            if (why is null || asked) stopped.TrySetResult(); else stopped.TrySetException(new Failure(why));
        }
        Changed?.Invoke();
    }

    /// <summary>The camera changes at once. Sound and the microphone are saved in the tool and count from the next start.</summary>
    public async Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default)
    {
        if (State != RunState.Running || tool is null || ReimsCtl.SetSwitch(vm, name, on) is not { } arguments) return false;
        var result = await tool.RunAsync(arguments, cancel);
        if (result.ExitCode == 0) return name == Switches.Camera;
        if (name == Switches.Camera) throw new Failure(ReimsCtl.LastWords(result));
        Log($"macOS: {name}: {ReimsCtl.LastWords(result)}");   // tried again at the next start
        return false;
    }

    public async Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default)
    {
        switch (action)
        {
            case "status":
                var values = new Dictionary<string, string> { ["tool"] = ReimsCtl.Name, ["toolName"] = vm, ["screen"] = AppleWords.OwnWindow(ReimsCtl.Name) };
                if (Notes is { Count: > 0 } lines) values["todo"] = string.Join("\n", lines);
                return values;
            case "finish-install":
                var words = await kind.FinishInstallAsync(host, Machine.Name, cancel);
                Changed?.Invoke();
                return new Dictionary<string, string> { ["name"] = Machine.Name, ["installer"] = "finished", ["note"] = words };
            case var verb when GuestDrive.Verbs.Contains(verb): throw new Failure(AppleWords.NoScreen(ReimsCtl.Name));
            default: throw new Failure($"A macOS machine in Sparehost doesn't know “{action}”.");
        }
    }

    // MARK: Stop

    /// <summary>The tool asks macOS to shut down and waits for it, up to its own limit (90 seconds); after that it turns it off.</summary>
    public Task RequestStopAsync()
    {
        CancellationTokenSource turn;
        lock (gate)
        {
            if (state == RunState.Starting) { end.Cancel(); return Task.CompletedTask; }
            if (state != RunState.Running) return Task.CompletedTask;
            (state, asked, polite, refusal) = (RunState.Stopping, true, turn = new(), new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        Changed?.Invoke();
        Log("macOS: shutting down.");
        _ = ShutDownAsync(turn.Token);
        return Task.CompletedTask;
    }

    async Task ShutDownAsync(CancellationToken cancel)
    {
        string problem;
        try
        {
            var result = await tool!.RunAsync(ReimsCtl.Stop(vm, force: false), cancel);
            if (ReimsCtl.StopOutcome(result.ExitCode) is var outcome && outcome != ReimsCtlStop.Failed)
            {
                if (outcome == ReimsCtlStop.PoweredOff) Log("macOS: it didn't shut down in time, so it was turned off.");
                Finish(null);
                return;
            }
            problem = ReimsCtl.LastWords(result);
        }
        catch (OperationCanceledException) { return; }   // TurnOffAsync goes on from here
        catch (Failure e) { problem = e.Message; }
        if (cancel.IsCancellationRequested) return;
        Log("macOS: " + problem);
        // The tool can fail after the machine went off: only one that is still on has refused.
        try { if (await tool!.EntryAsync(vm) is { IsOff: true }) { Finish(null); return; } }
        catch (Failure) { }
        if (cancel.IsCancellationRequested) return;
        StillOn(problem);
    }

    /// <summary>Stopping failed, so it can be tried again. Should it be off after all, the next look at the list says so.</summary>
    void StillOn(string why)
    {
        TaskCompletionSource<string>? refused;
        lock (gate)
        {
            if (state != RunState.Stopping) return;
            (state, asked, refused) = (RunState.Running, false, refusal);
        }
        refused?.TrySetResult(why);
        Changed?.Invoke();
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
            // Whoever waits for a shutdown from now on hears how this ends, not how an earlier try ended.
            if (!starting && refusal is null or { Task.IsCompleted: true }) refusal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Changed?.Invoke();
        if (starting) { await stopped.Task.ContinueWith(_ => { }, TaskScheduler.Default); return; }
        polite?.Cancel();   // the tool lets only one command at a time change a machine
        try
        {
            var result = await tool!.RunAsync(ReimsCtl.Stop(vm, force: true));
            if (ReimsCtl.StopOutcome(result.ExitCode) == ReimsCtlStop.Failed && await tool.EntryAsync(vm) is not { IsOff: true }) throw new Failure(ReimsCtl.LastWords(result));
        }
        catch (Failure e) { Log("macOS: " + e.Message); StillOn(e.Message); throw; }
        Finish(null);
    }

    public async ValueTask DisposeAsync() { await TurnOffAsync(); end.Dispose(); }
}
