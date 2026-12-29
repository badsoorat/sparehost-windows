using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Sparehost.Engine;
using Xunit;
using static Sparehost.Engine.Tests.Core.TestHome;

namespace Sparehost.Engine.Tests.Core;

/// <summary>What only Windows does its own way. On Linux these return at once: there is nothing there to try.</summary>
public sealed partial class WindowsTests
{
    [Fact]
    public void TheCommandIsFoundBesideTheApp()
    {
        using var home = new TestHome();
        string At(string name) => Path.Combine(home.Store.Root, name);
        Assert.Equal(At("sparehost.com"), OwnProgram.ConsoleProgram(At("sparehost.com"), null));
        Assert.Equal(At("sparehost-cli.exe"), OwnProgram.ConsoleProgram(At("sparehost-cli.exe"), At("other.exe")));
        Assert.Contains("sparehost.com", Assert.Throws<Failure>(() => OwnProgram.ConsoleProgram(At("Sparehost.exe"), null)).Message);
        File.WriteAllText(At("sparehost-cli.exe"), "");
        Assert.Equal(At("sparehost-cli.exe"), OwnProgram.ConsoleProgram(At("Sparehost.exe"), null));
        File.WriteAllText(At("sparehost.com"), "");
        Assert.Equal(At("sparehost.com"), OwnProgram.ConsoleProgram(At("Sparehost.exe"), ""));
        File.WriteAllText(At("mine.exe"), "");
        Assert.Equal(At("mine.exe"), OwnProgram.ConsoleProgram(At("Sparehost.exe"), At("mine.exe")));
        Assert.Throws<Failure>(() => OwnProgram.ConsoleProgram(At("Sparehost.exe"), At("gone.exe")));
    }

    [Fact]
    public void OneLineOutOfWords()
    {
        Assert.Equal("""a "b c" "" "say \"hi\"" C:\x\ "C:\my x\\" "\\\"" """.TrimEnd(), BackgroundProcess.CommandLineOf(["a", "b c", "", "say \"hi\"", @"C:\x\", @"C:\my x\", "\\\""]));
    }

