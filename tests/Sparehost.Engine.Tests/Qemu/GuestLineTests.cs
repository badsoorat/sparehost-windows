using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

public class GuestLineTests
{
    static byte[] Frame(string json) { var body = Encoding.UTF8.GetBytes(json); return [(byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body]; }

    [Fact]
    public void MessagesAreCutOutOfTheStream()
    {
        byte[] stream = [.. Frame("""{"t":"hello","build":1}"""), .. Frame("""{"t":"clip","text":"é 中文"}""")];
        foreach (var size in new[] { 1, 3, 9, 1000 })
        {
            var cutter = new GuestFrameCutter();
            var messages = stream.Chunk(size).SelectMany(part => cutter.Feed(part)!).ToList();
            Assert.Equal(["hello", "clip"], messages.Select(m => (string)m["t"]!));
            Assert.Equal("é 中文", (string)messages[1]["text"]!);
        }
    }

    [Theory]
    [InlineData("SeaBIOS (version")] [InlineData("\u001b[2J\u001b[01;01H")]
    public void TheFirmwaresNoiseIsNotAMessage(string noise) => Assert.Null(new GuestFrameCutter().Feed(Encoding.UTF8.GetBytes(noise)));

    [Fact]
    public void WhatIsNotAnObjectIsRefused()
    {
        foreach (var bad in new[] { "[1]", "\"x\"", "{oh}", "null", """{"t":"a","t":"b"}""" }) Assert.Null(new GuestFrameCutter().Feed(Frame(bad)));
        Assert.Null(new GuestFrameCutter().Feed([0, 0, 0, 0]));
        Assert.Null(new GuestFrameCutter().Feed([0x7F, 0, 0, 0]));
        Assert.Null(new GuestFrameCutter().Feed([0xFF, 0, 0, 0]));
    }

    [Fact]
    public void AFrameIsItsLengthAndItsText()
    {
        var frame = GuestFrame.Make(new JsonObject { ["t"] = "state", ["on"] = true });
        Assert.Equal(Frame("""{"t":"state","on":true}"""), frame);
    }

    [Fact]
    public void TextWinsOverAPictureAndTheRestStays()
    {
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 1, 2];
        Assert.Equal("a", (string)GuestClipboard.Message(new ClipboardContent("a", png))!["text"]!);
        var picture = GuestClipboard.Message(new ClipboardContent(null, png))!;
        Assert.Equal(png, GuestClipboard.Content(picture)!.Png);
        Assert.Null(GuestClipboard.Message(null));
        Assert.Null(GuestClipboard.Message(new ClipboardContent("", null)));
        Assert.Null(GuestClipboard.Message(new ClipboardContent(new string('a', GuestFrame.LargestCopy + 1), null)));
        Assert.Null(GuestClipboard.Content(new JsonObject { ["png"] = "not base64!" }));
        Assert.Null(GuestClipboard.Content(new JsonObject { ["png"] = Convert.ToBase64String("GIF89a..."u8) }));
        Assert.Null(GuestClipboard.Content(new JsonObject { ["text"] = 5 }));
    }

    // MARK: Whole lines, with this test as QEMU and the helper

    sealed class Inside : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sh-" + Guid.NewGuid().ToString("N")[..8]);
        readonly Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        readonly GuestFrameCutter cutter = new();
        readonly Queue<JsonObject> arrived = new();
        Socket? line;

