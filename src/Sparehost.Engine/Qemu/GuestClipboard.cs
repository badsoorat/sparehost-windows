using System.Text;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// Sync clipboard: the switch that shares the clipboard between this computer and a machine, both ways. While it is on, what
/// is copied on either desktop can be pasted into the other: text, or else a picture. Copied files never cross.
///
/// The helper inside (guest/sparehost-clipboard.py) opens its port when the person's desktop starts. Messages, "t" says which:
///   hello  helper to Sparehost, once: its build
///   state  Sparehost to helper, when it comes and at every change of the switch: "on" true or false
///   clip   either way: "text", or "png" (base64)
/// The helper sends nothing until it was told "on". Copies are never written to a file or a log; the log says only how big.
/// </summary>
public sealed class GuestClipboard : IDisposable
{
    readonly GuestLine line;
    readonly IHostClipboard clipboard;
    readonly Action<string> log;
    readonly SemaphoreSlim order = new(1, 1);   // one thing at a time, in the order it happened
    bool on;
    /// <summary>What is on this computer's clipboard hasn't crossed yet (copied while nobody was there, or before the switch).</summary>
    bool waiting;

    public GuestClipboard(string socket, IHostClipboard clipboard, bool on, Action<string> log)
    {
        this.clipboard = clipboard;
        this.log = log;
        this.on = waiting = on;
        line = new GuestLine(socket, message => _ = TakeAsync(message));
        line.OpenChanged += Opened;
        clipboard.Copied += Copied;
    }

    /// <summary>Tell it when QEMU says the port inside was opened or closed.</summary>
    public GuestLine Line => line;
    /// <summary>The helper's build, from its hello until it leaves.</summary>
    public int? Build { get; private set; }

    /// <summary>
    /// The port being open says little: the computer's firmware opens every port for a moment as it starts (its console). Only
    /// a helper that said hello gets a copy; anything else would swallow it.
    /// </summary>
    void Opened(bool open)
    {
        if (!open && Build != null) log("clipboard: Sparehost's helper left the line");
        Build = null;
    }

    /// <summary>
    /// The switch. On sends what is on this computer's clipboard now (the usual order is: copy, then remember the switch).
    /// Works at any time: a helper that isn't there yet is told when it comes.
    /// </summary>
    public Task SetOnAsync(bool value) => InOrderAsync(async () =>
    {
        if (value == on) return;
        on = waiting = value;
        log($"clipboard: sync {(value ? "on" : "off")}");
        await TellStateAsync();
        await SendWaitingAsync();
    });

    void Copied() => _ = InOrderAsync(() => { waiting = on; return SendWaitingAsync(); });

    Task<bool> TellStateAsync() => line.SendAsync(new JsonObject { ["t"] = "state", ["on"] = on });

    async Task SendWaitingAsync()
    {
        if (!on || !waiting || Build == null) return;
        var copy = await clipboard.ReadAsync();
        waiting = false;
        if (Message(copy) is not { } message)
        {
            if (copy?.Text != null || copy?.Png != null) log("clipboard: not sent (over 64 MB)");
            return;
        }
        if (await line.SendAsync(message)) log($"clipboard: sent {Describe(copy!)}"); else waiting = true;
    }

    async Task TakeAsync(JsonObject message)
    {
        switch (Word(message["t"]))
        {
            case "hello":
                Build = message["build"] is JsonValue build && build.TryGetValue(out int number) ? number : 0;
                log("clipboard: Sparehost's helper is on the line");
                await InOrderAsync(async () => { await TellStateAsync(); await SendWaitingAsync(); });
                break;
            case "clip":
                await InOrderAsync(async () =>
                {
                    // Only while the switch is on, whatever a program inside the machine sends.
                    if (!on || Content(message) is not { } copy) return;
                    await clipboard.WriteAsync(copy);
                    waiting = false;
                    log($"clipboard: received {Describe(copy)}");
                });
                break;
        }
    }

    async Task InOrderAsync(Func<Task> work)
    {
        await order.WaitAsync();
        try { await work(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log("clipboard: " + e.GetType().Name); }   // never its words: they could hold the copy
        finally { order.Release(); }
    }

    // MARK: Copies as messages

    /// <summary>Text, or else a picture. Null when there is nothing to send, or too much.</summary>
    internal static JsonObject? Message(ClipboardContent? copy)
    {
        if (copy?.Text is { Length: > 0 } text)
            return Encoding.UTF8.GetByteCount(text) <= GuestFrame.LargestCopy ? new JsonObject { ["t"] = "clip", ["text"] = text } : null;
        return copy?.Png is { Length: > 0 and <= GuestFrame.LargestCopy } png ? new JsonObject { ["t"] = "clip", ["png"] = Convert.ToBase64String(png) } : null;
    }

    /// <summary>Null for anything that isn't text or a PNG picture.</summary>
    internal static ClipboardContent? Content(JsonObject message)
    {
        if (Word(message["text"]) is { Length: > 0 } text) return new ClipboardContent(text, null);
        if (Word(message["png"]) is not { Length: > 0 } packed) return null;
        try
        {
            var png = Convert.FromBase64String(packed);
            return IsPng(png) ? new ClipboardContent(null, png) : null;
        }
        catch (FormatException) { return null; }
    }

    static bool IsPng(byte[] bytes) => bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);

    static string? Word(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? word) ? word : null;

    static string Describe(ClipboardContent copy) => copy.Text is { } text
        ? $"text, {Size(Encoding.UTF8.GetByteCount(text))}" : $"a picture, {Size(copy.Png!.Length)}";
    static string Size(long bytes) => bytes < 1000 ? $"{bytes} bytes" : bytes < 1_000_000 ? $"{bytes / 1000} KB" : FormattableString.Invariant($"{bytes / 1e6:0.0} MB");

    public void Dispose()
    {
        clipboard.Copied -= Copied;
        line.Dispose();
    }
}
