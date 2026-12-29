using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>Messages on a line to a helper inside a machine: 4 bytes of length (big-endian), then a JSON object in UTF-8.</summary>
public static class GuestFrame
{
    /// <summary>The most one copy may weigh, as on the Mac.</summary>
    public const int LargestCopy = 64 * 1024 * 1024;
    /// <summary>The longest message, with what JSON adds to a copy.</summary>
    public const int Longest = 2 * LargestCopy;

    public static byte[] Make(JsonObject message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, EngineJson.Options);
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }
}

/// <summary>Cuts what arrives into messages, however the bytes are cut up.</summary>
public sealed class GuestFrameCutter
{
    static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
    byte[] pending = [];
    int filled;

    /// <summary>The whole messages these bytes complete. Null: this isn't our helper talking (the line should be started over).</summary>
    public List<JsonObject>? Feed(ReadOnlySpan<byte> bytes)
    {
        if (pending.Length < filled + bytes.Length) Array.Resize(ref pending, Math.Max(filled + bytes.Length, Math.Min(pending.Length * 2, GuestFrame.Longest + 4)));
        bytes.CopyTo(pending.AsSpan(filled));
        filled += bytes.Length;
        var messages = new List<JsonObject>();
        var at = 0;
        while (filled - at >= 4)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(pending.AsSpan(at));
            if (length is < 2 or > GuestFrame.Longest) return null;
            if (filled - at - 4 < length) break;
            try
            {
                if (JsonNode.Parse(pending.AsSpan(at + 4, length), null, Strict) is not JsonObject message) return null;
                messages.Add(message);
            }
            catch (JsonException) { return null; }
            at += 4 + length;
        }
        if (at > 0) { pending.AsSpan(at, filled - at).CopyTo(pending); filled -= at; }
        // A big copy's room isn't kept for the rest of the day.
        if (filled == 0 && pending.Length > 1 << 20) pending = [];
        return messages;
    }
}

/// <summary>
/// The line to one helper inside a machine: a virtio-serial port in the machine, a unix socket here (QEMU joins the two).
/// It is there from the start; whether a helper is on it is told by QEMU (PortOpened, PortClosed). When a helper lets go, or
/// something else talked on the port (the firmware opens it for a moment at every start), the socket is connected anew, so
/// half a message never reaches the next helper, or us.
/// </summary>
public sealed class GuestLine : IDisposable
{
    readonly string path;
    readonly Action<JsonObject> onMessage;
    readonly SemaphoreSlim sending = new(1, 1);
    readonly object gate = new();
    Socket? socket;
    bool over;

    /// <param name="onMessage">Runs on the line's own thread, one message at a time.</param>
    public GuestLine(string path, Action<JsonObject> onMessage)
    {
        this.path = path;
        this.onMessage = onMessage;
        new Thread(Read) { IsBackground = true, Name = "sparehost.line" }.Start();
    }

    /// <summary>Whether a helper holds the port inside.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Raised when IsOpen changes.</summary>
    public event Action<bool>? OpenChanged;

    /// <summary>QEMU says the port inside was opened or closed.</summary>
    public void SetOpen(bool open)
    {
        if (IsOpen == open) return;
        IsOpen = open;
        if (!open) StartOver();
        OpenChanged?.Invoke(open);
    }

    /// <summary>Sends one message; false when no helper is there, the line broke or the message is too long.</summary>
    public async Task<bool> SendAsync(JsonObject message, CancellationToken cancel = default)
    {
        Socket? line;
        lock (gate) line = socket;
        if (!IsOpen || line == null) return false;
        var frame = GuestFrame.Make(message);
        if (frame.Length - 4 > GuestFrame.Longest) return false;
        await sending.WaitAsync(cancel);
        try
        {
            for (var sent = 0; sent < frame.Length;) sent += await line.SendAsync(frame.AsMemory(sent), CancellationToken.None);
            return true;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { return false; }
        finally { sending.Release(); }
    }

    void StartOver() { lock (gate) { socket?.Dispose(); socket = null; } }

    void Read()
    {
        var buffer = new byte[1 << 18];
        while (true)
        {
            Socket? line;
            try { line = UnixSocket.ConnectAsync(path).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is SocketException or IOException) { line = null; }
            lock (gate)
            {
                if (over || line == null) { line?.Dispose(); return; }
                socket = line;
            }
            var cutter = new GuestFrameCutter();
            try
            {
                while (true)
                {
                    var count = line.Receive(buffer);
                    if (count == 0 || cutter.Feed(buffer.AsSpan(0, count)) is not { } messages) break;
                    foreach (var message in messages) onMessage(message);
                }
            }
            // InvalidOperation: text that isn't text (half a character). Any program inside may write to the port, so nothing
            // that arrives may end Sparehost.
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { }
            line.Dispose();
            lock (gate) { if (socket == line) socket = null; if (over) return; }
            Thread.Sleep(50);
        }
    }

    public void Dispose()
    {
        lock (gate) { over = true; socket?.Dispose(); }
    }
}
