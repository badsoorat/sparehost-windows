using System.Buffers.Binary;
using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// Sync clipboard with a Windows machine: while the switch is on, text, or else a picture, copied on either desktop can be
/// pasted into the other. Copied files never cross.
///
/// The other end is Sparehost Companion, in the words it speaks with the Mac app: 4 bytes of length (big-endian), then a binary
/// property list. "t" says which:
///   ping   Companion to Sparehost, every second
///   state  Sparehost to Companion, when it comes and at every change of the switch: "on" true or false
///   clip   either way: "items", a list with one dictionary of kinds ("public.utf8-plain-text", "public.png") and their bytes
///   files  Companion to Sparehost: files were copied there. Not answered, so they stay there.
/// Copies are never written to a file or a log; the log says only how big.
/// </summary>
sealed class WindowsClipboard : IDisposable
{
    public const string Port = "com.sparehost.clipboard", Id = "clipboard";
    const string TextKind = "public.utf8-plain-text", LinkKind = "public.url", PictureKind = "public.png";

    readonly WindowsLine line;
    readonly IHostClipboard clipboard;
    readonly Action<string> log;
    readonly SemaphoreSlim order = new(1, 1);   // one thing at a time, in the order it happened
    bool on;
    /// <summary>The Companion has spoken since the port was opened. The firmware opens it too, for a moment, at every start.</summary>
    bool there;
    /// <summary>What is on this computer's clipboard hasn't crossed yet (copied while nobody was there, or before the switch).</summary>
    bool waiting;

    public WindowsClipboard(string socket, IHostClipboard clipboard, bool on, Action<string> log)
    {
        this.clipboard = clipboard;
        this.log = log;
        this.on = waiting = on;
        line = new WindowsLine(socket, () => { there = false; return new WindowsFrames(Take).Feed; });
        clipboard.Copied += Copied;
    }

    /// <summary>Tell it when QEMU says the port inside was opened or closed.</summary>
    public void SetOpen(bool open) { if (!open) there = false; line.SetOpen(open); }

    /// <summary>The switch. On sends what is on this computer's clipboard now (the usual order is: copy, then remember the switch).</summary>
    public Task SetOnAsync(bool value) => InOrderAsync(async () =>
    {
        if (value == on) return;
        on = waiting = value;
        log($"clipboard: sync {(value ? "on" : "off")}");
        await TellStateAsync();
        await SendWaitingAsync();
    });

    void Copied() => _ = InOrderAsync(() => { waiting = on; return SendWaitingAsync(); });

    async Task TellStateAsync() { if (there) await line.SendAsync(WindowsFrames.Make(new() { ["t"] = "state", ["on"] = on })); }

    async Task SendWaitingAsync()
    {
        if (!on || !waiting || !there) return;
        var copy = await clipboard.ReadAsync();
        waiting = false;
        if (Message(copy) is not { } message)
        {
            if (copy?.Text != null || copy?.Png != null) log("clipboard: not sent (over 64 MB)");
            return;
        }
        if (await line.SendAsync(WindowsFrames.Make(message))) log($"clipboard: sent {Describe(copy!)}"); else waiting = true;
    }

    void Take(Dictionary<string, object> message)
    {
        if (!there)
        {
            there = true;
            log("clipboard: Sparehost Companion is on the line");
            _ = InOrderAsync(async () => { await TellStateAsync(); await SendWaitingAsync(); });
        }
        if (message.GetValueOrDefault("t") is not "clip") return;
        _ = InOrderAsync(async () =>
        {
            // Only while the switch is on, whatever a program inside the machine sends.
            if (!on || Content(message) is not { } copy) return;
            await clipboard.WriteAsync(copy);
            waiting = false;
            log($"clipboard: received {Describe(copy)}");
        });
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
    internal static Dictionary<string, object>? Message(ClipboardContent? copy)
    {
        var (kind, data) = copy switch
        {
            { Text.Length: > 0 } => (TextKind, Encoding.UTF8.GetBytes(copy.Text)),
            { Png.Length: > 0 } => (PictureKind, copy.Png),
            _ => ("", []),
        };
        return data.Length is 0 or > GuestFrame.LargestCopy ? null
            : new() { ["t"] = "clip", ["items"] = new List<object> { new Dictionary<string, object> { [kind] = data } } };
    }

    /// <summary>Null for anything without text or a PNG picture.</summary>
    internal static ClipboardContent? Content(Dictionary<string, object> message)
    {
        if (message.GetValueOrDefault("items") is not List<object> items) return null;
        var kinds = items.OfType<Dictionary<string, object>>().ToList();
        byte[]? First(string kind) => kinds.Select(item => item.GetValueOrDefault(kind) as byte[]).FirstOrDefault(data => data is { Length: > 0 and <= GuestFrame.LargestCopy });
        if ((First(TextKind) ?? First(LinkKind)) is { } text) return new ClipboardContent(Encoding.UTF8.GetString(text), null);
        return First(PictureKind) is { } png && png.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]) ? new ClipboardContent(null, png) : null;
    }

    static string Describe(ClipboardContent copy) => copy.Text is { } text ? $"text, {Size(Encoding.UTF8.GetByteCount(text))}" : $"a picture, {Size(copy.Png!.Length)}";
    static string Size(long bytes) => bytes < 1000 ? $"{bytes} bytes" : bytes < 1_000_000 ? $"{bytes / 1000} KB" : FormattableString.Invariant($"{bytes / 1e6:0.0} MB");

    public void Dispose()
    {
        clipboard.Copied -= Copied;
        line.Dispose();
    }
}