    [Fact]
    public void NamesWindowsKeeps()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var name in (string[])["con", "NUL", "Com1", "lpt9"]) Assert.Contains("keeps the name", Assert.Throws<Failure>(() => Store.ValidateName(name)).Message);
        foreach (var name in (string[])["console", "com0", "com10", "vm1"]) Store.ValidateName(name);
        Assert.Equal("con-2", NameMaker.Id("Con", new HashSet<string>()));
    }

    /// <summary>The words arrive as they were given, whatever is in them, and the exit code comes back.</summary>
    [Fact]
    public async Task WordsArriveWhole()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        var log = Path.Combine(home.Store.Root, "out.log");
        using var refused = FakeProgram.Command.StartInto(log, home.Store, ["create", "u", "--ubuntu", "--memory", "“ü \"x\\\" \\"]);
        await refused.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal("sparehost: --memory must be in 4...", File.ReadAllText(log)[..35]);
        using var odd = FakeProgram.Command.StartInto(log, home.Store, ["dance “ü \"x\\\" \\"]);
        await odd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("sparehost: Unknown command: dance “ü \"x\\\" \\. Run sparehost help.", File.ReadAllText(log));   // added to, in UTF-8
    }

    /// <summary>The person logs off or shuts Windows down: the end waits until the machine has shut down, and it isn't turned off.</summary>
    [Fact]
    public async Task TheEndOfTheSessionWaitsForTheMachine()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        home.Add("vm1");
        var owner = int.Parse((string)(await home.JsonAsync("start", "vm1"))["pid"]!);
        var window = WindowOf(owner);
        Assert.NotEqual(0, window);
        Assert.Equal(1, SendMessageW(window, 0x11, 0, 0));   // may the session end? Yes, and nothing happens yet
        SendMessageW(window, 0x16, 0, 0);   // another program kept it open
        await Task.Delay(500);
        Assert.True(home.Store.IsRunning("vm1"));
        SendMessageW(window, 0x11, 0, 0);
        Assert.True(Processes.AskToEnd(owner));   // two at once are one
        await Task.Run(() => SendMessageW(window, 0x16, 1, 0));
        Assert.False(home.Store.IsRunning("vm1"));
        Assert.DoesNotContain("off", home.Calls("vm1"));
        Assert.Contains("It has shut down.", System.Text.Encoding.UTF8.GetString(Files.Read(Path.Combine(home.Store.Directory("vm1"), "runtime.log"))));   // its owner is just ending, with this file open
    }

    /// <summary>
    /// After `sparehost stop`, or while it shuts down for another reason, one request to end doesn't cut its power, and neither
    /// do several that Windows sends. The person asking twice does.
    /// </summary>
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task OnlyThePersonAskingTwiceCutsThePower(bool stopFirst)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        home.Add("stubborn");
        var owner = int.Parse((string)(await home.JsonAsync("start", "stubborn"))["pid"]!);
        var window = WindowOf(owner);
        if (stopFirst) Assert.Equal("shutdown-requested", (string)(await home.JsonAsync("stop", "stubborn"))["state"]!);
        // Windows' own messages, then one request of Sparehost's, each more than a second after the one before.
        for (var i = 0; i < 2; i++) { SendMessageW(window, 0x10, 0, 0); await Task.Delay(1200); }
        PostMessageW(window, 0x16, 1, 0);
        await Task.Delay(1200);
        Assert.True(Processes.AskToEnd(owner));
        await Task.Delay(100);
        Assert.True(Processes.AskToEnd(owner));   // at once again: the same request
        await Task.Delay(1500);
        Assert.True(home.Store.IsRunning("stubborn"));
        Assert.DoesNotContain("off", home.Calls("stubborn"));
        Assert.True(Processes.AskToEnd(owner));
        await Until(() => !home.Store.IsRunning("stubborn"), "it was turned off");
        Assert.Contains("off", home.Calls("stubborn"));
        await Until(() => !Processes.AskToEnd(owner), "nobody listens any more");
    }

    /// <summary>Started inside a job that lets nothing out and ends everything with itself (some terminals and agents are one): it says so.</summary>
    [Fact]
    public async Task AStarterThatDoesNotLetGoIsNamed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        home.Add("vm1");
        // PcProcess starts QEMU in exactly such a job.
        var answer = Path.Combine(home.Store.Root, "answer.json");
        var fake = FakeProgram.Command;
        using (var start = Sparehost.Engine.Qemu.PcProcess.Start(fake.File, [.. fake.Before, "start", "vm1"], home.Store.Root, answer, new Dictionary<string, string> { ["SPAREHOST_HOME"] = home.Store.Root }))
            await start.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var said = JsonNode.Parse(File.ReadAllText(answer))!;
        Assert.Equal("running", (string)said["state"]!);
        Assert.StartsWith("The terminal or program that started “vm1” doesn't let go of what it starts", (string)said["note"]!);
        Assert.Contains("doesn't let go of what it starts", System.Text.Encoding.UTF8.GetString(Files.Read(Path.Combine(home.Store.Directory("vm1"), "runtime.log"))));
    }

    /// <summary>A folder that was there before keeps its permissions, and `doctor` says that others can open it.</summary>
    [Fact]
    public async Task AFolderOthersCanOpenIsNamed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        Assert.DoesNotContain((await home.JsonAsync("doctor")).AsArray(), one => (string)one!["id"]! == "data-folder");
        var folder = new DirectoryInfo(home.Store.Root);
        var rules = folder.GetAccessControl();
        rules.AddAccessRule(new(new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"), System.Security.AccessControl.FileSystemRights.ReadAndExecute, System.Security.AccessControl.AccessControlType.Allow));
        folder.SetAccessControl(rules);
        var before = folder.GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        var said = Assert.Single((await home.JsonAsync("doctor")).AsArray(), one => (string)one!["id"]! == "data-folder")!;
        Assert.False((bool)said["ok"]!);
        Assert.Contains(home.Store.Root, (string)said["detail"]!);
        home.Store.Prepare();
        Assert.Equal(before, folder.GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
    }

    /// <summary>A machine's program ends with its owner, however that ends.</summary>
    [Fact]
    public async Task AChildEndsWithItsParent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        home.Add("parent");
        var owner = int.Parse((string)(await home.JsonAsync("start", "parent"))["pid"]!);
        await Until(() => home.Calls("parent").Any(line => line.StartsWith("child ")), "it has a child");
        using var child = Process.GetProcessById(int.Parse(home.Calls("parent").Single(line => line.StartsWith("child "))["child ".Length..]));
        Assert.False(child.HasExited);
        using (var parent = Process.GetProcessById(owner)) parent.Kill();   // only itself, as a crash would
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Settings are changed, or the change is refused; they are never lost because another program has the file open.</summary>
    [Fact]
    public async Task AFileAnotherProgramHasOpen()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        using var settings = new AppSettings(home.Store);
        settings.Remember("kept", "x");
        var file = Path.Combine(home.Store.Root, "settings.json");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains("busy", Assert.Throws<Failure>(() => settings.Remember("new", "y")).Message);
        var scanned = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Delay(300).ContinueWith(_ => scanned.Dispose());
        await Task.Run(() => settings.Remember("new", "y"));
        Assert.Equal(("x", "y"), (settings.Remembered("kept"), settings.Remembered("new")));
    }

    [Fact]
    public void TheHomeIsThisPersonsOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        var rules = new DirectoryInfo(home.Store.Root).GetAccessControl();
        Assert.True(rules.AreAccessRulesProtected);
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        var who = rules.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>().Select(rule => rule.IdentityReference.Value).Order(StringComparer.Ordinal);
        Assert.Equal(new[] { me.User!.Value, "S-1-5-18", "S-1-5-32-544" }.Order(StringComparer.Ordinal), who);
    }

    /// <summary>The app updates itself on Windows; the command asks it while it is open, and else says what is written down.</summary>
    [Fact]
    public async Task Updates()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        Assert.Equal("""{"check-updates":"on","install-updates":"on","note":"Not checked yet. Open Sparehost to check for updates.","state":"not-checked","version":"0.1.0"}""", (await home.JsonAsync("updates")).ToJsonString());
        Assert.StartsWith("Open Sparehost first", await home.RefusedAsync("updates", "--check"));
        await home.JsonAsync("set", "install-updates", "off");
        await home.JsonAsync("set", "check-updates", "off");
        Assert.StartsWith("Turn check-updates on first", await home.RefusedAsync("set", "install-updates", "on"));
        using (var settings = new AppSettings(home.Store))
        {
            Assert.False(settings.CheckUpdates);
            settings.LastCheck = DateTimeOffset.UtcNow;
            Assert.StartsWith("Sparehost 0.1.0 is the newest version. Last checked today at", (string)(await home.JsonAsync("updates"))["note"]!);
            settings.UpdateFound = "0.1.0";
            Assert.Null(settings.UpdateFound);
            settings.UpdateFound = "0.2.0";
        }
        var known = await home.JsonAsync("updates");
        Assert.Equal(("available", "0.2.0", "off"), ((string)known["state"]!, (string)known["new-version"]!, (string)known["check-updates"]!));

        using var library = new Library(home.Services(), TestHome.Kind) { Program = () => FakeProgram.Command };
        var looked = 0;
        await using var app = AppControl.Claim(home.Store, library, _ => { }, check =>
        {
            if (check) looked++;
            return looked > 1 ? throw new Failure("There is no network.") : Task.FromResult(new AppUpdates(looked == 0 ? UpdateStage.Available : UpdateStage.Ready, "Words.", "0.3.0"));
        });
        Assert.Equal(("available", "0.3.0", 0), ((string)(await home.JsonAsync("updates"))["state"]!, (string)(await home.JsonAsync("updates"))["new-version"]!, looked));
        var after = await home.JsonAsync("updates", "--check");
        Assert.Equal(("ready", "Words."), ((string)after["state"]!, (string)after["note"]!));
        Assert.Equal("There is no network.", await home.RefusedAsync("updates", "--check"));
    }

    [Fact]
    public async Task Doctor()
    {
        using var home = new TestHome();
        if (!OperatingSystem.IsWindows()) { Assert.Contains("isn't in Sparehost for Ubuntu", await home.RefusedAsync("doctor")); return; }
        var said = (await home.JsonAsync("doctor")).AsArray();
        var found = HostCheck.Run();
        Assert.Equal(found.Select(one => (one.Id, one.Ok)), said.Select(one => ((string)one!["id"]!, (bool)one["ok"]!)));
        Assert.Contains("doctor", (await home.RunAsync("help")).Out);
        Assert.Contains("while the app is open", (await home.RunAsync("help")).Out);
    }

    static nint WindowOf(int process)
    {
        for (nint window = 0; (window = FindWindowExW(0, window, SessionEnd.WindowClass, null)) != 0;)
            if (GetWindowThreadProcessId(window, out var owner) != 0 && owner == process) return window;
        return 0;
    }

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint FindWindowExW(nint parent, nint after, string kind, string? title);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, out int process);
    [LibraryImport("user32")] private static partial int PostMessageW(nint window, uint message, nint first, nint second);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nint first, nint second);
}

