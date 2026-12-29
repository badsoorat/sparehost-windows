using System.Diagnostics;
using System.Text.Json.Nodes;
using Sparehost.Engine;
using Xunit;

namespace Sparehost.Engine.Tests.Core;

public sealed class LockTests
{
    [Fact]
    public void OneHolder()
    {
        using var home = new TestHome();
        var path = Path.Combine(home.Store.Root, "a.lock");
        Assert.False(FileLock.IsHeld(path));
        using (var mine = FileLock.Attempt(path))
        {
            Assert.NotNull(mine);
            Assert.True(FileLock.IsHeld(path));
            Assert.Null(FileLock.Attempt(path));
            Assert.StartsWith("Another Sparehost operation is already using a.lock", Assert.Throws<Failure>(() => FileLock.Take(path)).Message);
        }
        Assert.False(FileLock.IsHeld(path));
        Assert.False(FileLock.IsHeld(Path.Combine(home.Store.Root, "no/such.lock")));
    }

    /// <summary>
    /// Other programs' locks count too. On Linux `flock` is what a shell uses, and the lock is the same one; on Windows it is a
    /// file opened for its holder alone, which PowerShell can do.
    /// </summary>
    [Fact]
    public async Task SeenByOtherPrograms()
    {
        using var home = new TestHome();
        var path = Path.Combine(home.Store.Root, "b.lock");
        using var other = OperatingSystem.IsWindows() ? PowerShell($"$f = [IO.File]::Open('{path}', 'OpenOrCreate', 'ReadWrite', 'None'); Start-Sleep 2; $f.Close()") : Process.Start("flock", [path, "sleep", "1"]);
        await TestHome.Until(() => FileLock.IsHeld(path), "the other program holds it", OperatingSystem.IsWindows() ? 30 : 1);
        Assert.Null(FileLock.Attempt(path));
        await other.WaitForExitAsync();
        using var mine = FileLock.Attempt(path);
        Assert.NotNull(mine);
        using var refused = OperatingSystem.IsWindows() ? PowerShell($"try {{ [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite').Close(); exit 0 }} catch {{ exit 1 }}") : Process.Start("flock", ["-n", path, "true"]);
        await refused.WaitForExitAsync();
        Assert.Equal(1, refused.ExitCode);
    }

    static Process PowerShell(string code) => Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", code]) { CreateNoWindow = true })!;

    /// <summary>A machine's folder is deleted while its lock is held, and another process may ask about the lock at that moment.</summary>
    [Fact]
    public void ItsHolderCanDeleteIt()
    {
        using var home = new TestHome();
        var path = Path.Combine(home.Store.Root, "c.lock");
        using var mine = FileLock.Take(path);
        File.Delete(path);
        Assert.False(FileLock.IsHeld(path));
    }
}

public sealed class SettingsFileTests
{
    [Fact]
    public void MacKeysAndDefaults()
    {
        using var home = new TestHome();
        Machine ubuntu = home.Add("u"), windows = home.Add("w", GuestOS.Windows), phone = home.Add("a", GuestOS.Android);
        using var switches = new MachineSwitches(home.Store);
        Assert.True(switches.IsOn(ubuntu, Switches.Sound));
        Assert.False(switches.IsOn(ubuntu, Switches.Microphone));
        Assert.False(switches.IsOn(windows, Switches.Microphone));
        Assert.False(switches.IsOn(ubuntu, Switches.Clipboard));
        switches.Set(ubuntu, Switches.Clipboard, true);
        switches.Set(phone, Switches.Camera, true);
        Assert.True(switches.IsOn(ubuntu, Switches.Clipboard));
        Assert.False(switches.IsOn(windows, Switches.Clipboard));
        var kept = JsonNode.Parse(File.ReadAllText(Path.Combine(home.Store.Root, "settings.json")))!.AsObject();
        Assert.True((bool)kept["vm.u.syncClipboard"]!);
        Assert.True((bool)kept["vm.a.androidCamera"]!);
        Assert.False(switches.IsOn(ubuntu, Switches.Passwordless));
        Assert.Contains("inside the machine", Assert.Throws<Failure>(() => switches.Set(ubuntu, Switches.Passwordless, true)).Message);
        switches.MarkUsed("u");
        Assert.InRange(DateTimeOffset.UtcNow - switches.LastUsed("u")!.Value, TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(5));
        switches.Forget("u");
        Assert.False(switches.IsOn(ubuntu, Switches.Clipboard));
        Assert.True(switches.IsOn(phone, Switches.Camera));
    }

