using System.Runtime.CompilerServices;
using Sparehost.Engine;

namespace Sparehost.Engine.Tests.Core;

/// <summary>
/// A machine that is not there: it "runs" in memory, shows a test picture and writes down what is done to it
/// (fake-calls.txt in its folder), so the whole command line can be tried without QEMU.
/// Names with a meaning: "slow" is made until it is stopped, "bad" fails while it is made, "broken" doesn't start, "stubborn"
/// doesn't shut down when asked, "parent" (Windows) starts a program that should end with it.
/// </summary>
sealed class FakeKind(GuestOS os) : IMachineKind
{
    public GuestOS Os => os;
    public string? Unavailable(HostInfo host) => null;
    public IRunningMachine Open(Machine machine, HostServices host) => new FakeMachine(machine, host);

    public async Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        var system = SystemName.Of(os);
        var machine = new Machine
        {
            Name = request.Name, DisplayName = request.DisplayName, Os = os, OsVersion = request.Version ?? "26.04", Network = true, Scale = 1,
            Cpu = request.Cpus ?? 2, MemoryGiB = request.MemoryGiB ?? 4, DiskGiB = request.DiskGiB ?? 64, Width = FakeScreen.Wide, Height = FakeScreen.High,
        };
        host.Store.Save(machine);
        say(Say.Finding($"{system} {machine.OsVersion}"));
        say(Say.Downloading(system, 500_000_000, 1_000_000_000));
        if (request.Name == "bad") { System.IO.Directory.Delete(host.Store.Directory("bad"), true); throw new Failure("Canonical's server answered 503."); }
        if (request.Name.StartsWith("slow"))
            try { await Task.Delay(Timeout.Infinite, cancel); } finally { System.IO.Directory.Delete(host.Store.Directory(request.Name), true); }
        say(Say.Installing(system, 41));
        machine.Installed = true;
        host.Store.Save(machine);
        say(Say.Installed(system));
    }
}

sealed class FakeMachine(Machine machine, HostServices host) : IRunningMachine
{
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    FakeScreen? screen;
    bool passwordless, awake;

    public Machine Machine => machine;
    public string Directory => host.Store.Directory(machine.Name);
    public RunState State { get; private set; } = RunState.Stopped;
    public IScreen? Screen => screen;
    public event Action? Changed;
    public Task Stopped => stopped.Task;

    void Note(string line)
    {
        lock (stopped)
        {
            // The test reads it at the same time.
            using var file = new FileStream(Path.Combine(Directory, "fake-calls.txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
        }
    }

    /// <summary>A program that says its arguments and ends well: "adb" for these tests.</summary>
    internal static string Echo(string folder)
    {
        if (!OperatingSystem.IsWindows()) return "/bin/echo";
        var script = Path.Combine(folder, "echo.cmd");
        if (!File.Exists(script)) File.WriteAllText(script, "@echo %*\r\n");
        return script;
    }
    void Be(RunState state) { State = state; if (state == RunState.Stopped) { screen = null; stopped.TrySetResult(); } Changed?.Invoke(); }

    public async Task StartAsync(CancellationToken cancel = default)
    {
        Be(RunState.Starting);
        await Task.Delay(300, cancel);
        if (machine.Name == "broken") throw new Failure("The fake broke.");
        screen = new FakeScreen(machine.IsPhone, Note);
        if (machine.Name == "parent" && OperatingSystem.IsWindows())
        {
            var child = Sparehost.Engine.Qemu.PcProcess.Start(Path.Combine(Environment.SystemDirectory, "ping.exe"), ["-n", "60", "127.0.0.1"], Directory, log: null);   // as QEMU is started
            Note($"child {child.Id}");
        }
        host.Clipboard.Copied += async () => Note($"copied {(await host.Clipboard.ReadAsync())?.Text}");
        Be(RunState.Running);
    }

    public Task RequestStopAsync()
    {
        Be(RunState.Stopping);
        if (machine.Name == "stubborn") return Task.CompletedTask;
        _ = Task.Run(async () => { await Task.Delay(300); Be(RunState.Stopped); });
        return Task.CompletedTask;
    }

    public Task TurnOffAsync() { Note("off"); Be(RunState.Stopped); return Task.CompletedTask; }
    public Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default) { Note($"switch {name} {on}"); return Task.FromResult(name == Switches.Clipboard); }

    public Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default)
    {
        var steps = "";
        switch (action)
        {
            case "status" when machine.IsAndroid: return Answer(new() { ["serial"] = "emulator-5554", ["adb"] = Echo(Directory), ["device"] = "Pixel 8" });
            case "state": break;
            case "awake": awake = arguments["on"] == "true"; steps = "OK|The screen stays on"; break;
            case "passwordless": passwordless = arguments["on"] == "true"; steps = "OK|It logs in by itself\nLOOK|Something to look at"; break;
            default: throw new Failure("Unknown lifecycle action");
        }
        return Answer(new() { ["passwordless"] = passwordless ? "true" : "false", ["awake"] = awake ? "true" : "false", ["hasPassword"] = passwordless ? "false" : "true", ["steps"] = steps });
    }
    static Task<IReadOnlyDictionary<string, string>> Answer(Dictionary<string, string> values) => Task.FromResult<IReadOnlyDictionary<string, string>>(values);

