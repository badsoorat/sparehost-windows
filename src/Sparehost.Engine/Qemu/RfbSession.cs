using System.Buffers.Binary;
using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>The mouse pointer's picture as the machine draws it: blue, green, red, alpha for each pixel. 0 x 0: hidden.</summary>
public sealed record PointerShape(int Width, int Height, int HotX, int HotY, byte[] Pixels);

/// <summary>
/// A machine's screen over QEMU's VNC socket: the protocol (RFB 3.8) as bytes in, bytes out, with no socket of its own, so it
/// can be tested. Asks for plain pixels (the socket is on this computer, so nothing needs squeezing), size changes, the
/// pointer's shape, and QEMU's own key message, which carries a key's place and not its letter. Not thread-safe: its owner is.
/// </summary>
public sealed class RfbSession
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>Blue, green, red, unused for each pixel, row by row from the top.</summary>
    public byte[] Pixels { get; private set; } = [];
    public bool HasExtendedKeys { get; private set; }

    /// <summary>Connected: the size is known and the first picture is asked for.</summary>
    public event Action? Ready;
    /// <summary>One whole update arrived. The rectangle around what changed; empty (width 0) when no pixel did.</summary>
    public event Action<int, int, int, int>? Updated;
    public event Action<PointerShape>? PointerChanged;

    enum Step { Version, SecurityCount, SecurityTypes, SecurityResult, FailureLength, FailureText, ServerInit, Name, Message, Update, Rectangle, Raw, Cursor, Colours, CutText, Skip }

    const int Largest = 16384;
    Step step = Step.Version;
    int need = 12, have;
    byte[] piece = new byte[64];
    int rectangles;
    (int X, int Y, int Width, int Height) rect;
    int rawDone;
    int left, top, right, bottom;     // what changed in this update
    readonly MemoryStream outgoing = new();

    /// <summary>The bytes to send now.</summary>
    public byte[] TakeOutgoing()
    {
        var bytes = outgoing.ToArray();
        outgoing.SetLength(0);
        return bytes;
    }

    // MARK: What Sparehost sends

    /// <summary>Asks for what changed, or for everything.</summary>
    public void RequestUpdate(bool everything = false)
    {
        outgoing.Write([3, everything ? (byte)0 : (byte)1]);
        Put16(0); Put16(0); Put16(Width); Put16(Height);
    }

    /// <summary><paramref name="buttons"/>: 1 left, 2 middle, 4 right, 8 wheel up, 16 wheel down.</summary>
    public void Pointer(int x, int y, int buttons)
    {
        outgoing.Write([5, (byte)buttons]);
        Put16(Math.Clamp(x, 0, Math.Max(Width - 1, 0))); Put16(Math.Clamp(y, 0, Math.Max(Height - 1, 0)));
    }

    /// <summary>A key by its place on a PC keyboard (PcKeys).</summary>
    public void Key(byte place, bool down)
    {
        outgoing.Write([255, 0]);
        Put16(down ? 1 : 0); Put32(0); Put32(place);
    }

    /// <summary>
    /// QEMU looks at the screen ever more rarely while it stays still, down to every 3 seconds; any message like this one (an
    /// empty clipboard, which goes nowhere) makes it look 30 times a second again.
    /// </summary>
    public void StayQuick() => outgoing.Write([6, 0, 0, 0, 0, 0, 0, 0]);

    void Put16(int value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value); outgoing.Write(b); }
    void Put32(int value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); outgoing.Write(b); }

    // MARK: What QEMU sends

    /// <summary>Takes bytes as they come, however they are cut up. Throws Failure when they make no sense.</summary>
    public void Receive(ReadOnlySpan<byte> input)
    {
        while (!input.IsEmpty)
        {
            switch (step)
            {
                case Step.Raw:
                {
                    // Straight into the picture, row by row.
                    int row = rect.Width * 4, total = row * rect.Height;
                    while (rawDone < total && !input.IsEmpty)
                    {
                        var inRow = rawDone % row;
                        var count = Math.Min(row - inRow, input.Length);
                        input[..count].CopyTo(Pixels.AsSpan(((rect.Y + rawDone / row) * Width + rect.X) * 4 + inRow));
                        rawDone += count;
                        input = input[count..];
                    }
                    if (rawDone == total) NextRectangle();
                    break;
                }
                case Step.Skip:
                {
                    var count = Math.Min(need, input.Length);
                    input = input[count..];
                    need -= count;
                    if (need == 0) Expect(Step.Message, 1);
                    break;
                }
                default:
                {
                    var count = Math.Min(need - have, input.Length);
                    if (piece.Length < need) Array.Resize(ref piece, need);
                    input[..count].CopyTo(piece.AsSpan(have));
                    have += count;
                    input = input[count..];
                    if (have == need) Handle(piece.AsSpan(0, need));
                    break;
                }
            }
        }
    }

    void Expect(Step next, int count) { step = next; need = count; have = 0; }
    static int U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b[at..]);
    static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b[at..]);

    void Handle(ReadOnlySpan<byte> b)
    {
        switch (step)
        {
            case Step.Version:
                if (!b.StartsWith("RFB 003."u8)) throw new Failure("The machine's screen didn't answer as expected.");
                outgoing.Write("RFB 003.008\n"u8);
                Expect(Step.SecurityCount, 1);
                break;
            case Step.SecurityCount:
                if (b[0] == 0) Expect(Step.FailureLength, 4); else Expect(Step.SecurityTypes, b[0]);
                break;
            case Step.SecurityTypes:
                if (!b.Contains((byte)1)) throw new Failure("The machine's screen asks for a password.");
                outgoing.WriteByte(1);
                Expect(Step.SecurityResult, 4);
                break;
            case Step.SecurityResult:
                if (U32(b, 0) != 0) { Expect(Step.FailureLength, 4); break; }
                outgoing.WriteByte(1);   // shared
                Expect(Step.ServerInit, 24);
                break;
            case Step.FailureLength:
                var length = (int)Math.Min(U32(b, 0), 4096);
                if (length == 0) throw new Failure("The machine's screen refused the connection.");
                Expect(Step.FailureText, length);
                break;
            case Step.FailureText: throw new Failure("The machine's screen refused the connection: " + Encoding.UTF8.GetString(b));
            case Step.ServerInit:
                Resize(U16(b, 0), U16(b, 2));
                var name = U32(b, 20);
                if (name > 4096) throw new Failure("The machine's screen didn't answer as expected.");
                if (name == 0) Begin(); else Expect(Step.Name, (int)name);
                break;
            case Step.Name: Begin(); break;
            case Step.Message:
                switch (b[0])
                {
                    case 0: Expect(Step.Update, 3); break;
                    case 1: Expect(Step.Colours, 5); break;
                    case 2: Expect(Step.Message, 1); break;   // bell
                    case 3: Expect(Step.CutText, 7); break;
                    default: throw new Failure($"The machine's screen sent something unknown ({b[0]}).");
                }
                break;
            case Step.Update:
                rectangles = U16(b, 1);
                left = top = int.MaxValue; right = bottom = 0;
                if (rectangles == 0) FinishUpdate(); else Expect(Step.Rectangle, 12);
                break;
            case Step.Rectangle: Rectangle(b); break;
            case Step.Cursor: Shape(b); NextRectangle(); break;
            case Step.Colours: SkipBytes((uint)U16(b, 3) * 6); break;
            case Step.CutText: SkipBytes(U32(b, 3)); break;
        }
    }

    void SkipBytes(uint count)
    {
        if (count > int.MaxValue) throw new Failure("The machine's screen didn't answer as expected.");
        if (count == 0) Expect(Step.Message, 1); else Expect(Step.Skip, (int)count);
    }

    void Begin()
    {
        // 32 bits a pixel, little-endian, red at 16, green at 8, blue at 0: IScreen's order.
        outgoing.Write([0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0]);
        int[] kinds = [0, -223, -239, -257, -258];   // plain pixels; size; pointer shape; pointer kind; key places
        outgoing.Write([2, 0]);
        Put16(kinds.Length);
        foreach (var kind in kinds) Put32(kind);
        RequestUpdate(everything: true);
        Expect(Step.Message, 1);
        Ready?.Invoke();
    }

    void Rectangle(ReadOnlySpan<byte> b)
    {
        rect = (U16(b, 0), U16(b, 2), U16(b, 4), U16(b, 6));
        var (x, y, w, h) = rect;
        switch ((int)U32(b, 8))
        {
            case 0:
                if (x + w > Width || y + h > Height) throw new Failure("The machine's screen drew outside itself.");
                if (w * h == 0) { NextRectangle(); break; }
                left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x + w); bottom = Math.Max(bottom, y + h);
                rawDone = 0;
                step = Step.Raw;
                break;
            case -223:
                Resize(w, h);
                left = top = 0; right = w; bottom = h;
                NextRectangle();
                break;
            case -239:
                if (w > 512 || h > 512) throw new Failure("The machine's pointer is too large.");
                if (w * h == 0) { PointerChanged?.Invoke(new PointerShape(0, 0, 0, 0, [])); NextRectangle(); }
                else Expect(Step.Cursor, w * h * 4 + (w + 7) / 8 * h);
                break;
            case -257: NextRectangle(); break;
            case -258: HasExtendedKeys = true; NextRectangle(); break;
            case var other: throw new Failure($"The machine's screen used a format Sparehost didn't ask for ({other}).");
        }
    }

    void Shape(ReadOnlySpan<byte> b)
    {
        var (hotX, hotY, w, h) = rect;
        var shape = new byte[w * h * 4];
        var stride = (w + 7) / 8;
        for (var row = 0; row < h; row++)
            for (var column = 0; column < w; column++)
            {
                if ((b[w * h * 4 + row * stride + column / 8] & 0x80 >> column % 8) == 0) continue;
                var i = (row * w + column) * 4;
                b.Slice(i, 3).CopyTo(shape.AsSpan(i));
                shape[i + 3] = 255;
            }
        PointerChanged?.Invoke(new PointerShape(w, h, hotX, hotY, shape));
    }

    void NextRectangle()
    {
        if (--rectangles > 0) Expect(Step.Rectangle, 12); else FinishUpdate();
    }

    void FinishUpdate()
    {
        Expect(Step.Message, 1);
        if (right > left && bottom > top) Updated?.Invoke(left, top, right - left, bottom - top); else Updated?.Invoke(0, 0, 0, 0);
    }

    void Resize(int width, int height)
    {
        if (width is <= 0 or > Largest || height is <= 0 or > Largest) throw new Failure("The size of the machine's screen makes no sense.");
        Width = width; Height = height;
        Pixels = new byte[width * height * 4];
    }
}