        public Inside() { listener.Bind(new UnixDomainSocketEndPoint(Path)); listener.Listen(); }
        public async Task AcceptAsync() => line = await listener.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(5));
        public Task HelloAsync() => SayAsync("""{"t":"hello","build":1}""");
        public async Task SayAsync(string json) => await line!.SendAsync(Frame(json));
        public async Task SayRawAsync(byte[] bytes) => await line!.SendAsync(bytes);
        public async Task<JsonObject> HearAsync()
        {
            var buffer = new byte[65536];
            while (arrived.Count == 0)
            {
                var count = await line!.ReceiveAsync(buffer).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotEqual(0, count);
                foreach (var message in cutter.Feed(buffer.AsSpan(0, count))!) arrived.Enqueue(message);
            }
            return arrived.Dequeue();
        }
        public async Task<bool> IsQuietAsync()
        {
            await Task.Delay(200);
            return arrived.Count == 0 && line!.Available == 0;
        }
        public void Dispose() { line?.Dispose(); listener.Dispose(); File.Delete(Path); }
    }

    sealed class Clipboard : IHostClipboard
    {
        public ClipboardContent? Content;
        public TaskCompletionSource<ClipboardContent> Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action? Copied;
        public void Copy(string text) { Content = new ClipboardContent(text, null); Copied?.Invoke(); }
        public Task<ClipboardContent?> ReadAsync(CancellationToken cancel = default) => Task.FromResult(Content);
        public Task WriteAsync(ClipboardContent content, CancellationToken cancel = default) { Content = content; Written.TrySetResult(content); return Task.CompletedTask; }
    }

    [Fact]
    public async Task TurnedOnLateItCarriesWhatIsCopied()
    {
        using var inside = new Inside();
        var clipboard = new Clipboard { Content = new ClipboardContent("before", null) };
        using var sync = new GuestClipboard(inside.Path, clipboard, on: false, _ => { });
        await inside.AcceptAsync();
        sync.Line.SetOpen(true);
        await inside.HelloAsync();
        Assert.False((bool)(await inside.HearAsync())["on"]!);

        // Off: nothing crosses, either way.
        clipboard.Copy("secret");
        await inside.SayAsync("""{"t":"clip","text":"from inside"}""");
        Assert.True(await inside.IsQuietAsync());
        Assert.False(clipboard.Written.Task.IsCompleted);

        // On, long after the helper came: it is told, and gets what is on the clipboard now.
        await sync.SetOnAsync(true);
        Assert.True((bool)(await inside.HearAsync())["on"]!);
        Assert.Equal("secret", (string)(await inside.HearAsync())["text"]!);
        clipboard.Copy("later");
        Assert.Equal("later", (string)(await inside.HearAsync())["text"]!);
        await inside.SayAsync("""{"t":"clip","text":"from inside"}""");
        Assert.Equal("from inside", (await clipboard.Written.Task.WaitAsync(TimeSpan.FromSeconds(5))).Text);
        Assert.True(await inside.IsQuietAsync());   // what just crossed isn't sent back

        await sync.SetOnAsync(false);
        Assert.False((bool)(await inside.HearAsync())["on"]!);
        clipboard.Copy("off again");
        Assert.True(await inside.IsQuietAsync());
    }

    [Fact]
    public async Task ACopyMadeBeforeTheHelperCameWaitsForIt()
    {
        using var inside = new Inside();
        var clipboard = new Clipboard();
        using var sync = new GuestClipboard(inside.Path, clipboard, on: true, _ => { });
        await inside.AcceptAsync();
        clipboard.Copy("early");
        sync.Line.SetOpen(true);                             // the firmware, for a moment: it gets nothing
        Assert.True(await inside.IsQuietAsync());
        sync.Line.SetOpen(false);
        await inside.AcceptAsync();
        sync.Line.SetOpen(true);
        await inside.HelloAsync();
        Assert.True((bool)(await inside.HearAsync())["on"]!);
        Assert.Equal("early", (string)(await inside.HearAsync())["text"]!);
    }

    [Fact]
    public async Task ANewHelperNeverGetsHalfAMessage()
    {
        using var inside = new Inside();
        var clipboard = new Clipboard();
        using var sync = new GuestClipboard(inside.Path, clipboard, on: true, _ => { });
        await inside.AcceptAsync();
        sync.Line.SetOpen(true);
        await inside.HelloAsync();
        await inside.HearAsync();
        await inside.SayRawAsync([0, 0, 1, 0, (byte)'{']);   // it was ended in the middle of a message
        sync.Line.SetOpen(false);
        await inside.AcceptAsync();                          // the line is connected anew
        sync.Line.SetOpen(true);
        await inside.HelloAsync();
        Assert.True((bool)(await inside.HearAsync())["on"]!);
        await inside.SayAsync("""{"t":"clip","text":"whole"}""");
        Assert.Equal("whole", (await clipboard.Written.Task.WaitAsync(TimeSpan.FromSeconds(5))).Text);
    }

    [Fact]
    public async Task QuestionsGetTheirOwnAnswers()
    {
        using var inside = new Inside();
        using var agent = new GuestAgent(inside.Path);
        await inside.AcceptAsync();
        var early = await Assert.ThrowsAsync<Failure>(() => agent.AskAsync("state"));
        Assert.Contains("isn't answering yet", early.Message);

        agent.Line.SetOpen(true);
        var asking = agent.AskAsync("awake", new Dictionary<string, string> { ["on"] = "true" });
        var question = await inside.HearAsync();
        Assert.Equal(("awake", "true"), ((string)question["do"]!, (string)question["on"]!));
        await inside.SayAsync("""{"id":"someone else","ok":"true"}""");
        await inside.SayAsync($$"""{"id":"{{question["id"]}}","ok":"true","awake":"true","number":5}""");
        var answer = await asking.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("true", answer["awake"]);
        Assert.False(answer.ContainsKey("number"));

        var refused = agent.AskAsync("passwordless");
        question = await inside.HearAsync();
        await inside.SayAsync($$"""{"id":"{{question["id"]}}","ok":"false","error":"A new password is needed."}""");
        Assert.Equal("A new password is needed.", (await Assert.ThrowsAsync<Failure>(() => refused)).Message);

        var slow = await Assert.ThrowsAsync<Failure>(() => agent.AskAsync("state", patience: TimeSpan.FromMilliseconds(50)));
        Assert.Contains("too long", slow.Message);
    }
}