    public ValueTask DisposeAsync() { if (State != RunState.Stopped) Be(RunState.Stopped); return ValueTask.CompletedTask; }
}

/// <summary>A picture whose every pixel says where it is, and a log of what a person would have done to it.</summary>
sealed class FakeScreen(bool touch, Action<string> note) : IScreen
{
    public const int Wide = 1000, High = 600;
    public int Width => Wide;
    public int Height => High;
    public bool IsTouch => touch;
    public event Action<int, int, int, int>? Damaged { add { } remove { } }

    public static byte[] Picture(int width, int height)
    {
        var all = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++) { var at = (y * width + x) * 4; all[at] = (byte)(x + y); all[at + 1] = (byte)(y / 3); all[at + 2] = (byte)(x / 4); all[at + 3] = 9; }
        return all;
    }

    public (int Width, int Height) CopyFrame(ref byte[] into) { into = Picture(Wide, High); return (Wide, High); }
    public void Pointer(int x, int y, PointerButtons buttons) => note($"pointer {x} {y} {buttons}");
    public void Scroll(int dx, int dy) => note($"scroll {dx} {dy}");
    public void Key(int evdevCode, bool down) => note($"key {evdevCode} {(down ? "down" : "up")}");
    public Task TypeAsync(string text, CancellationToken cancel = default) { note($"type {text}"); return Task.CompletedTask; }
}

/// <summary>
/// TEST ONLY. `sparehost start` runs its own program again as the machine's owner, and an app's setup runs `create` that way.
/// Under test that program is this test library: `dotnet Sparehost.Engine.Tests.dll --sparehost-fake COMMAND...` is the real
/// command line with fake machines. It is caught here, before the test runner's own Main, because the library has no Main of
/// ours. Nothing in the engine knows about it; the engine only lets a test say which program to run (OwnProgram).
/// </summary>
static class FakeProgram
{
    const string Mark = "--sparehost-fake";
    public static OwnProgram Command => new(Dotnet, [typeof(FakeProgram).Assembly.Location, Mark]);
    /// <summary>On Linux the tests run in dotnet itself; on Windows in testhost.exe, so dotnet.exe is found from its runtime's folder.</summary>
    static string Dotnet => OperatingSystem.IsWindows()
        ? Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe")) : Environment.ProcessPath!;

    [ModuleInitializer]
    internal static void Catch()
    {
        var words = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(words, Mark);
        if (at < 0) return;
        // On a thread of its own, which waits until this initializer is done: until then other threads can't use the library's
        // types, and the fake machines are among them. The runner's Main is empty, so the process then lives as long as this thread.
        new Thread(() => Environment.Exit(CommandLine.RunAsync(words[(at + 1)..], null, new(os => new FakeKind(os), Command)).GetAwaiter().GetResult())).Start();
    }
}
