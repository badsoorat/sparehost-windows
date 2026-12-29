namespace Sparehost.Engine.Qemu;

/// <summary>
/// A machine that runs on QEMU, whatever system is inside: starting it, its screen, turning it off. A kind adds what it needs
/// (its command line, its helpers) in a class of its own. The caller holds the machine's runtime.lock.
/// </summary>
public abstract class QemuMachine(Machine machine, HostServices host) : IRunningMachine
{
    readonly object gate = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool begun;
    VncScreen? screen;

    protected HostServices Host => host;
    protected QemuProcess? Qemu { get; private set; }
    public Machine Machine => machine;
    public string Directory { get; } = host.Store.Directory(machine.Name);
    public RunState State { get; private set; } = RunState.Stopped;
    public IScreen? Screen => screen;
    public Task Stopped => stopped.Task;
    public event Action? Changed;

    protected void Log(string message) => RuntimeLog.Append(Directory, message);

    /// <summary>The sound driver (null: none) and whether the machine gets a microphone, by its switches and this computer.</summary>
    protected (string? Driver, bool Microphone) SoundNow()
    {
        var on = Host.Switches.IsOn(Machine, Switches.Sound);
        return QemuHost.SoundFor(on, Host.Switches.IsOn(Machine, Switches.Microphone), on ? QemuHost.SoundDriver() : null, QemuHost.HasMicrophone, OperatingSystem.IsWindows(), Log);
    }

    /// <summary>Makes the machine's files ready and gives its command line. <paramref name="sockets"/>: the folder for its sockets.</summary>
    protected abstract Task<QemuCommand> PrepareAsync(string sockets, CancellationToken cancel);
    /// <summary>QEMU runs: connect to what is inside.</summary>
    protected virtual void Connect(QemuCommand command) { }
    /// <summary>It has stopped, or never started: let go of everything Connect made.</summary>
    protected virtual void Disconnect() { }
    /// <summary>An event of QEMU's control line, on that line's thread.</summary>
    protected virtual void OnEvent(string name, IReadOnlyDictionary<string, string> values) { }
    /// <summary>The words when a character of a text isn't on a US keyboard.</summary>
    protected virtual string CannotType(char character) => $"“{character}” isn't on a US keyboard, which is how Sparehost types. Nothing was typed.";
    /// <summary>Asks the system inside to turn off. The power button, unless the kind knows a better way.</summary>
    protected virtual Task AskToStopAsync(QemuProcess qemu) => qemu.PressPowerButtonAsync();

    void Become(RunState state)
    {
        lock (gate)
        {
            if (State == state) return;
            State = state;
        }
        Changed?.Invoke();
    }

    public async Task StartAsync(CancellationToken cancel = default)
    {
        lock (gate)
        {
            if (begun) throw new Failure("VM is already running");
            begun = true;
        }
        Become(RunState.Starting);
        try
        {
            var sockets = QemuHost.NewSocketFolder(host.Store);
            QemuCommand command;
            try { command = await PrepareAsync(sockets, cancel); }
            catch { System.IO.Directory.Delete(sockets, recursive: true); throw; }
            Qemu = await QemuProcess.StartAsync(command, Directory, sockets, (name, values) =>
            {
                if (name == "SHUTDOWN") Become(RunState.Stopping);
                OnEvent(name, values);
            }, cancel);
            Connect(command);
            if (command.Screen != null) screen = await VncScreen.ConnectAsync(command.Screen, CannotType, Log, cancel);
        }
        catch
        {
            if (Qemu != null) await Qemu.QuitAsync();
            End();
            throw;
        }
        Log($"VM '{machine.Name}' is running (PID {Environment.ProcessId}).");
        // It may have stopped already; then WatchAsync says so.
        if (State == RunState.Starting) Become(RunState.Running);
        _ = WatchAsync(Qemu);
    }

    async Task WatchAsync(QemuProcess qemu)
    {
        await qemu.Exited;
        if (qemu.EndError() is { } error) Log(error.Message);
        End();
    }

    void End()
    {
        screen?.Dispose();
        screen = null;
        Disconnect();
        Become(RunState.Stopped);
        stopped.TrySetResult();
    }

    public async Task RequestStopAsync()
    {
        if (Qemu is not { } qemu || State is RunState.Stopped or RunState.Stopping) return;
        Become(RunState.Stopping);
        Log("Asked it to shut down.");
        _ = Task.Run(async () =>
        {
            try { await AskToStopAsync(qemu); } catch (Exception e) when (e is Failure or TimeoutException) { Log("Shutting down: " + e.Message); }
            if (await Task.WhenAny(Stopped, Task.Delay(TimeSpan.FromSeconds(60))) != Stopped)
                Log("Guest shutdown is taking longer than 60 seconds. Use stop --force if needed.");
        });
        await Task.CompletedTask;
    }

    public async Task TurnOffAsync()
    {
        if (Qemu is not { } qemu || State == RunState.Stopped) return;
        Become(RunState.Stopping);
        await qemu.QuitAsync();
        await Stopped;
    }

    public virtual Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default) => Task.FromResult(false);

    public virtual Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default) =>
        throw new Failure("Unknown lifecycle action");

    public async ValueTask DisposeAsync()
    {
        if (Qemu != null && !Stopped.IsCompleted) await TurnOffAsync();
        GC.SuppressFinalize(this);
    }
}
