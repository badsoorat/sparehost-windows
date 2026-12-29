using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace Sparehost.Engine.Apple;

// This folder is the same, byte for byte, in Sparehost for Ubuntu and Sparehost for Windows. It steers tools the person
// installed themselves: it starts their commands and reads what they say. It holds nothing of Apple's and nothing of theirs.

/// <summary>One run of a tool: the program and its arguments, each on its own. Never a line for a shell.</summary>
public sealed record ToolCommand(string Program, IReadOnlyList<string> Arguments)
{
    /// <summary>Added to this process's own; a null value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = ReadOnlyDictionary<string, string?>.Empty;
    public string? WorkingDirectory { get; init; }
    /// <summary>It writes UTF-8 on Windows too. Else its words are read in Windows' own encoding, which PowerShell uses.</summary>
    public bool IsUtf8 { get; init; }
}

/// <param name="Output">The lines of its standard output.</param>
/// <param name="Errors">The lines of its standard error.</param>
public sealed record ToolResult(int ExitCode, IReadOnlyList<string> Output, IReadOnlyList<string> Errors);

public interface IToolRunner
{
    /// <summary>
    /// Runs the program to its end with an empty, closed standard input. <paramref name="line"/> gets every line of its output
    /// and its errors as it arrives, one at a time. Throws Failure if the program can't be started; what its exit code means is
    /// the caller's to say. Cancelling ends the program and what it started.
    /// </summary>
    Task<ToolResult> RunAsync(ToolCommand command, Action<string>? line = null, CancellationToken cancel = default);
}

internal static class ToolLimit
{
    /// <summary>
    /// The same with a time limit: a tool that takes longer is ended with what it started, and that is a Failure.
    /// <paramref name="untilSilent"/>: every line it says gives it the whole time again, for work whose length nobody knows.
    /// </summary>
    public static async Task<ToolResult> RunAsync(this IToolRunner runner, ToolCommand command, string tool, TimeSpan limit, CancellationToken cancel, Action<string>? line = null, bool untilSilent = false)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        end.CancelAfter(limit);
        void Hear(string text) { end.CancelAfter(limit); line?.Invoke(text); }
        try { return await runner.RunAsync(command, untilSilent ? Hear : line, end.Token); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new Failure(AppleWords.TookTooLong(tool, limit, untilSilent)); }
    }
}

/// <summary>The real one.</summary>
public sealed class ProcessToolRunner : IToolRunner
{
    /// <summary>
    /// A tool that starts a machine ends while the machine lives on, and the machine can hold the tool's output open for hours.
    /// So the output counts as read this long after the tool itself has ended.
    /// </summary>
    static readonly TimeSpan LastLines = TimeSpan.FromSeconds(2);

    public async Task<ToolResult> RunAsync(ToolCommand command, Action<string>? line = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(command.Program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = command.WorkingDirectory ?? "",
        };
        if (command.IsUtf8) info.StandardOutputEncoding = info.StandardErrorEncoding = new System.Text.UTF8Encoding(false);
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        foreach (var (name, value) in command.Environment)
            if (value is null) info.Environment.Remove(name); else info.Environment[name] = value;

        Process process;
        try { process = Process.Start(info) ?? throw new Failure($"{Path.GetFileName(command.Program)} couldn't be started."); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new Failure($"{Path.GetFileName(command.Program)} couldn't be started: {e.Message}");
        }

        var gate = new object();
        var (output, errors, closed) = (new List<string>(), new List<string>(), false);
        async Task ReadAsync(StreamReader from, List<string> into)
        {
            try
            {
                while (await from.ReadLineAsync(CancellationToken.None) is { } text)
                    lock (gate)
                    {
                        if (closed) continue;   // read on and dropped, so a machine that still writes there never meets a broken pipe
                        into.Add(text);
                        line?.Invoke(text);
                    }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
        var reading = Task.WhenAll(Task.Run(() => ReadAsync(process.StandardOutput, output)), Task.Run(() => ReadAsync(process.StandardError, errors)));
        int code;
        try
        {
            try { process.StandardInput.Close(); } catch (IOException) { }   // it ended already
            await process.WaitForExitAsync(cancel);
            code = process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException) { }
            lock (gate) closed = true;
            throw;
        }
        // Only now: a tool can close its output just before it ends, and waiting for a disposed process never finishes.
        finally { _ = reading.ContinueWith(_ => process.Dispose(), TaskScheduler.Default); }
        await Task.WhenAny(reading, Task.Delay(LastLines, CancellationToken.None));
        lock (gate)
        {
            closed = true;
            return new(code, output, errors);
        }
    }
}