    [Fact]
    public async Task TwoProgramsAtOnceLoseNothing()
    {
        using var home = new TestHome();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(writer => Task.Run(() =>
        {
            using var settings = new AppSettings(home.Store);
            for (var i = 0; i < 25; i++) settings.Remember($"key-{writer}-{i}", "x");
        })));
        using var after = new AppSettings(home.Store);
        for (var writer = 0; writer < 4; writer++) for (var i = 0; i < 25; i++) Assert.Equal("x", after.Remembered($"key-{writer}-{i}"));
    }

    [Fact]
    public async Task ChangesElsewhereAreSeen()
    {
        using var home = new TestHome();
        using var here = new AppSettings(home.Store);
        using var there = new AppSettings(home.Store);
        var seen = 0;
        here.Changed += () => seen++;
        Assert.True(here.AskBeforeClosingTab);
        there.AskBeforeClosingTab = false;
        await TestHome.Until(() => seen > 0, "Changed is raised", 5);
        Assert.False(here.AskBeforeClosingTab);
        there.CheckUpdates = false;
        Assert.StartsWith("Turn check-updates on first", Assert.Throws<Failure>(() => there.InstallUpdates = true).Message);
        var time = new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);
        there.LastCheck = time;
        Assert.Equal(time, here.LastCheck);
    }

    [Fact]
    public void AnUnreadableFileIsKeptAside()
    {
        using var home = new TestHome();
        var file = Path.Combine(home.Store.Root, "settings.json");
        File.WriteAllText(file, "{ not json");
        using var settings = new AppSettings(home.Store);
        Assert.True(settings.AskBeforeClosingTab);
        settings.AskBeforeClosingTab = false;
        Assert.False(settings.AskBeforeClosingTab);
        Assert.Equal("{ not json", File.ReadAllText(file + ".unreadable"));
    }
}

public sealed class MailboxTests
{
    static Task<IReadOnlyDictionary<string, string>> Values(params (string, string)[] values) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(values.ToDictionary(pair => pair.Item1, pair => pair.Item2));

    [Fact]
    public async Task AskAndAnswer()
    {
        using var home = new TestHome();
        var folder = Path.Combine(home.Store.Root, "box");
        await using var server = new MailboxServer(folder, request => request.Action switch
        {
            "echo" => Values(("said", request.Arguments["say"])),
            "slow" => Task.Delay(3000).ContinueWith(_ => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>()),
            _ => throw new Failure($"No “{request.Action}” here."),
        });
        Assert.Equal("héllo", (await Mailbox.AskAsync(folder, "echo", new Dictionary<string, string> { ["say"] = "héllo" }))["said"]);
        Assert.Equal("No “what” here.", (await Assert.ThrowsAsync<Failure>(() => Mailbox.AskAsync(folder, "what"))).Message);
        // A slow one holds nothing up, and its asker stops waiting on time.
        var slow = Mailbox.AskAsync(folder, "slow", timeout: TimeSpan.FromSeconds(1));
        await Mailbox.AskAsync(folder, "echo", new Dictionary<string, string> { ["say"] = "x" }, TimeSpan.FromMilliseconds(900));
        Assert.StartsWith("Timed out waiting for slow.", (await Assert.ThrowsAsync<Failure>(() => slow)).Message);
        Assert.Empty(Directory.GetFiles(folder, "request-*"));
    }

    [Fact]
    public async Task OneLaneKeepsItsOrder()
    {
        using var home = new TestHome();
        var folder = Path.Combine(home.Store.Root, "box");
        var order = new List<string>();
        await using var server = new MailboxServer(folder, async request =>
        {
            await Task.Delay(request.Arguments["n"] == "1" ? 300 : 0);
            lock (order) order.Add(request.Arguments["n"]);
            return new Dictionary<string, string>();
        }, _ => true);
        var first = Mailbox.AskAsync(folder, "drive", new Dictionary<string, string> { ["n"] = "1" });
        await Task.Delay(150);
        await Task.WhenAll(first, Mailbox.AskAsync(folder, "drive", new Dictionary<string, string> { ["n"] = "2" }));
        Assert.Equal(["1", "2"], order);
    }

