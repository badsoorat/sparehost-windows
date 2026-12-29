using System.ComponentModel;
using System.Diagnostics;

namespace Sparehost.Engine.Qemu;

/// <summary>One running QEMU: its process, its control line and the folder with its sockets.</summary>
public sealed class QemuProcess : IAsyncDisposable
{
    public const string Log = "qemu.log";
    const string NotStarted = "The virtual machine didn't start";

    readonly string sockets, log;
    /// <summary>There once it started.</summary>
    Process? process;
    readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    QmpClient? control;

    /// <summary>Finishes when the process has ended, so nothing holds the disk any more.</summary>
    public Task Exited => exited.Task;
    /// <summary>Why the machine stopped, from QEMU's SHUTDOWN event: "guest-shutdown", "host-qmp-quit", ...</summary>
    public string? ShutdownReason { get; private set; }

    QemuProcess(string sockets, string log) { this.sockets = sockets; this.log = log; }

    /// <summary>
    /// Starts QEMU in the machine's folder and returns once its control line answers. <paramref name="sockets"/> is a folder
    /// from QemuHost.NewSocketFolder; it is deleted when QEMU ends, and also when it never started.
    /// </summary>
    public static async Task<QemuProcess> StartAsync(QemuCommand command, string folder, string sockets,
        Action<string, IReadOnlyDictionary<string, string>>? onEvent = null, CancellationToken cancel = default)
    {
        var program = QemuHost.Find(QemuCommand.Program(command.Arm64)) ?? throw new Failure("QEMU isn't installed.");
        return await StartAsync(() => QemuHost.Start(program, command.Arguments(), folder, Log), command.Control, folder, sockets, onEvent, cancel);
    }

    /// <param name="start">Starts the program; called on a thread that stays for as long as it runs.</param>
    internal static async Task<QemuProcess> StartAsync(Func<Process> start, string controlSocket, string folder, string sockets,
        Action<string, IReadOnlyDictionary<string, string>>? onEvent = null, CancellationToken cancel = default)
    {
        var log = Path.Combine(folder, Log);
        Files.Delete(log);
        await using (File.Open(log, Private.NewFile)) { }
        var qemu = new QemuProcess(sockets, log);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A thread of its own for as long as QEMU runs: Linux ends QEMU when the thread that started it ends (LinuxHost.Launch),
        // and a borrowed one would go back to its pool.
        new Thread(() => qemu.Run(start, started)) { IsBackground = true, Name = "sparehost.qemu" }.Start();
        try
        {
            await started.Task;
            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var connecting = QmpClient.ConnectAsync(controlSocket, (name, values) =>
            {
                if (name == "SHUTDOWN") qemu.ShutdownReason = values.GetValueOrDefault("reason");
                onEvent?.Invoke(name, values);
            }, giveUp.Token);
            var ended = await Task.WhenAny(connecting, qemu.Exited) != connecting;
            // Its line can break a moment before its end is known.
            if (!ended && connecting.IsFaulted) ended = await Task.WhenAny(qemu.Exited, Task.Delay(2000, CancellationToken.None)) == qemu.Exited;
            if (ended)
            {
                giveUp.Cancel();
                try { (await connecting)?.Dispose(); } catch (Exception e) when (e is OperationCanceledException or Failure) { }
                throw new Failure(NotStarted + (LastLines(log, 3) is { } words ? ": " + words : "."));
            }
            qemu.control = await connecting ?? throw new Failure("The virtual machine didn't answer.");
            return qemu;
        }
        catch { qemu.Kill(); throw; }
    }

    void Run(Func<Process> start, TaskCompletionSource started)
    {
        try
        {
            process = start();
            started.TrySetResult();
            process.WaitForExit();
        }
        catch (Exception e)
        {
            // Whatever it is: nobody else can catch it on this thread, and Sparehost would end with every machine it runs.
            started.TrySetException(e as Failure ?? new Failure($"{NotStarted}: {e.Message}"));
            Kill();
        }
        control?.Dispose();
        try { Files.DeleteFolder(sockets); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        exited.TrySetResult();
    }

    /// <summary>The computer's power button: the system inside decides what to do.</summary>
    public Task PressPowerButtonAsync() => control!.SendAsync("system_powerdown");

    /// <summary>Any other command of QEMU's control line.</summary>
    public Task<System.Text.Json.JsonElement> SendAsync(string command, System.Text.Json.Nodes.JsonObject? arguments = null) => control!.SendAsync(command, arguments);

    /// <summary>Cuts the power. Returns when the process has ended.</summary>
    public async Task QuitAsync()
    {
        if (Exited.IsCompleted) return;
        try { await control!.SendAsync("quit").WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) when (e is Failure or TimeoutException) { }
        await KillAfterAsync(TimeSpan.FromSeconds(5));
        await Exited;
    }

    /// <summary>QEMU ends by itself a moment after the system inside turned off; one that doesn't is ended.</summary>
    public async Task KillAfterAsync(TimeSpan patience)
    {
        if (await Task.WhenAny(Exited, Task.Delay(patience)) != Exited) Kill();
    }

    /// <summary>Our own child process, never another one.</summary>
    void Kill() { try { process?.Kill(); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { } }

    /// <summary>Null when it ended as it should (the system inside turned off, or Sparehost turned it off).</summary>
    public Failure? EndError()
    {
        if (!Exited.IsCompleted || ShutdownReason != null) return null;
        try { if (process?.ExitCode == 0) return null; } catch (InvalidOperationException) { }
        return new Failure("The virtual machine stopped" + (LastLine(log) is { } words ? ": " + words : "."));
    }

    internal static string? LastLine(string log) => LastLines(log, 1);

    /// <summary>QEMU's last words in one line, or null when it said nothing.</summary>
    internal static string? LastLines(string log, int count)
    {
        try
        {
            // Also while something still has the log open for writing (on Windows a console or a virus scanner, a moment after the end).
            var lines = System.Text.Encoding.UTF8.GetString(Files.Read(log)).Split('\n');
            var words = GuestText.Sentence(string.Join(' ', lines.Where(l => l.Trim().Length > 0).TakeLast(count).Select(l => Words(l.Trim()))));
            return words.Length > 0 ? words : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>Without the program's name: "qemu-system-x86_64: words"; on Windows "C:\Program Files\qemu\qemu-system-x86_64.exe: words".</summary>
    static string Words(string line) =>
        line.IndexOf("qemu-system-", StringComparison.Ordinal) is var name && (name == 0 || name > 0 && line[name - 1] == '\\')
        && line.IndexOf(": ", name, StringComparison.Ordinal) is > 0 and var at ? line[(at + 2)..] : line;

    public async ValueTask DisposeAsync() { await QuitAsync(); process?.Dispose(); }
}

/// <summary>Files and folders only this person can open.</summary>
static class Private
{
    public static FileStreamOptions NewFile
    {
        get
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return options;
        }
    }

    public static void Folder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
