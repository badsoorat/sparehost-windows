using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Sparehost.Engine.Apple;

namespace Sparehost.Engine;

/// <summary>
/// A machine being made: `sparehost create ...` in a process of its own, and what its lines say. That process also writes the
/// lines to setup-NAME.log, so a setup goes on when the app is closed, and an app opened later (or one that finds a setup
/// started in a terminal) picks it up from there.
/// </summary>
public sealed class SetupJob : ISetupJob
{
    /// <summary>The first line of setup-NAME.log: who works on it, and what was asked for.</summary>
    internal sealed record Header(int Process, CreateRequest Request);

    readonly Store store;
    readonly SetupProgress progress;
    readonly object gate = new();
    Process? process;
    int owner;
    bool cancelled, ended;

    public CreateRequest Request { get; }
    public string Name => Request.Name;
    public GuestOS Os => Request.Os;
    public SetupState State { get { lock (gate) return progress.State; } }
    /// <summary>What its card shows until its folder is there.</summary>
    public Machine Placeholder { get; }
    /// <summary>It failed or was stopped. It stays in Library.Setups, with its error, until it is tried again or dismissed.</summary>
    public bool HasFailed => State.Error is not null;
    /// <summary>State changed. Raised on any thread; read State once after subscribing.</summary>
    public event Action? Changed;

    internal SetupJob(CreateRequest request, Store store)
    {
        (Request, this.store) = (request, store);
        progress = new SetupProgress(request);
        Placeholder = new Machine
        {
            Name = request.Name, DisplayName = request.DisplayName, Os = request.Os, OsVersion = request.Version, DeviceName = request.LinkedPhone() is null ? request.Device : null,
            Device = request.Device?.ToLowerInvariant().Replace(' ', '_'), Cpu = request.Cpus ?? 0, MemoryGiB = request.MemoryGiB ?? 0, DiskGiB = request.DiskGiB ?? 0,
        };
    }

    /// <summary>Starts the setup's process.</summary>
    internal void Begin(OwnProgram program)
    {
        var info = program.Command(store, ["create", .. CreateArguments.Of(Request)]);
        info.Environment["SPAREHOST_OWN_SESSION"] = "1";   // it goes on when the app, or the terminal the app came from, is closed
        if (OperatingSystem.IsWindows()) { BeginInBackground(info); return; }
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardErrorEncoding = Encoding.UTF8;
        try
        {
            process = Process.Start(info)!;
            owner = process.Id;
            process.StandardInput.Close();
            process.BeginOutputReadLine();
        }
        catch (Exception e) { End($"Sparehost couldn't start the setup: {e.Message}"); return; }
        _ = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line) Read(line);
            await process.WaitForExitAsync();
            End(process.ExitCode == 0 ? null : progress.LastError ?? $"Setup stopped (code {process.ExitCode}).");
        });
    }

    /// <summary>Windows: the same with nothing of this process's but the pipe its lines come through.</summary>
    [SupportedOSPlatform("windows")]
    void BeginInBackground(ProcessStartInfo info)
    {
        BackgroundProcess setup;
        var lines = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        try
        {
            using var nothing = Files.OpenNothing();
            setup = BackgroundProcess.Start(info, nothing, lines.ClientSafePipeHandle);
            owner = setup.Id;
            lines.DisposeLocalCopyOfClientHandle();
        }
        catch (Exception e) when (e is Failure or IOException) { lines.Dispose(); End($"Sparehost couldn't start the setup: {e.Message}"); return; }
        _ = Task.Run(async () =>
        {
            var reading = Task.Run(() =>
            {
                try { using var reader = new StreamReader(lines, Encoding.UTF8); while (reader.ReadLine() is { } line) Read(line); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            });
            using (setup)
            {
                await setup.WaitForExitAsync();
                // A program it left behind can still hold the pipe; everything the setup itself said is here in a moment.
                await Task.WhenAny(reading, Task.Delay(2000));
                End(setup.ExitCode == 0 ? null : progress.LastError ?? $"Setup stopped (code {setup.ExitCode}).");
            }
        });
    }

    /// <summary>A setup another process works on now; null when there is none, or it doesn't say what it makes.</summary>
    internal static SetupJob? Find(Store store, string name)
    {
        if (!store.IsSettingUp(name)) return null;
        try
        {
            using var file = Open(store.SetupLog(name));
            using var reader = new StreamReader(file);
            return reader.ReadLine() is { } line && JsonSerializer.Deserialize<Header>(line, EngineJson.Options) is { Request.Name: { } made } header && made == name
                ? new SetupJob(header.Request, store) { owner = header.Process } : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Goes on reading that setup's lines from its log.</summary>
    internal void Follow() => _ = Task.Run(async () =>
    {
        try
        {
            using var file = Open(store.SetupLog(Name));
            using var reader = new StreamReader(file);
            var part = new StringBuilder();
            var buffer = new char[4096];
            while (true)
            {
                var working = store.IsSettingUp(Name);   // asked before reading, so its last lines are never missed
                int count;
                while ((count = await reader.ReadAsync(buffer)) > 0)
                    foreach (var c in buffer.AsMemory(0, count).ToArray())
                        if (c == '\n') { Read(part.ToString()); part.Clear(); } else part.Append(c);
                if (!working) break;
                await Task.Delay(300);
            }
        }
        catch (IOException) { }
        End(store.Exists(Name) && store.Load(Name).Installed ? null : progress.LastError ?? "Setup stopped.");
    });

    static FileStream Open(string log) => new(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    void Read(string line)
    {
        bool changed;
        lock (gate) changed = progress.Read(line);
        if (changed) Changed?.Invoke();
    }

    void End(string? error)
    {
        lock (gate)
        {
            if (ended) return;
            ended = true;
            progress.Finish(cancelled && error is not null ? "Setup stopped." : error);
        }
        Changed?.Invoke();
    }

    /// <summary>Asks the setup to stop. It cleans up after itself; one that takes longer than 20 seconds is ended.</summary>
    public void Cancel()
    {
        lock (gate) { if (ended || cancelled) return; cancelled = true; }
        if (owner <= 0) return;
        var asked = Processes.AskToEnd(owner);
        _ = Task.Run(async () =>
        {
            // On Windows a setup that has only just started may not listen yet: it is asked again until it does.
            for (var i = 0; i < 100 && !Ended; i++) { await Task.Delay(200); if (!asked) asked = Processes.AskToEnd(owner); }
            // The lock says it is still that process, not another one that got its number since.
            if (!Ended && store.IsSettingUp(Name)) try { using var late = Process.GetProcessById(owner); late.Kill(entireProcessTree: true); }
                catch (ArgumentException) { }
                catch (Exception e) when (OperatingSystem.IsWindows() && e is InvalidOperationException or Win32Exception or AggregateException) { }   // it ended by itself meanwhile
        });
    }

    bool Ended { get { lock (gate) return ended; } }
}