/// <summary>Cuts what arrives on the clipboard's line into messages, however the bytes are cut up.</summary>
sealed class WindowsFrames(Action<Dictionary<string, object>> take)
{
    /// <summary>The longest message read. Windows may send up to 520 MB (a web page with its pictures); one that long is passed over.</summary>
    const int Longest = 2 * GuestFrame.LargestCopy, LongestEver = 520 * 1024 * 1024;

    byte[] pending = [];
    int filled;
    long skip;
    bool begun;

    public static byte[] Make(Dictionary<string, object> message)
    {
        var body = WindowsPropertyList.Write(message);
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>
    /// False when the line makes no sense any more and should start over. Before the first whole message, what is no message
    /// is the firmware's noise, and is dropped.
    /// </summary>
    public bool Feed(ReadOnlySpan<byte> bytes)
    {
        if (skip > 0)
        {
            var passed = (int)Math.Min(skip, bytes.Length);
            skip -= passed;
            bytes = bytes[passed..];
        }
        if (pending.Length < filled + bytes.Length) Array.Resize(ref pending, Math.Max(filled + bytes.Length, Math.Min(pending.Length * 2, Longest + 4)));
        bytes.CopyTo(pending.AsSpan(filled));
        filled += bytes.Length;
        var at = 0;
        while (filled - at >= 4)
        {
            var rest = pending.AsSpan(at, filled - at);
            var length = BinaryPrimitives.ReadInt32BigEndian(rest);
            var mark = rest[4..Math.Min(rest.Length, 12)];
            if (length is < 40 or > LongestEver || !"bplist00"u8.StartsWith(mark))
            {
                if (begun) return false;
                filled = 0;
                return true;
            }
            if (length > Longest)
            {
                var here = Math.Min(rest.Length, 4L + length);
                skip = 4L + length - here;
                at += (int)here;
                continue;
            }
            if (rest.Length < 4 + length) break;
            if (WindowsPropertyList.Read(rest.Slice(4, length)) is not { } message) return false;
            begun = true;
            take(message);
            at += 4 + length;
        }
        if (at > 0) { pending.AsSpan(at, filled - at).CopyTo(pending); filled -= at; }
        // A big copy's room isn't kept for the rest of the day.
        if (filled == 0 && pending.Length > 1 << 20) pending = [];
        return true;
    }
}

/// <summary>
/// Apple's binary property list, as much of it as Sparehost Companion's messages use: text, numbers, yes or no, bytes, lists
/// and dictionaries. In C#: string, long, double, bool, byte[], List of object, Dictionary of string and object.
/// </summary>
static class WindowsPropertyList
{
    /// <summary>No message of ours has more parts. A list may name one part many times, so without a limit a few bytes could stand for millions.</summary>
    const int MostParts = 10_000;

