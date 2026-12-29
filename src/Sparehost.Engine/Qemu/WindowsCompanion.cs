using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// The line to Sparehost Companion inside a Windows (WindowsGuest/): Sparehost asks, it answers, one JSON object a line. A
/// question: "do", "id" and text values. An answer: the same "id", "ok" "true" or "false", "error", text values.
/// </summary>
sealed class WindowsCompanion : IDisposable
{
    /// <summary>The newest one this Sparehost knows: Build in WindowsCompanionSource. An older one inside is replaced over the line.</summary>
    public const int Build = 3;
    /// <summary>The serial port's name, which the Companion looks for; QEMU's id for it, in its "the port was opened" event.</summary>
    public const string Port = "com.sparehost.0", Id = "companion";
    const string Gone = "Sparehost Companion isn't running in Windows.";
    /// <summary>No answer is this long; something else is talking.</summary>
    const int LongestLine = 4 * 1024 * 1024;

    readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyDictionary<string, string>>> waiting = new();
    readonly WindowsLine line;
    readonly CancellationTokenSource over = new();
    volatile bool answered;
    int openings;

    public WindowsCompanion(string socket) => line = new WindowsLine(socket, Begin);

    /// <summary>
    /// It has answered since the port was opened. An open port alone isn't enough: the machine's firmware opens it too, for a
    /// moment, at every start.
    /// </summary>
    public bool IsThere => line.IsOpen && answered;
    /// <summary>It answered for the first time since the port was opened.</summary>
    public event Action? Came;

    public void SetOpen(bool open)
    {
        line.SetOpen(open);
        answered = false;
        var opening = Interlocked.Increment(ref openings);
        if (open) _ = FindAsync(opening);
        else foreach (var one in waiting.Values) one.TrySetException(new Failure("Sparehost Companion in Windows stopped answering."));
    }

    /// <summary>Asks until somebody answers. Not at once: the firmware may still hold the port, and would take the question for keys.</summary>
    async Task FindAsync(int opening)
    {
        try
        {
            while (true)
            {
                await Task.Delay(5000, over.Token);
                if (openings != opening || answered) return;
                try { await AskAsync("state", patience: TimeSpan.FromSeconds(8), cancel: over.Token); } catch (Failure) { }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Asks, and waits for the answer to this question.</summary>
    public async Task<IReadOnlyDictionary<string, string>> AskAsync(string what, IReadOnlyDictionary<string, string>? values = null, TimeSpan? patience = null, CancellationToken cancel = default)
    {
        var id = Guid.NewGuid().ToString();
        var answer = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = answer;
        try
        {
            if (!await line.SendAsync(Question(what, values, id), cancel)) throw new Failure(Gone);
            return await answer.Task.WaitAsync(patience ?? TimeSpan.FromSeconds(20), cancel);
        }
        catch (TimeoutException) { throw new Failure("Sparehost Companion in Windows didn't answer in time."); }
        finally { waiting.TryRemove(id, out _); }
    }

    internal static byte[] Question(string what, IReadOnlyDictionary<string, string>? values, string id)
    {
        var question = new JsonObject();
        foreach (var (key, value) in values ?? new Dictionary<string, string>()) question[key] = value;
        question["do"] = what;
        question["id"] = id;
        return Encoding.UTF8.GetBytes(question.ToJsonString() + "\n");
    }

    /// <summary>The text values of an answer, made harmless (GuestText); null for a line that is none.</summary>
    internal static Dictionary<string, string>? Answer(ReadOnlySpan<byte> line)
    {
        try
        {
            var values = new Dictionary<string, string>();
            if (JsonNode.Parse(line) is not JsonObject answer) return null;
            foreach (var (key, node) in answer) if (node is JsonValue value && value.TryGetValue(out string? text)) GuestText.Add(values, key, text);
            return values.ContainsKey("id") ? values : null;
        }
        // Argument: the same name twice. InvalidOperation: text that isn't text.
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    WindowsLine.Receiver Begin()
    {
        var pending = new MemoryStream();
        return bytes =>
        {
            while (bytes.IndexOf((byte)'\n') is >= 0 and var end)
            {
                pending.Write(bytes[..end]);
                bytes = bytes[(end + 1)..];
                Take(pending.GetBuffer().AsSpan(0, (int)pending.Length).TrimEnd((byte)'\r'));
                pending.SetLength(0);
            }
            pending.Write(bytes);
            return pending.Length <= LongestLine;
        };
    }

    void Take(ReadOnlySpan<byte> words)
    {
        if (Answer(words) is not { } values) return;
        var first = !answered;
        answered = true;
        if (waiting.TryRemove(values["id"], out var asked))
        {
            if (values.GetValueOrDefault("ok") == "true") asked.TrySetResult(values);
            else asked.TrySetException(new Failure(values.GetValueOrDefault("error") is { Length: > 0 } error ? GuestText.Sentence(error) : "Windows didn't make the change."));
        }
        if (first) Came?.Invoke();
    }

    public void Dispose()
    {
        over.Cancel();
        line.Dispose();
        foreach (var one in waiting.Values) one.TrySetException(new Failure("It was shut down meanwhile. Start it, then try again."));
    }
}

/// <summary>
/// The files that bring Sparehost Companion into Windows: on the answer disk of a new Windows, or on a small disk for one that
/// has none.
/// </summary>
static class WindowsCompanionDisk
{
    const string Folder = "companion";

    /// <summary>What Windows compiles: a mark first that says it is UTF-8, and Windows' line ends.</summary>
    static byte[] Source => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(WindowsCompanionSource.Text.ReplaceLineEndings("\r\n"))];

    public static IReadOnlyList<FatFile> Files =>
    [
        new($"{Folder}/SparehostCompanion.cs", Source),
        WindowsSetup.Text($"{Folder}/setup.cmd", WindowsScripts.Setup + "\n"),
        WindowsSetup.Text($"{Folder}/add.cmd", WindowsScripts.Add + "\n"),
    ];

    /// <summary>Typed into Windows' Run box: finds Sparehost's disk, whatever its letter, and starts add.cmd on it.</summary>
    public const string Command = $"cmd /c \"for %d in (D E F G H I J K L) do if exist %d:\\{Folder}\\add.cmd %d:\\{Folder}\\add.cmd %d:\"";

    public enum Note { None, Asking, Refused, Running, Added, Failed }

    /// <summary>The last note its scripts left in the raw disk. Words of their own: a new Windows is ready even if adding this failed.</summary>
    public static (Note Note, string Step) ReadNote(ReadOnlySpan<byte> image)
    {
        const string mark = "SPAREHOST-COMPANION-";
        if (WindowsSetup.Has(image, mark + "ADDED")) return (Note.Added, "");
        if (WindowsSetup.StepAfter(image, mark + "FAILED:") is { } step) return (Note.Failed, step);
        return (WindowsSetup.Has(image, mark + "RUNNING") ? Note.Running : WindowsSetup.Has(image, mark + "REFUSED") ? Note.Refused
            : WindowsSetup.Has(image, mark + "ASKING") ? Note.Asking : Note.None, "");
    }
}
