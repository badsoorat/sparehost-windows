using System.Net.Sockets;
using System.Text;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

public class WindowsCompanionTests
{
    static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 1, 2];

    [Fact]
    public void TheHelpersFilesFitWindowsAndThisSparehost()
    {
        var files = WindowsCompanionDisk.Files;
        Assert.Equal(["companion/SparehostCompanion.cs", "companion/setup.cmd", "companion/add.cmd"], files.Select(file => file.Path));
        Assert.Equal([0xEF, 0xBB, 0xBF, (byte)'/'], files[0].Data[..4]);
        Assert.Contains($"const int Build = {WindowsCompanion.Build};", WindowsCompanionSource.Text);
        Assert.Contains($@"Global\{WindowsCompanion.Port}", WindowsCompanionSource.Text);
        Assert.Contains($@"Global\{WindowsClipboard.Port}", WindowsCompanionSource.Text);
        // Both processors' compilers are looked for.
        Assert.Contains("FrameworkArm64", WindowsScripts.Setup);
        Assert.Contains("Framework64", WindowsScripts.Setup);
        Assert.DoesNotContain("Mac", WindowsScripts.Setup);
        // The Run box takes no more, and every character must have a key.
        Assert.True(WindowsCompanionDisk.Command.Length < 259);
        Assert.All(WindowsCompanionDisk.Command, c => Assert.NotNull(UsKeyboard.Key(c)));
    }

    [Fact]
    public void TheLinesWords()
    {
        Assert.Equal("""{"on":"true","do":"awake","id":"a"}""" + "\n", Encoding.UTF8.GetString(WindowsCompanion.Question("awake", new Dictionary<string, string> { ["on"] = "true" }, "a")));
        Assert.Equal("true", WindowsCompanion.Answer("""{"id":"a","ok":"true","awake":"true","n":5}"""u8)!["awake"]);
        foreach (var bad in new[] { "half a li", "[1]", "{}", """{"id":"a","id":"b"}""", "\"x\"", "", "\u001b[2J" }) Assert.Null(WindowsCompanion.Answer(Encoding.UTF8.GetBytes(bad)));
    }

    // MARK: The clipboard's words

    [Fact]
    public void APropertyListComesBackAsItWas()
    {
        var long1 = new string('é', 5000);
        var message = new Dictionary<string, object>
        {
            ["t"] = "clip", ["on"] = true, ["off"] = false, ["total"] = 1234567890123L, ["when"] = 1.5,
            ["items"] = new List<object> { new Dictionary<string, object> { ["data"] = Enumerable.Range(0, 70000).Select(i => (byte)i).ToArray(), ["words"] = long1 + "中文", ["none"] = Array.Empty<byte>() } },
        };
        Assert.Equivalent(message, WindowsPropertyList.Read(WindowsPropertyList.Write(message)), strict: true);
    }

    /// <summary>What Python's plistlib (another program's writer) makes of {"t": "ping", "n": 300, "items": [{"public.png": b"abc"}]}.</summary>
    [Fact]
    public void AnotherProgramsListIsRead()
    {
        var made = Convert.FromBase64String(PythonsList);
        var message = WindowsPropertyList.Read(made)!;
        Assert.Equal("ping", message["t"]);
        Assert.Equal(300L, message["n"]);
        Assert.Equal("abc"u8.ToArray(), ((Dictionary<string, object>)((List<object>)message["items"])[0])["public.png"]);
    }
    const string PythonsList = "YnBsaXN0MDDTAQIDBAgJVWl0ZW1zUW5RdKEF0QYHWnB1YmxpYy5wbmdDYWJjEQEsVHBpbmcIDxUXGRseKS0wAAAAAAAAAQEAAAAAAAAACgAAAAAAAAAAAAAAAAAAADU=";

    [Fact]
    public void BadListsAreRefusedAndNeverEndSparehost()
    {
        var good = WindowsPropertyList.Write(new() { ["t"] = "clip", ["items"] = new List<object> { new Dictionary<string, object> { ["public.png"] = Png } } });
        Assert.Null(WindowsPropertyList.Read([]));
        Assert.Null(WindowsPropertyList.Read(new byte[100]));
        for (var at = 0; at < good.Length; at++)
            foreach (var value in new byte[] { 0, 0x0F, 0x7F, 0xAF, 0xDF, 0xFF })
            {
                var bad = (byte[])good.Clone();
                bad[at] = value;
                WindowsPropertyList.Read(bad);   // anything but an exception
            }
        // A list that holds itself, and one that names the same part very often.
        var inside = new List<object>();
        for (var depth = 0; depth < 12; depth++) inside = [.. Enumerable.Repeat((object)inside, 3)];
        Assert.Null(WindowsPropertyList.Read(WindowsPropertyList.Write(new() { ["x"] = inside })));
    }

    [Fact]
    public void MessagesAreCutOutOfTheStreamAndNoiseIsDropped()
    {
        byte[] ping = WindowsFrames.Make(new() { ["t"] = "ping" }), state = WindowsFrames.Make(new() { ["t"] = "state", ["on"] = true });
        foreach (var size in new[] { 1, 3, 9, 1000 })
        {
            var got = new List<string>();
            var frames = new WindowsFrames(message => got.Add((string)message["t"]));
            Assert.All(((byte[])[.. ping, .. state, .. ping]).Chunk(size), part => Assert.True(frames.Feed(part)));
            Assert.Equal(["ping", "state", "ping"], got);
            Assert.False(frames.Feed("BdsDxe: loading"u8));   // after messages it is no noise but a broken line
        }
        var after = new List<string>();
        var noisy = new WindowsFrames(message => after.Add((string)message["t"]));
        foreach (var noise in new[] { "\u001b[2J\u001b[01;01H", "BdsDxe: loading" }) Assert.True(noisy.Feed(Encoding.UTF8.GetBytes(noise)));
        Assert.True(noisy.Feed(ping.AsSpan(4)));   // the middle of a message
        Assert.True(noisy.Feed(ping));
        Assert.Equal(["ping"], after);
    }

    [Fact]
    public void AMessageTooLongIsPassedOver()
    {
        var got = new List<string>();
        var frames = new WindowsFrames(message => got.Add((string)message["t"]));
        var ping = WindowsFrames.Make(new() { ["t"] = "ping" });
        const int length = 200 * 1024 * 1024;
        Assert.True(frames.Feed(ping));
        Assert.True(frames.Feed([length >> 24, (length >> 16) & 255, (length >> 8) & 255, length & 255, .. "bplist00"u8]));
        var piece = new byte[1 << 20];
        long left = length - 8;
        for (; left > piece.Length; left -= piece.Length) Assert.True(frames.Feed(piece));
        Assert.True(frames.Feed([.. new byte[left], .. ping]));
        Assert.Equal(["ping", "ping"], got);
    }

    [Fact]
    public void TextWinsOverAPictureAndFilesStay()
    {
        var kinds = (Dictionary<string, object>)((List<object>)WindowsClipboard.Message(new ClipboardContent("é", Png))!["items"])[0];
        Assert.Equal("é", Encoding.UTF8.GetString((byte[])kinds["public.utf8-plain-text"]));
        Assert.Single(kinds);
        Assert.Equal(Png, WindowsClipboard.Content(WindowsClipboard.Message(new ClipboardContent(null, Png))!)!.Png);
        Assert.Null(WindowsClipboard.Message(null));
        Assert.Null(WindowsClipboard.Message(new ClipboardContent(new string('a', GuestFrame.LargestCopy + 1), null)));
        Assert.Null(WindowsClipboard.Content(new() { ["t"] = "clip", ["items"] = new List<object> { new Dictionary<string, object> { ["public.png"] = "GIF89a..."u8.ToArray() } } }));
        Assert.Null(WindowsClipboard.Content(new() { ["t"] = "files", ["items"] = new List<object> { new Dictionary<string, object> { ["name"] = "a.txt" } } }));
        Assert.Null(WindowsClipboard.Content(new() { ["t"] = "clip", ["items"] = "x" }));
    }

    // MARK: Whole lines, with this test as QEMU and Windows

    sealed class Windows : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sw-" + Guid.NewGuid().ToString("N")[..8]);
        readonly Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Socket? line;
        public Windows() { listener.Bind(new UnixDomainSocketEndPoint(Path)); listener.Listen(); }
        public async Task AcceptAsync() { line?.Dispose(); line = await listener.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        public async Task SayAsync(byte[] bytes) => await line!.SendAsync(bytes);
        public Task SayAsync(Dictionary<string, object> message) => SayAsync(WindowsFrames.Make(message));
        public async Task<byte[]> HearAsync(int count)
        {
            var bytes = new byte[count];
            for (var got = 0; got < count;)
            {
                var now = await line!.ReceiveAsync(bytes.AsMemory(got)).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
                Assert.NotEqual(0, now);
                got += now;
            }
            return bytes;
        }
        public async Task<Dictionary<string, object>> HearMessageAsync()
        {
            var head = await HearAsync(4);
            return WindowsPropertyList.Read(await HearAsync(head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3]))!;
        }
        public async Task<Dictionary<string, string>> HearQuestionAsync()
        {
            var words = new List<byte>();
            while (words.LastOrDefault() != '\n') words.AddRange(await HearAsync(1));
            return WindowsCompanion.Answer(words.ToArray().AsSpan())!;
        }
        public async Task<bool> IsQuietAsync() { await Task.Delay(200); return line!.Available == 0; }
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

    static string Text(Dictionary<string, object> message) => WindowsClipboard.Content(message)!.Text!;
    static readonly Dictionary<string, object> Ping = new() { ["t"] = "ping" };

    [Fact]
    public async Task ACopyWaitsForWindowsAndGoesBothWays()
    {
        using var windows = new Windows();
        var clipboard = new Clipboard { Content = new ClipboardContent("before", null) };
        var log = new List<string>();
        using var sync = new WindowsClipboard(windows.Path, clipboard, on: true, words => { lock (log) log.Add(words); });
        await windows.AcceptAsync();
        sync.SetOpen(true);
        await windows.SayAsync("BdsDxe: loading"u8.ToArray());   // the firmware
        clipboard.Copy("secret words");
        Assert.True(await windows.IsQuietAsync());

        await windows.SayAsync(Ping);
        var state = await windows.HearMessageAsync();
        Assert.Equal(("state", true), (state["t"], state["on"]));
        Assert.Equal("secret words", Text(await windows.HearMessageAsync()));
        await windows.SayAsync(Ping);
        await windows.SayAsync(WindowsClipboard.Message(new ClipboardContent("from Windows", null))!);
        Assert.Equal("from Windows", (await clipboard.Written.Task.WaitAsync(TimeSpan.FromSeconds(5))).Text);
        Assert.True(await windows.IsQuietAsync());   // what just crossed isn't sent back

        await sync.SetOnAsync(false);
        Assert.Equal(false, (await windows.HearMessageAsync())["on"]);
        clipboard.Copy("off");
        clipboard.Written = new();
        await windows.SayAsync(WindowsClipboard.Message(new ClipboardContent("no", null))!);
        Assert.True(await windows.IsQuietAsync());
        Assert.False(clipboard.Written.Task.IsCompleted);
        lock (log) Assert.DoesNotContain(log, words => words.Contains("secret") || words.Contains("from Windows"));

        // Windows restarts: a new line, and nothing is said on it before Windows speaks.
        sync.SetOpen(false);
        await windows.AcceptAsync();
        sync.SetOpen(true);
        await sync.SetOnAsync(true);
        Assert.True(await windows.IsQuietAsync());
        await windows.SayAsync(Ping);
        Assert.Equal(true, (await windows.HearMessageAsync())["on"]);
        Assert.Equal("off", Text(await windows.HearMessageAsync()));
    }

    [Fact]
    public async Task TheCompanionIsThereOnlyOnceItAnswered()
    {
        using var windows = new Windows();
        using var companion = new WindowsCompanion(windows.Path);
        var came = 0;
        companion.Came += () => came++;
        await windows.AcceptAsync();
        Assert.Equal("Sparehost Companion isn't running in Windows.", (await Assert.ThrowsAsync<Failure>(() => companion.AskAsync("state"))).Message);
        companion.SetOpen(true);
        Assert.False(companion.IsThere);
        var question = await windows.HearQuestionAsync();   // it looks by itself
        Assert.Equal("state", question["do"]);
        await windows.SayAsync(Encoding.UTF8.GetBytes("noise\r\n{\"id\":\"" + question["id"] + "\",\"ok\":\"true\",\"build\":\"3\"}\n"));
        for (var i = 0; i < 100 && came == 0; i++) await Task.Delay(20);
        Assert.True(companion.IsThere);
        Assert.Equal(1, came);

        // Two questions at once, answered the other way round.
        var awake = companion.AskAsync("awake", new Dictionary<string, string> { ["on"] = "true" });
        var first = await windows.HearQuestionAsync();
        var password = companion.AskAsync("passwordless", new Dictionary<string, string> { ["on"] = "true" });
        var second = await windows.HearQuestionAsync();
        await windows.SayAsync(Encoding.UTF8.GetBytes($$"""{"id":"{{second["id"]}}","ok":"false","error":"That password was not accepted."}""" + "\n"));
        Assert.Equal("That password was not accepted.", (await Assert.ThrowsAsync<Failure>(() => password)).Message);
        await windows.SayAsync(Encoding.UTF8.GetBytes($$"""{"id":"{{first["id"]}}","ok":"true","awake":"true"}""" + "\n"));
        Assert.Equal("true", (await awake)["awake"]);

        var lost = companion.AskAsync("state");
        await windows.HearQuestionAsync();
        companion.SetOpen(false);
        Assert.Equal("Sparehost Companion in Windows stopped answering.", (await Assert.ThrowsAsync<Failure>(() => lost)).Message);
        Assert.False(companion.IsThere);
    }

    // MARK: What the screen shows

    [Fact]
    public void TheRunBoxChangesTheCornerAndNothingAbove()
    {
        const int width = 800, height = 600;
        byte[] before = new byte[width * height * 4], after = new byte[width * height * 4];
        for (var y = 420; y < 560; y++) for (var x = 10; x < 250; x++) after.AsSpan((y * width + x) * 4, 3).Fill(240);
        double Change(double x, double y, double w, double h) => WindowsCompanionSetup.Difference(
            WindowsCompanionSetup.Thumbnail(before, width, height, new(x, y, w, h)), WindowsCompanionSetup.Thumbnail(after, width, height, new(x, y, w, h)));
        Assert.True(Change(0, 0.6, 0.35, 0.33) > 0.01);
        Assert.Equal(0, Change(0, 0, 1, 0.55));
        Assert.Equal(0, Change(0.5, 0.5, 0.5, 0.5));
    }
}