    [Fact]
    public async Task NobodyThereEndsTheWait()
    {
        using var home = new TestHome();
        var folder = Path.Combine(home.Store.Root, "box");
        Assert.StartsWith("Cannot open mailbox", (await Assert.ThrowsAsync<Failure>(() => Mailbox.AskAsync(folder, "x"))).Message);
        _ = new Mailbox(folder, create: true);
        var watch = Stopwatch.StartNew();
        Assert.StartsWith("It was shut down meanwhile", (await Assert.ThrowsAsync<Failure>(() => Mailbox.AskAsync(folder, "x", timeout: TimeSpan.FromSeconds(20), alive: () => false))).Message);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.5, 4);
    }

    [Fact]
    public void OddFilesAreRefused()
    {
        using var home = new TestHome();
        var folder = Path.Combine(home.Store.Root, "box");
        var box = new Mailbox(folder, create: true);
        File.WriteAllText(Path.Combine(home.Store.Root, "secret"), "s");
        // On Windows only an administrator or a developer's computer may make a link to a file. A junction, a link to a folder,
        // anybody can make, so there the mailbox itself is put in the place of a link.
        if (OperatingSystem.IsWindows())
        {
            using var make = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", folder + "-link", folder]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
            make.WaitForExit();
            Assert.Equal(0, make.ExitCode);
            Assert.StartsWith("Cannot open mailbox", Assert.Throws<Failure>(() => new Mailbox(folder + "-link")).Message);
            Directory.Delete(folder + "-link");
        }
        else
        {
            File.CreateSymbolicLink(Path.Combine(folder, "link"), Path.Combine(home.Store.Root, "secret"));
            Assert.Contains("symlinks are rejected", Assert.Throws<Failure>(() => box.Read("link")).Message);
        }
        Assert.Throws<Failure>(() => box.Read("../secret"));
        Assert.Throws<Failure>(() => box.Write([1], "a/b"));
        File.WriteAllText(Path.Combine(folder, "request-1.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "request-2.json"), "no json");
        Assert.Empty(box.Requests());
        Assert.Empty(Directory.GetFiles(folder, "request-*"));
        Assert.Null(box.Read("nothing"));
        box.Write("x"u8.ToArray(), "mine");
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "mine")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
    }
}

public sealed class MailboxHeldTests
{
    /// <summary>Another program (a virus scanner, a backup) keeps a question's file open: it is answered once, and holds nothing up.</summary>
    [Fact]
    public async Task AQuestionIsAnsweredOnce()
    {
        if (!OperatingSystem.IsWindows()) return;   // on Linux nobody can keep a file from being removed that way
        using var home = new TestHome();
        var folder = Path.Combine(home.Store.Root, "box");
        var box = new Mailbox(folder, create: true);
        void Ask(string id, string action) => box.Write(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new MailRequest(id, action, [], Mailbox.Now + 60), EngineJson.Options), $"request-{id}.json");
        var typed = 0;
        string held = Mailbox.NewId(), closed = Mailbox.NewId();
        Ask(held, "type"); Ask(closed, "late");
        var reader = new FileStream(Path.Combine(folder, $"request-{held}.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);   // others may read it, not remove it
        var alone = new FileStream(Path.Combine(folder, $"request-{closed}.json"), FileMode.Open, FileAccess.Read, FileShare.None);   // nobody may even read it
        var late = 0;
        await using var server = new MailboxServer(folder, request =>
        {
            if (request.Action == "type") Interlocked.Increment(ref typed); else if (request.Action == "late") Interlocked.Increment(ref late);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        });
        await TestHome.Until(() => typed > 0, "it is answered");
        var watch = Stopwatch.StartNew();
        await Mailbox.AskAsync(folder, "stop");
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1500);
        await Task.Delay(1500);
        Assert.Equal((1, 0), (typed, late));
        reader.Dispose(); alone.Dispose();
        await TestHome.Until(() => Directory.GetFiles(folder, "request-*").Length == 0, "the files are gone");
        await TestHome.Until(() => late == 1, "the other one is answered now");
        await Task.Delay(500);
        Assert.Equal((1, 1), (typed, late));
    }
}

public sealed class TestClipboardTests
{
    [Fact]
    public async Task AFileThatCounts()
    {
        using var home = new TestHome();
        using var clipboard = new TestClipboard(home.Store);
        var file = Path.Combine(home.Store.Root, "test-clipboard.txt");
        var copied = 0;
        clipboard.Copied += () => copied++;
        Assert.Null(await clipboard.ReadAsync());
        await clipboard.WriteAsync(new("from the machine", null));
        Assert.Equal("from the machine", File.ReadAllText(file));
        await Task.Delay(500);
        Assert.Equal(0, copied);
        File.WriteAllText(file, "from here");
        await TestHome.Until(() => copied == 1, "Copied is raised", 3);
        Assert.Equal("from here", (await clipboard.ReadAsync())!.Text);
    }
}