    /// <summary>Null for anything that isn't one with a dictionary at its top. Any program inside Windows may write to the port.</summary>
    public static Dictionary<string, object>? Read(ReadOnlySpan<byte> data)
    {
        try { return new Reader(data).Top(); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    ref struct Reader
    {
        readonly ReadOnlySpan<byte> data;
        readonly int place, mark;
        readonly long count, top, table;
        int parts;
        /// <summary>Bytes copied out so far. A list may name one large part many times, so the parts' count alone doesn't bound the memory.</summary>
        long copied;

        public Reader(ReadOnlySpan<byte> data)
        {
            this.data = data;
            if (data.Length < 40 || !data.StartsWith("bplist00"u8)) throw new InvalidDataException();
            var end = data.Length - 32;
            (place, mark) = (data[end + 6], data[end + 7]);
            (count, top, table) = (Number(end + 8, 8), Number(end + 16, 8), Number(end + 24, 8));
            if (count <= 0 || count > data.Length || place is < 1 or > 8 || mark is < 1 or > 8 || table < 8 || table > end - count * place) throw new InvalidDataException();
        }

        public Dictionary<string, object> Top() => Part(top, 0) as Dictionary<string, object> ?? throw new InvalidDataException();

        readonly long Number(long at, int size)
        {
            long value = 0;
            if (size == 16) { at += 8; size = 8; }
            foreach (var one in data.Slice(checked((int)at), size)) value = value << 8 | one;
            return value;
        }

        object Part(long index, int depth)
        {
            if (index < 0 || index >= count || depth > 16 || ++parts > MostParts) throw new InvalidDataException();
            var at = checked((int)Number(table + index * place, place));
            int kind = data[at] >> 4, low = data[at] & 15;
            at++;
            switch (kind)
            {
                case 0: return low == 9;
                case 1: return Number(at, 1 << Math.Min(low, 4));
                case 2: return low == 3 ? BinaryPrimitives.ReadDoubleBigEndian(data[at..]) : low == 2 ? BinaryPrimitives.ReadSingleBigEndian(data[at..]) : throw new InvalidDataException();
            }
            var length = low;
            if (low == 15) { var size = 1 << Math.Min(data[at] & 15, 3); length = checked((int)Number(at + 1, size)); at += 1 + size; }
            // Never more than a few times the message itself, however often it names the same part.
            if (kind is 4 or 5 or 6 && (length < 0 || (copied += kind == 6 ? 2L * length : length) > 4L * data.Length + 4096)) throw new InvalidDataException();
            switch (kind)
            {
                case 4: return data.Slice(at, length).ToArray();
                case 5: return Encoding.ASCII.GetString(data.Slice(at, length));
                case 6: return Encoding.BigEndianUnicode.GetString(data.Slice(at, checked(length * 2)));
                case 10:
                    var list = new List<object>();
                    for (var i = 0; i < length; i++) list.Add(Part(Number(at + (long)i * mark, mark), depth + 1));
                    return list;
                case 13:
                    var made = new Dictionary<string, object>();
                    for (var i = 0; i < length; i++)
                        made[Part(Number(at + (long)i * mark, mark), depth + 1) as string ?? throw new InvalidDataException()] = Part(Number(at + ((long)length + i) * mark, mark), depth + 1);
                    return made;
                default: throw new InvalidDataException();
            }
        }
    }

    public static byte[] Write(Dictionary<string, object> top)
    {
        // Every part gets a number, the top one first; lists and dictionaries hold the numbers of their parts.
        var all = new List<(object Value, int[] Inside)>();
        Gather(top);
        var made = new MemoryStream();
        var places = new List<long>();
        made.Write("bplist00"u8);
        foreach (var (value, inside) in all)
        {
            places.Add(made.Position);
            switch (value)
            {
                case bool yes: made.WriteByte(yes ? (byte)9 : (byte)8); break;
                case byte[] bytes: Head(4, bytes.Length); made.Write(bytes); break;
                case string text: Head(6, text.Length); made.Write(Encoding.BigEndianUnicode.GetBytes(text)); break;
                case List<object>: Head(10, inside.Length); foreach (var part in inside) Big(part, 4); break;
                case Dictionary<string, object>: Head(13, inside.Length / 2); foreach (var part in inside) Big(part, 4); break;
                default: made.WriteByte(0x13); Big(Convert.ToInt64(value), 8); break;
            }
        }
        var table = made.Position;
        foreach (var place in places) Big(place, 4);
        made.Write([0, 0, 0, 0, 0, 0, 4, 4]);
        Big(all.Count, 8); Big(0, 8); Big(table, 8);
        return made.ToArray();

        int Gather(object value)
        {
            var index = all.Count;
            all.Add((value, []));
            var inside = value switch
            {
                List<object> list => list.Select(Gather).ToArray(),
                Dictionary<string, object> pairs => [.. pairs.Keys.Select(Gather).ToArray(), .. pairs.Values.Select(Gather).ToArray()],
                _ => [],
            };
            all[index] = (value, inside);
            return index;
        }
        void Head(int kind, int length)
        {
            if (length < 15) { made.WriteByte((byte)(kind << 4 | length)); return; }
            made.WriteByte((byte)(kind << 4 | 15));
            made.WriteByte(0x12);
            Big(length, 4);
        }
        void Big(long value, int size) { for (var i = size - 1; i >= 0; i--) made.WriteByte((byte)(value >> 8 * i)); }
    }
}
