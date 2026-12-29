using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// The line to Sparehost's helper that runs as the system inside a machine (guest/sparehost-agent.py): Sparehost asks, it
/// answers. A question: "do", "id" and text values. An answer: the same "id", "ok" "true" or "false", "error", text values.
/// </summary>
public sealed class GuestAgent : IDisposable
{
    const string Gone = "Sparehost's helper inside it isn't answering yet. Ubuntu may still be starting: try again in a few seconds.";
    readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyDictionary<string, string>>> waiting = new();
    readonly GuestLine line;

    public GuestAgent(string socket)
    {
        line = new GuestLine(socket, Take);
        line.OpenChanged += open => { if (!open) foreach (var one in waiting.Values) one.TrySetException(new Failure(Gone)); };
    }

    public GuestLine Line => line;
    public bool IsThere => line.IsOpen;

    /// <summary>Asks, and waits for the answer to this question.</summary>
    public async Task<IReadOnlyDictionary<string, string>> AskAsync(string verb, IReadOnlyDictionary<string, string>? values = null,
        TimeSpan? patience = null, CancellationToken cancel = default)
    {
        var id = Guid.NewGuid().ToString();
        var question = new JsonObject();
        foreach (var (key, value) in values ?? new Dictionary<string, string>()) question[key] = value;
        question["do"] = verb;
        question["id"] = id;
        var answer = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = answer;
        try
        {
            if (!await line.SendAsync(question, cancel)) throw new Failure(Gone);
            return await answer.Task.WaitAsync(patience ?? TimeSpan.FromSeconds(20), cancel);
        }
        catch (TimeoutException) { throw new Failure("Sparehost's helper inside it took too long to answer."); }
        finally { waiting.TryRemove(id, out _); }
    }

    void Take(JsonObject message)
    {
        var values = Values(message);
        if (!values.TryGetValue("id", out var id) || !waiting.TryRemove(id, out var asked)) return;
        if (values.GetValueOrDefault("ok") == "true") asked.TrySetResult(values);
        else asked.TrySetException(new Failure(values.GetValueOrDefault("error") is { Length: > 0 } error ? GuestText.Sentence(error) : "Ubuntu didn't make the change."));
    }

    /// <summary>The text values of an answer, made harmless (GuestText); anything else in it is left out.</summary>
    internal static Dictionary<string, string> Values(JsonObject message)
    {
        var values = new Dictionary<string, string>();
        foreach (var (key, node) in message)
            if (node is JsonValue value && value.TryGetValue(out string? text)) GuestText.Add(values, key, text);
        return values;
    }

    public void Dispose()
    {
        line.Dispose();
        foreach (var one in waiting.Values) one.TrySetException(new Failure("It was shut down meanwhile. Start it, then try again."));
    }
}
