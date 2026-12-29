using System.Buffers.Binary;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

public class ScreenTests
{
    static byte[] Be16(params int[] values) => values.SelectMany(v => new[] { (byte)(v >> 8), (byte)v }).ToArray();
    static byte[] Be32(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); return b; }
    static byte[] Update(params byte[][] rectangles) => [0, 0, .. Be16(rectangles.Length), .. rectangles.SelectMany(r => r)];
    static byte[] Rectangle(int x, int y, int w, int h, int kind, params byte[] data) => [.. Be16(x, y, w, h), .. Be32(kind), .. data];

    static readonly byte[] Hello = [.. "RFB 003.008\n"u8, 1, 1, 0, 0, 0, 0, .. Be16(4, 3), .. new byte[16], .. Be32(4), .. "QEMU"u8];

    static RfbSession Connected()
    {
        var session = new RfbSession();
        session.Receive(Hello);
        session.TakeOutgoing();
        return session;
    }

    [Fact]
    public void ConnectsWhereverTheBytesAreCut()
    {
        foreach (var size in new[] { 1, 5, 1000 })
        {
            var session = new RfbSession();
            var ready = 0;
            session.Ready += () => ready++;
            foreach (var part in Hello.Chunk(size)) session.Receive(part);
            Assert.Equal((1, 4, 3), (ready, session.Width, session.Height));
            var sent = session.TakeOutgoing();
            Assert.Equal([.. "RFB 003.008\n"u8, 1, 1], sent[..14]);
            Assert.Equal([0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0], sent[14..34]);
            Assert.Equal([2, 0, 0, 5], sent[34..38]);
            Assert.Equal([3, 0, 0, 0, 0, 0, 0, 4, 0, 3], sent[58..]);
            Assert.Empty(session.TakeOutgoing());
        }
    }

    [Fact]
    public void PixelsLandWhereTheyBelongAndTheChangeIsReported()
    {
        byte[] block = [1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0, 10, 11, 12, 0];
        var message = Update(Rectangle(1, 1, 2, 2, 0, block), Rectangle(0, 0, 1, 1, 0, 99, 98, 97, 0));
        foreach (var size in new[] { 1, 7, 1000 })
        {
            var session = Connected();
            var changes = new List<(int, int, int, int)>();
            session.Updated += (x, y, w, h) => changes.Add((x, y, w, h));
            foreach (var part in message.Chunk(size)) session.Receive(part);
            Assert.Equal([(0, 0, 3, 3)], changes);
            Assert.Equal(99, session.Pixels[0]);
            Assert.Equal(block[..8], session.Pixels[(4 * 4 + 4)..(4 * 4 + 12)]);
            Assert.Equal(block[8..], session.Pixels[(8 * 4 + 4)..(8 * 4 + 12)]);
            Assert.Equal(0, session.Pixels[4]);
        }
    }

    [Fact]
    public void ANewSizeReportsTheWholePicture()
    {
        var session = Connected();
        (int, int, int, int) change = default;
        session.Updated += (x, y, w, h) => change = (x, y, w, h);
        session.Receive(Update(Rectangle(0, 0, 6, 5, -223), Rectangle(0, 0, 0, 0, -258)));
        Assert.Equal((6, 5, 6 * 5 * 4), (session.Width, session.Height, session.Pixels.Length));
        Assert.Equal((0, 0, 6, 5), change);
        Assert.True(session.HasExtendedKeys);
        // Notes without pixels change nothing.
        session.Receive(Update(Rectangle(1, 0, 6, 5, -257)));
        Assert.Equal((0, 0, 0, 0), change);
    }

    [Fact]
    public void ThePointersShapeTakesItsMask()
    {
        var session = Connected();
        PointerShape? shape = null;
        session.PointerChanged += taken => shape = taken;
        session.Receive(Update(Rectangle(1, 0, 2, 1, -239, 1, 2, 3, 0, 4, 5, 6, 0, 0b0100_0000)));
        Assert.Equal((2, 1, 1, 0), (shape!.Width, shape.Height, shape.HotX, shape.HotY));
        Assert.Equal([0, 0, 0, 0, 4, 5, 6, 255], shape.Pixels);
        session.Receive(Update(Rectangle(0, 0, 0, 0, -239)));
        Assert.Equal(0, shape.Width);
    }

    [Fact]
    public void OtherMessagesArePassedOver()
    {
        var session = Connected();
        var updates = 0;
        session.Updated += (_, _, _, _) => updates++;
        session.Receive([2, 3, 0, 0, 0, .. Be32(3), 65, 66, 67, 1, 0, 0, 0, 0, 1, 1, 2, 3, 4, 5, 6, .. Update()]);
        Assert.Equal(1, updates);
    }

    [Fact]
    public void NonsenseEndsTheConnection()
    {
        Assert.Throws<Failure>(() => new RfbSession().Receive("HTTP/1.1 200"u8));
        Assert.Throws<Failure>(() => Connected().Receive(Update(Rectangle(3, 0, 2, 1, 0))));
        Assert.Throws<Failure>(() => Connected().Receive(Update(Rectangle(0, 0, 1, 1, 5))));
        Assert.Throws<Failure>(() => Connected().Receive(Update(Rectangle(0, 0, 40000, 2, -223))));
        Assert.Throws<Failure>(() => Connected().Receive([77]));
        var refused = Assert.Throws<Failure>(() => new RfbSession().Receive([.. "RFB 003.008\n"u8, 0, .. Be32(4), .. "busy"u8]));
        Assert.EndsWith("busy", refused.Message);
    }

    [Fact]
    public void KeysAndPointerAreQemusOwnMessages()
    {
        var session = Connected();
        session.Key(0x1E, true);
        Assert.Equal([255, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0x1E], session.TakeOutgoing());
        session.Pointer(2, 99, 1);
        Assert.Equal([5, 1, 0, 2, 0, 2], session.TakeOutgoing());   // held inside the picture
        session.StayQuick();
        Assert.Equal(8, session.TakeOutgoing().Length);
    }

    [Theory]
    [InlineData(30, 0x1E)] [InlineData(1, 0x01)] [InlineData(28, 0x1C)] [InlineData(57, 0x39)] [InlineData(87, 0x57)] [InlineData(88, 0x58)] [InlineData(86, 0x56)]
    [InlineData(96, 0x9C)] [InlineData(97, 0x9D)] [InlineData(98, 0xB5)] [InlineData(100, 0xB8)]
    [InlineData(102, 0xC7)] [InlineData(103, 0xC8)] [InlineData(104, 0xC9)] [InlineData(105, 0xCB)] [InlineData(106, 0xCD)] [InlineData(107, 0xCF)]
    [InlineData(108, 0xD0)] [InlineData(109, 0xD1)] [InlineData(110, 0xD2)] [InlineData(111, 0xD3)] [InlineData(119, 0xC6)] [InlineData(99, 0x54)]
    [InlineData(125, 0xDB)] [InlineData(126, 0xDC)] [InlineData(127, 0xDD)] [InlineData(113, 0xA0)] [InlineData(183, 0x5D)]
    public void KeysHavePcPlaces(int evdev, int place) => Assert.Equal((byte)place, PcKeys.FromEvdev(evdev));

    [Fact]
    public void EveryKeyOfAFullKeyboardIsThereAndHasItsOwnPlace()
    {
        int[] full = [.. Enumerable.Range(1, 83), 86, 87, 88, 96, 97, 98, 99, 100, .. Enumerable.Range(102, 10), 113, 114, 115, 119, 125, 126, 127];
        Assert.All(full, code => Assert.NotNull(PcKeys.FromEvdev(code)));
        var places = Enumerable.Range(0, 256).Select(PcKeys.FromEvdev).OfType<byte>().ToList();
        Assert.Equal(places.Count, places.Distinct().Count());
        Assert.Null(PcKeys.FromEvdev(0));
        Assert.Null(PcKeys.FromEvdev(-1));
        Assert.Null(PcKeys.FromEvdev(100_000));
    }

    [Fact]
    public void AUsKeyboardTypesAllOfAscii()
    {
        for (var c = ' '; c <= '~'; c++) Assert.NotNull(UsKeyboard.Key(c));
        Assert.Equal((30, false), UsKeyboard.Key('a'));
        Assert.Equal((30, true), UsKeyboard.Key('A'));
        Assert.Equal((2, true), UsKeyboard.Key('!'));
        Assert.Equal((41, true), UsKeyboard.Key('~'));
        Assert.Equal((43, true), UsKeyboard.Key('|'));
        Assert.Equal((53, true), UsKeyboard.Key('?'));
        Assert.Equal((12, true), UsKeyboard.Key('_'));
        Assert.Equal((28, false), UsKeyboard.Key('\n'));
        foreach (var c in "é€ñ中\r\a") Assert.Null(UsKeyboard.Key(c));
        // No two characters are the same press.
        Assert.Equal(95, Enumerable.Range(' ', 95).Select(c => UsKeyboard.Key((char)c)).Distinct().Count());
    }

    [Fact]
    public void ACharacterIsOneWholePress()
    {
        Assert.Equal([(30, true), (30, false)], KeyStrokes.Character(30, shift: false));
        Assert.Equal([(42, true), (30, true), (30, false), (42, false)], KeyStrokes.Character(30, shift: true));
        Assert.Equal(48, KeyStrokes.RestAfter(4).TotalMilliseconds);
    }
}
