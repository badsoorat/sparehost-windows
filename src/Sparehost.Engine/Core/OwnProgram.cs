using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sparehost.Engine;

/// <summary>This same program, run again as another process: a setup (`create`), or the owner of a machine started from a terminal.</summary>
internal sealed record OwnProgram(string File, IReadOnlyList<string> Before)
{
    public static OwnProgram Current
    {
        get
        {
            var path = Environment.ProcessPath ?? throw new Failure("Sparehost can't find its own program.");
            // Run as `dotnet sparehost.dll` while developing: the program is dotnet, and the first word is the dll.
            if (Path.GetFileNameWithoutExtension(path) == "dotnet") return new(path, [Path.GetFullPath(Environment.GetCommandLineArgs()[0])]);
            return OperatingSystem.IsWindows() ? new(ConsoleProgram(path, Environment.GetEnvironmentVariable(CommandVariable)), []) : new(path, []);
        }
    }

    /// <summary>Where the console program is, for a window app that is tried out before it is packed together with it.</summary>
    internal const string CommandVariable = "SPAREHOST_COMMAND";

    /// <summary>
    /// On Windows a program is made either for a window or for a terminal, so Sparehost is two: Sparehost.exe, and the command
    /// sparehost.com beside it (sparehost-cli.exe before it is packed). Setups and owners are always the command.
    /// </summary>
    internal static string ConsoleProgram(string running, string? given)
    {
        string[] names = ["sparehost.com", "sparehost-cli.exe"];
        if (names.Contains(Path.GetFileName(running), StringComparer.OrdinalIgnoreCase)) return running;
        if (!string.IsNullOrEmpty(given)) return System.IO.File.Exists(given) ? Path.GetFullPath(given) : throw new Failure($"{CommandVariable} names a program that isn't there: {given}");
        var folder = Path.GetDirectoryName(running) ?? "";
        return names.Select(name => Path.Combine(folder, name)).FirstOrDefault(System.IO.File.Exists)
            ?? throw new Failure("A part of Sparehost is missing (sparehost.com). Install Sparehost again.");
    }

    public ProcessStartInfo Command(Store store, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(File) { UseShellExecute = false };
        foreach (var word in Before.Concat(arguments)) info.ArgumentList.Add(word);
        info.Environment["SPAREHOST_HOME"] = store.Root;
        return info;
    }

    /// <summary>
    /// Starts the same in the background, reading nothing and writing to a log (added to). It lives on when this process ends,
    /// and holds nothing of this one's: `sparehost start NAME | anything` ends when `start` does.
    /// </summary>
    public BackgroundProcess StartInto(string log, Store store, IEnumerable<string> arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            using var into = Files.OpenToAppend(log, inherited: true);
            return BackgroundProcess.Start(Command(store, arguments), into, into);
        }
        return new(Process.Start(CommandInto(log, store, arguments)) ?? throw new Failure("Sparehost couldn't start its own program again."));
    }

    /// <summary>
    /// Linux. The shell opens the log and then becomes the program, because .NET keeps copies of the output it was started with:
    /// redirected later, it would hold the caller's pipe open for as long as it runs.
    /// </summary>
    ProcessStartInfo CommandInto(string log, Store store, IEnumerable<string> arguments)
    {
        var direct = Command(store, arguments);
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var word in (string[])["-c", "log=$1; shift; exec \"$@\" </dev/null >>\"$log\" 2>&1", "sh", log, direct.FileName, .. direct.ArgumentList]) info.ArgumentList.Add(word);
        info.Environment["SPAREHOST_HOME"] = store.Root;
        return info;
    }
}

/// <summary>
/// What a process needs from the system to live on by itself, and to be asked to end. Linux has signals for that. On Windows
/// such a process is started without a window or anything of its starter's (BackgroundProcess), and waits for a named event.
/// </summary>
internal static partial class Processes
{
    /// <summary>In a session of its own, closing the terminal or pressing Ctrl+C there doesn't reach this process. On Windows its starter did that.</summary>
    public static void LeaveTerminal() { if (!OperatingSystem.IsWindows()) setsid(); }

    /// <summary>Asks a process to end by itself (SIGTERM; on Windows its event). False: it isn't listening, or not yet.</summary>
    public static bool AskToEnd(int process)
    {
        if (!OperatingSystem.IsWindows()) { kill(process, 15); return true; }
        try
        {
            if (!EventWaitHandle.TryOpenExisting(EventOf(process), Mine, out var end)) return false;
            using (end) return end.Set();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { return false; }
    }

    /// <summary>Windows: calls back every time another process asks this one to end, until it is disposed.</summary>
    [SupportedOSPlatform("windows")]
    public static IDisposable OnAskedToEnd(Action asked)
    {
        var end = new EventWaitHandle(false, EventResetMode.AutoReset, EventOf(Environment.ProcessId), Mine);
        var wait = ThreadPool.RegisterWaitForSingleObject(end, (_, _) => asked(), null, Timeout.Infinite, executeOnlyOnce: false);
        return new Listening(end, wait);
    }
    sealed class Listening(EventWaitHandle end, RegisteredWaitHandle wait) : IDisposable { public void Dispose() { wait.Unregister(null); end.Dispose(); } }

    static string EventOf(int process) => $"Sparehost.End.{process}";
    // Only this person's processes, wherever they were signed in from (a setup started over ssh can be stopped in the app).
    static NamedWaitHandleOptions Mine => new() { CurrentUserOnly = true, CurrentSessionOnly = false };

    [LibraryImport("libc")] private static partial int setsid();
    [LibraryImport("libc")] private static partial int kill(int process, int signal);
}