public sealed class EndWishesTests
{
    [Fact]
    public void OnlyTheSameWishOfThePersonCountsTwice()
    {
        var heard = new List<(int, bool)>();
        var wishes = new EndWishes((number, again) => heard.Add((number, again)));
        wishes.Hear(15, null, 0);
        wishes.Hear(1, null, 5_000);   // the system's never add up
        wishes.Hear(15, null, 10_000);
        wishes.Hear(2, EndWishes.Keys, 20_000);   // the person's first
        wishes.Hear(15, EndWishes.Command, 30_000);   // another kind, for the first time
        wishes.Hear(2, EndWishes.Keys, 20_500);   // the same key, passed on
        Assert.Equal([(15, false)], heard);
        wishes.Hear(2, EndWishes.Keys, 40_000);
        Assert.Equal([(15, false), (2, true)], heard);
        wishes.Hear(15, null, 50_000);
        Assert.Equal(2, heard.Count);
    }
}

/// <summary>What a system inside a machine says can't steer the terminal it is printed in.</summary>
public sealed class PlainTextTests
{
    const string Nasty = "a\u001b[2J\u001b]0;x\u0007b\r\nc\td\u007f\u009be\bf\0";

    [Fact]
    public void ControlCharactersGoAndTheLengthIsLimited()
    {
        Assert.Equal("a[2J]0;xb c def", PlainText.Line(Nasty));
        Assert.Equal("a[2J]0;xb\nc def", PlainText.Lines(Nasty));
        Assert.Equal("“héllo” 日本 👋", PlainText.Line("“héllo” 日本 👋"));
        Assert.Equal("", PlainText.Line(null));
        // Marks that turn the direction of writing, with which a line can read as another one.
        Assert.Equal("abcdefghij", PlainText.Line("a\u202Ab\u202Bc\u202Cd\u202De\u202Ef\u2066g\u2067h\u2068i\u2069j"));
        Assert.Equal("a\nb", PlainText.Lines("a\n\u202Eb"));
        Assert.Equal("שלום a\u200Fb", PlainText.Line("שלום a\u200Fb"));   // what such writing needs by itself stays
        Assert.Equal(new string('x', 2000) + "…", PlainText.Line(new string('x', 5000)));
        Assert.Equal(new string('x', 2000), PlainText.Line(new string('x', 2000)));
        Assert.Equal("ab…", PlainText.Line("ab👋cd", 3));   // never half a character
    }

