using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>One message of QEMU's control line (QMP): a JSON object on a line.</summary>
public abstract record QmpMessage
{
    public sealed record Greeting : QmpMessage;
    public sealed record Reply(int Id, JsonElement Value) : QmpMessage;
    public sealed record Refusal(int Id, string Message) : QmpMessage;
    /// <summary>"SHUTDOWN" with reason "guest-shutdown", "VSERPORT_CHANGE" with id and open: the values as text.</summary>
    public sealed record Event(string Name, IReadOnlyDictionary<string, string> Values) : QmpMessage;

    /// <summary>Null for a line that is none of these.</summary>
    public static QmpMessage? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var id = root.TryGetProperty("id", out var given) && given.TryGetInt32(out var number) ? number : 0;
            if (root.TryGetProperty("QMP", out _)) return new Greeting();
            if (root.TryGetProperty("event", out var name)) return new Event(name.GetString() ?? "", Flat(root));
            if (root.TryGetProperty("error", out var error))
                return new Refusal(id, error.TryGetProperty("desc", out var words) ? words.GetString() ?? "QEMU refused" : "QEMU refused");
            return root.TryGetProperty("return", out var value) ? new Reply(id, value.Clone()) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    static Dictionary<string, string> Flat(JsonElement root)
    {
        var values = new Dictionary<string, string>();
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return values;
        foreach (var item in data.EnumerateObject())
            values[item.Name] = item.Value.ValueKind switch
            {
                JsonValueKind.True => "true", JsonValueKind.False => "false", JsonValueKind.String => item.Value.GetString()!, _ => item.Value.GetRawText(),
            };
        return values;
    }

    public static string Command(string name, JsonObject? arguments, int id)
    {
        var command = new JsonObject { ["execute"] = name, ["id"] = id };
        if (arguments != null) command["arguments"] = arguments.DeepClone();
        return command.ToJsonString() + "\n";
    }
}

/// <summary>The control line to one QEMU: commands with their answers, and its events.</summary>
public sealed class QmpClient : IDisposable
{
    readonly Socket socket;
    readonly object gate = new();
    readonly Dictionary<int, TaskCompletionSource<JsonElement>> waiting = [];
    int nextId = 1;
    bool over;

    /// <summary>An event's name and values. Raised on the line's own thread, in order.</summary>
    public event Action<string, IReadOnlyDictionary<string, string>>? Event;

    QmpClient(Socket socket) => this.socket = socket;

    /// <summary>Connects and makes the line ready for commands; null when nothing answers. <paramref name="onEvent"/> misses no event.</summary>
    public static async Task<QmpClient?> ConnectAsync(string path, Action<string, IReadOnlyDictionary<string, string>> onEvent, CancellationToken cancel = default)
    {
        if (await UnixSocket.ConnectAsync(path, cancel) is not { } socket) return null;
        var client = new QmpClient(socket);
        client.Event += onEvent;
        new Thread(client.Read) { IsBackground = true, Name = "sparehost.qmp" }.Start();
        await client.SendAsync("qmp_capabilities").WaitAsync(cancel);
        return client;
    }

    /// <summary>One command ("system_powerdown", "quit", ...) and its answer.</summary>
    public async Task<JsonElement> SendAsync(string name, JsonObject? arguments = null)
    {
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (over) throw new Failure("The virtual machine isn't running.");
            var id = nextId++;
            waiting[id] = answer;
            try { socket.Send(Encoding.UTF8.GetBytes(QmpMessage.Command(name, arguments, id))); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { waiting.Remove(id); throw new Failure("The virtual machine isn't running."); }
        }
        return await answer.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    void Read()
    {
        try
        {
            using var reader = new StreamReader(new NetworkStream(socket), Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                switch (QmpMessage.Parse(line))
                {
                    case QmpMessage.Reply reply: Take(reply.Id)?.TrySetResult(reply.Value); break;
                    case QmpMessage.Refusal refusal: Take(refusal.Id)?.TrySetException(new Failure(refusal.Message)); break;
                    case QmpMessage.Event happened: Event?.Invoke(happened.Name, happened.Values); break;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        TaskCompletionSource<JsonElement>[] left;
        lock (gate) { over = true; left = [.. waiting.Values]; waiting.Clear(); }
        foreach (var one in left) one.TrySetException(new Failure("The virtual machine stopped."));
    }

    TaskCompletionSource<JsonElement>? Take(int id) { lock (gate) return waiting.Remove(id, out var one) ? one : null; }

    public void Dispose() => socket.Dispose();
}