    [Fact]
    public async Task NothingOfItReachesTheTerminalOrTheLog()
    {
        using var home = new TestHome();
        home.Add("vm1");
        // A machine whose answers, and whose errors, come from a system that means harm.
        using var held = FileLock.Take(home.Store.RuntimeLock("vm1"));
        await using (var server = new MailboxServer(Path.Combine(home.Store.Directory("vm1"), "host-control"), request => request.Action == "status"
            ? Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["state"] = "running", ["device"] = Nasty, ["long"] = new('y', 100_000) })
            : throw new Failure(Nasty + new string('x', 100_000))))
        {
            var (code, output, _) = await home.RunAsync("status", "vm1");
            Assert.Equal(0, code);
            Assert.DoesNotContain(output, c => char.IsControl(c) && c is not ('\n' or '\r'));
            var status = JsonNode.Parse(output)!;
            Assert.Equal("a[2J]0;xb\nc def", (string)status["device"]!);
            Assert.Equal(PlainText.Value + 1, ((string)status["long"]!).Length);
            var refused = await home.RefusedAsync("stop", "vm1");
            Assert.StartsWith("a[2J]0;xb c def", refused);
            Assert.Equal(PlainText.Message + 1, refused.Length);
        }
        RuntimeLog.Append(home.Store.Directory("vm1"), "It said: " + Nasty);
        RuntimeLog.Append(home.Store.Directory("vm1"), "next");
        var log = File.ReadAllLines(Path.Combine(home.Store.Directory("vm1"), "runtime.log"));
        Assert.Equal(2, log.Length);
        Assert.EndsWith("Z It said: a[2J]0;xb c def", log[0]);
        Assert.EndsWith("Z next", log[1]);
    }
}
