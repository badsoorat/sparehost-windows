using System.Diagnostics;
using System.Text.Json.Nodes;
using Sparehost.Engine;
using Xunit;
using static Sparehost.Engine.Tests.Core.TestHome;

namespace Sparehost.Engine.Tests.Core;

/// <summary>The command line from end to end with fake machines, their owner a process of its own (FakeProgram).</summary>
public sealed class CommandLineTests
{
    [Fact]
    public async Task MakeStartUseAndStop()
    {
        using var home = new TestHome();
        Assert.Equal("[]", (await home.JsonAsync("ls")).ToJsonString());

        var (code, output, lines) = await home.RunAsync("create", "vm1", "--ubuntu", "--display-name", "Work PC", "--memory", "4");
        Assert.Equal((0, ""), (code, output));
        Assert.Equal(["Finding Ubuntu 26.04…", "Downloading Ubuntu: 50% (0.5 / 1.0 GB)", "Installing Ubuntu: 41%", "Ubuntu is installed."], lines.Split('\n'));
        Assert.Equal("“vm1” already exists. Choose another name.", await home.RefusedAsync("create", "vm1", "--ubuntu"));

        var entry = (await home.JsonAsync("ls"))[0]!.AsObject();
        Assert.Equal(("vm1", "Work PC", "ubuntu", 4), ((string)entry["name"]!, (string)entry["displayName"]!, (string)entry["os"]!, (int)entry["memoryGiB"]!));
        Assert.True((long)entry["spaceUsedBytes"]! > 0);
        Assert.Equal(entry.Select(pair => pair.Key).Order(StringComparer.Ordinal), entry.Select(pair => pair.Key));

        Assert.Equal("""{"name":"vm1","state":"stopped"}""", (await home.JsonAsync("status")).ToJsonString());
        Assert.Equal("VM 'vm1' is stopped. Start it with: sparehost start vm1", await home.RefusedAsync("action", "vm1", "screenshot"));
        Assert.Equal("VM 'vm1' is stopped. Start it with: sparehost start vm1", await home.RefusedAsync("stop", "vm1"));

        var started = await home.JsonAsync("start", "vm1");
        Assert.Equal(("vm1", "running", "ubuntu"), ((string)started["name"]!, (string)started["state"]!, (string)started["os"]!));
        var owner = int.Parse((string)started["pid"]!);
        Assert.NotEqual(Environment.ProcessId, owner);
        if (!OperatingSystem.IsWindows()) Assert.Equal(owner, SessionOf(owner));   // a session of its own: closing the terminal doesn't end it
        Assert.Equal("""{"name":"vm1","state":"already-running"}""", (await home.JsonAsync("start", "vm1")).ToJsonString());
        started.AsObject().Remove("note");   // where the tests themselves run in a job that lets nothing out
        Assert.Equal(started.ToJsonString(), (await home.JsonAsync("status", "vm1")).ToJsonString());

        var picture = Path.Combine(home.Store.Root, "shot.png");
        var shot = await home.JsonAsync("action", "vm1", "screenshot", "--output", picture);
        Assert.Equal(("600", picture, "1000"), ((string)shot["height"]!, (string)shot["image"]!, (string)shot["width"]!));
        Assert.Equal(["height", "image", "width"], shot.AsObject().Select(pair => pair.Key));
        var (width, height, rgb) = PngTests.Decode(File.ReadAllBytes(picture));
        Assert.Equal((1000, 600), (width, height));
        Assert.Equal([(byte)(500 / 4), (byte)(300 / 3), (byte)(800 % 256)], rgb[((300 * 1000 + 500) * 3)..((300 * 1000 + 500) * 3 + 3)]);
        Assert.Empty(Directory.GetFiles(Path.Combine(home.Store.Directory("vm1"), "exchange")));

        Assert.Equal("{}", (await home.JsonAsync("action", "vm1", "type", "Hello", "there")).ToJsonString());
        await home.JsonAsync("action", "vm1", "key", "ctrl+a");
        await home.JsonAsync("action", "click", "10", "20", "--double");   // no name: the default machine
        await home.JsonAsync("action", "vm1", "scroll", "--dy", "-80");
        await home.JsonAsync("action", "vm1", "drag", "1", "1", "30", "30");
        var status = await home.JsonAsync("action", "vm1", "status");
        Assert.Equal(("direct", "1000", "600", "0.1.0"), ((string)status["driver"]!, (string)status["width"]!, (string)status["height"]!, (string)status["version"]!));
        var calls = home.Calls("vm1");
        Assert.Equal(["type Hello there", "key 29 down", "key 30 down", "key 30 up", "key 29 up", "pointer 10 20 None", "pointer 10 20 Left", "pointer 10 20 None", "pointer 10 20 Left", "pointer 10 20 None", "scroll 0 1", "scroll 0 1"], calls[..12]);
        Assert.Equal("Invalid x; expected 0...999", await home.RefusedAsync("action", "vm1", "click", "5000", "1"));
        Assert.Equal("Unknown or missing guest action", await home.RefusedAsync("action", "vm1", "dance"));

        Assert.Equal("""{"state":"shutdown-requested"}""", (await home.JsonAsync("stop", "vm1")).ToJsonString());
        await Until(() => !home.Store.IsRunning("vm1"), "it has stopped");
        await Until(() => OperatingSystem.IsWindows() ? !IsThere(owner) : !Directory.Exists($"/proc/{owner}") || SessionOf(owner) == 0, "its owner has ended");
        Assert.True(File.Exists(Path.Combine(home.Store.Directory("vm1"), "thumbnail.png")));   // taken as it was asked to stop
        Assert.Equal(640, PngTests.Decode(File.ReadAllBytes(Path.Combine(home.Store.Directory("vm1"), "thumbnail.png"))).Width);
        var log = File.ReadAllText(Path.Combine(home.Store.Directory("vm1"), "runtime.log"));
        Assert.Contains("Starting: 2 cores, 4 GB memory.", log);
        Assert.Contains("It has shut down.", log);
        Assert.DoesNotContain("sparehost: ", log);
        Assert.Equal("""{"name":"vm1","state":"stopped"}""", (await home.JsonAsync("status", "vm1")).ToJsonString());
    }

    static bool IsThere(int process) { try { using var one = Process.GetProcessById(process); return !one.HasExited; } catch (ArgumentException) { return false; } }

    /// <summary>The sixth number of /proc/PID/stat; 0 when the process is gone (or ended and not collected).</summary>
    static int SessionOf(int process)
    {
        try { var words = File.ReadAllText($"/proc/{process}/stat").Split(") ")[^1].Split(' '); return words[0] == "Z" ? 0 : int.Parse(words[3]); }
        catch (IOException) { return 0; }
    }

    [Fact]
    public async Task Settings()
    {
        using var home = new TestHome();
        home.Add("vm1");
        home.Add("phone", GuestOS.Android);
        var clipboardOn = await home.JsonAsync("set", "vm1", "clipboard", "on");
        Assert.Equal("on", (string?)clipboardOn["value"]);
        Assert.StartsWith("The clipboard is shared while “vm1” is open in Sparehost's window.", (string?)clipboardOn["note"]);
        Assert.Equal("""{"name":"vm1","note":"Applies the next time it starts.","setting":"storage","value":"65 GB"}""", (await home.JsonAsync("set", "vm1", "storage", "65")).ToJsonString());
        Assert.Equal(65, home.Store.Load("vm1").DiskGiB);
        Assert.StartsWith("Its storage can't go below 65 GB", await home.RefusedAsync("set", "vm1", "storage", "64"));
        Assert.Contains("“vm1” can have ", await home.RefusedAsync("set", "vm1", "memory", "900"));
        Assert.Equal("An Ubuntu machine in Sparehost has: awake, clipboard, memory, microphone, passwordless, sound, storage.", await home.RefusedAsync("set", "vm1", "camera", "on"));
        Assert.Equal("“vm1” is off. Start it first: sparehost start vm1", await home.RefusedAsync("set", "vm1", "awake", "on"));
        await home.JsonAsync("set", "phone", "sound", "off");
        Assert.Equal("Applies the next time it starts. It needs Sound on too.", (string)(await home.JsonAsync("set", "phone", "microphone", "on"))["note"]!);

        var off = await home.JsonAsync("settings", "vm1");
        Assert.Equal("""{"awake":"unknown: start it first (sparehost start vm1)","clipboard":"on","cores":"2","disk":"up to 65 GB","memory":"4 GB","microphone":"off","name":"vm1","os":"ubuntu","passwordless":"unknown: start it first (sparehost start vm1)","running":"false","sound":"on","storage":"65 GB","title":"Ubuntu"}""", off.ToJsonString());

        await home.JsonAsync("start", "vm1");
        Assert.Null((await home.JsonAsync("set", "vm1", "clipboard", "off"))["note"]);
        Assert.Equal("Applies the next time it starts.", (string)(await home.JsonAsync("set", "vm1", "sound", "off"))["note"]!);
        Assert.Equal(["switch clipboard False", "switch sound False"], home.Calls("vm1"));
        var (_, output, said) = await home.RunAsync("set", "vm1", "awake", "on");
        Assert.Equal("""{"name":"vm1","setting":"awake","steps":"✓ The screen stays on","value":"on"}""", JsonNode.Parse(output)!.ToJsonString(EngineJson.Options));
        Assert.Equal("Changing it inside “vm1”…", said);
        Assert.Equal("✓ It logs in by itself\n! Something to look at", (string)(await home.JsonAsync("set", "vm1", "passwordless", "on"))["steps"]!);
        var on = await home.JsonAsync("settings", "vm1");
        Assert.Equal(("on", "on", "false", "true", "off"), ((string)on["awake"]!, (string)on["passwordless"]!, (string)on["has-password"]!, (string)on["running"]!, (string)on["sound"]!));

        Assert.Equal("""{"setting":"check-updates","value":"off"}""", (await home.JsonAsync("set", "check-updates", "off")).ToJsonString());
        var own = await home.JsonAsync("settings");
        Assert.Equal(("off", "phone, vm1", "phone, vm1", "0.1.0"), ((string)own["check-updates"]!, (string)own["virtual-machines"]!, (string)own["virtual-macs"]!, (string)own["version"]!));
    }

    [Fact]
    public async Task APhoneAndAdb()
    {
        using var home = new TestHome();
        home.Add("phone", GuestOS.Android);
        Assert.Equal("“phone” is off. Start it first: sparehost start phone", await home.RefusedAsync("adb", "phone"));
        var started = await home.JsonAsync("start", "phone");
        Assert.Equal(("emulator-5554", "Pixel 8"), ((string)started["serial"]!, (string)started["device"]!));
        var adb = await home.JsonAsync("adb", "phone");
        Assert.Equal((FakeMachine.Echo(home.Store.Directory("phone")), "phone", "emulator-5554", "running"), ((string)adb["adb"]!, (string)adb["name"]!, (string)adb["serial"]!, (string)adb["state"]!));
        Assert.Equal(0, (await home.RunAsync("adb", "phone", "shell", "input")).Code);
        await home.JsonAsync("action", "phone", "key", "back");
        Assert.Equal(["key 158 down", "key 158 up"], home.Calls("phone"));
        Assert.Equal("emulator", (string)(await home.JsonAsync("action", "phone", "status"))["driver"]!);
        Assert.Equal("""{"state":"stopped"}""", (await home.JsonAsync("stop", "phone", "--force")).ToJsonString());
        Assert.False(home.Store.IsRunning("phone"));
        Assert.Contains("off", home.Calls("phone"));
    }

    [Fact]
    public async Task WhatGoesWrongIsSaid()
    {
        using var home = new TestHome();
        home.Add("broken");
        home.Add("half", change: machine => machine.Installed = false);
        Assert.Equal($"VM did not become ready: The fake broke. Details: {Path.Combine(home.Store.Directory("broken"), "runtime.log")}", await home.RefusedAsync("start", "broken"));
        Assert.False(home.Store.IsRunning("broken"));
        Assert.Contains("isn't set up", await home.RefusedAsync("start", "half"));
        Assert.StartsWith("VM 'no' does not exist.", await home.RefusedAsync("start", "no"));
        Assert.Equal("Canonical's server answered 503.", await home.RefusedAsync("create", "bad", "--ubuntu"));
        Assert.Equal("Unknown command: dance. Run sparehost help.", await home.RefusedAsync("dance"));
        Assert.Equal($"“pause” isn't in Sparehost for {(OperatingSystem.IsWindows() ? "Windows" : "Ubuntu")}. Run sparehost help.", await home.RefusedAsync("pause", "half"));
        Assert.Equal(HostInfo.Current.IsArm64 ? Engine.Apple.AppleWords.NeedsIntelOrAmd("iPhone") : Engine.Apple.AppleNotice.NotAgreed, await home.RefusedAsync("create", "i", "--ios"));
        Assert.Equal((0, "sparehost 0.1.0", ""), await home.RunAsync("--version"));
        var help = (await home.RunAsync("--help")).Out;
        Assert.Contains("create NAME --ubuntu", help);
        Assert.DoesNotContain("this Mac", help);
    }

    /// <summary>The whole way with real processes: words on a real command line, JSON on standard output, the exit code, Ctrl+C.</summary>
    [Fact]
    public async Task AsAProgram()
    {
        using var home = new TestHome();
        var info = FakeProgram.Command.Command(home.Store, ["create", "slow", "--ubuntu"]);
        info.RedirectStandardError = info.RedirectStandardOutput = true;
        using var create = Process.Start(info)!;
        await Until(() => home.Store.IsSettingUp("slow") && home.Store.Exists("slow"), "it is being made");
        Assert.Equal("“slow” is still being set up. Try again once it has started for the first time.", await home.RefusedAsync("start", "slow"));
        Assert.Contains("already using setup-slow.lock", await home.RefusedAsync("create", "slow", "--ubuntu"));
        Processes.AskToEnd(create.Id);
        await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(128 + 15, create.ExitCode);
        Assert.EndsWith("sparehost: Setup stopped.\n", (await create.StandardError.ReadToEndAsync()).ReplaceLineEndings("\n"));
        Assert.False(home.Store.Exists("slow"));

        // The clipboard of an owner under test is a file; asked to end, the owner shuts its machine down first.
        home.Add("vm1");
        info = FakeProgram.Command.Command(home.Store, ["start", "vm1"]);
        info.Environment["SPAREHOST_CLIPBOARD_TEST"] = "1";
        info.RedirectStandardOutput = true;
        using var start = Process.Start(info)!;
        var text = await start.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));   // ends, though the owner lives on
        await start.WaitForExitAsync();
        Assert.Equal(0, start.ExitCode);
        File.WriteAllText(Path.Combine(home.Store.Root, "test-clipboard.txt"), "héllo");
        await Until(() => home.Calls("vm1").Contains("copied héllo"), "the machine saw the copy");
        Processes.AskToEnd(int.Parse((string)JsonNode.Parse(text)!["pid"]!));
        await Until(() => !home.Store.IsRunning("vm1"), "it shut down");
        Assert.DoesNotContain("off", home.Calls("vm1"));
    }
}

public sealed class LibraryTests
{
    static Library Open(TestHome home) => new(home.Services(), TestHome.Kind) { Program = () => FakeProgram.Command };

    [Fact]
    public async Task StartsAndStopsHere()
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        var states = new List<EntryState>();
        library.Changed += () => { lock (states) if (library.Entry("vm1") is { } entry && (states.Count == 0 || states[^1] != entry.State)) states.Add(entry.State); };
        Assert.Equal(EntryState.Stopped, library.Entry("vm1")!.State);
        var machine = await library.StartAsync("vm1");
        Assert.Equal(RunState.Running, machine.State);
        Assert.Same(machine, library.Running("vm1"));
        Assert.Same(machine, await library.StartAsync("vm1"));
        Assert.Equal(4, library.MemoryInUseGiB);
        // The command line reaches a machine the app runs, and doesn't start it a second time.
        Assert.Equal(Environment.ProcessId.ToString(), (string)(await home.JsonAsync("status", "vm1"))["pid"]!);
        Assert.Equal("already-running", (string)(await home.JsonAsync("start", "vm1"))["state"]!);
        Assert.Contains("is on. Shut it down first.", (await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("vm1"))).Message);
        await library.StopAsync("vm1");
        Assert.False(home.Store.IsRunning("vm1"));
        await Until(() => library.Entry("vm1")!.State == EntryState.Stopped, "it says stopped");
        Assert.Null(library.Running("vm1"));
        Assert.NotNull(library.LastUsed("vm1"));
        Assert.NotNull(library.Thumbnail("vm1"));
        lock (states) Assert.Equal([EntryState.Starting, EntryState.Running, EntryState.Stopping, EntryState.Stopped], states);
        await library.StartAsync("vm1");   // and again
        await library.StopAsync("vm1", force: true);
    }

    [Fact]
    public async Task SeesWhatOthersDo()
    {
        using var home = new TestHome();
        using var library = Open(home);
        Assert.Empty(library.Entries);
        home.Add("vm1");
        await Until(() => library.Entries.Count == 1, "it is there");
        await home.JsonAsync("start", "vm1");
        await Until(() => library.Entry("vm1")!.State == EntryState.RunningElsewhere, "it runs elsewhere");
        Assert.Null(library.Running("vm1"));
        Assert.Contains("already running in another Sparehost window", (await Assert.ThrowsAsync<Failure>(() => library.StartAsync("vm1"))).Message);
        Assert.Null((await library.SetAsync("vm1", "clipboard", "on")).Note);
        Assert.Contains("switch clipboard True", home.Calls("vm1"));
        await library.StopAsync("vm1");
        Assert.Equal(EntryState.Stopped, library.Entry("vm1")!.State);

        library.Rename("vm1", "  Work PC ");
        Assert.Equal("Work PC", library.Entry("vm1")!.Machine.Title);
        library.Rename("vm1", " ");
        Assert.Equal("Ubuntu", library.Entry("vm1")!.Machine.Title);
        library.SaveSizes("vm1", cores: 2, storageGiB: 65);
        Assert.Equal(65, home.Store.Load("vm1").DiskGiB);
        Assert.Throws<Failure>(() => library.SaveSizes("vm1", cores: 1));
        await library.DeleteAsync("vm1");
        Assert.Empty(library.Entries);
        Assert.False(Directory.Exists(home.Store.Directory("vm1")));
    }

    [Fact]
    public async Task DeletesWhatIsReadOnly()
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        var inside = Directory.CreateDirectory(Path.Combine(home.Store.Directory("vm1"), "tpm", "state"));
        File.WriteAllText(Path.Combine(inside.FullName, "keys"), "x");
        File.SetAttributes(Path.Combine(inside.FullName, "keys"), FileAttributes.ReadOnly);
        if (OperatingSystem.IsWindows()) inside.Attributes |= FileAttributes.ReadOnly;
        else inside.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        await library.DeleteAsync("vm1");
        Assert.False(Directory.Exists(home.Store.Directory("vm1")));
        Assert.Empty(library.Entries);
    }

    /// <summary>What can't be deleted stays in the list, to be tried again: whole when nothing went, else as not set up.</summary>
    [Fact]
    public async Task WhatCannotBeDeletedStaysInTheList()
    {
        if (!OperatingSystem.IsWindows()) return;   // on Linux an open file is no hindrance
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        string Inside(string name) => Path.Combine(home.Store.Directory("vm1"), name);
        File.WriteAllBytes(Inside("disk.qcow2"), new byte[100_000]);
        File.WriteAllText(Inside("notes"), "small");
        using (new FileStream(Inside("disk.qcow2"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.StartsWith("Some of its files couldn't be deleted", (await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("vm1"))).Message);
        Assert.Equal((EntryState.Stopped, true), (library.Entry("vm1")!.State, library.Entry("vm1")!.Machine.Installed));
        Assert.True(File.Exists(Inside("notes")));
        using (new FileStream(Inside("notes"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("vm1"));
        Assert.False(File.Exists(Inside("disk.qcow2")));
        Assert.Equal((EntryState.Stopped, false), (library.Entry("vm1")!.State, library.Entry("vm1")!.Machine.Installed));
        await Assert.ThrowsAsync<Failure>(() => library.StartAsync("vm1"));
        await library.DeleteAsync("vm1");
        Assert.Empty(library.Entries);
        Assert.False(Directory.Exists(home.Store.Directory("vm1")));
    }

    [Fact]
    public async Task MakesOne()
    {
        using var home = new TestHome();
        using var library = Open(home);
        var job = library.Create(new("vm1", GuestOS.Ubuntu) { DisplayName = "Work PC", Version = "26.04" });
        Assert.Equal(EntryState.SettingUp, library.Entry("vm1")!.State);
        Assert.Contains("still being set up", Assert.Throws<Failure>(() => library.Create(new("vm1", GuestOS.Ubuntu))).Message);
        await Until(() => job.State.Finished, "it is made");
        Assert.Null(job.State.Error);
        await Until(() => library.Entry("vm1")!.State == EntryState.Stopped, "it is a machine");
        Assert.Empty(library.Setups);
        Assert.Equal("Work PC", library.Entry("vm1")!.Machine.Title);
        Assert.Contains("already exists", Assert.Throws<Failure>(() => library.Create(new("vm1", GuestOS.Ubuntu))).Message);
    }

    [Fact]
    public async Task FailsStopsAndTriesAgain()
    {
        using var home = new TestHome();
        using var library = Open(home);
        var bad = library.Create(new("bad", GuestOS.Ubuntu));
        await Until(() => bad.State.Error is not null, "it failed");
        Assert.Equal("Canonical's server answered 503.", bad.State.Error);
        Assert.False(bad.State.Finished);
        Assert.Same(bad, Assert.Single(library.Setups));
        await Until(() => !home.Store.IsSettingUp("bad"), "its lock is free");
        Assert.NotSame(bad, library.Create(new("bad", GuestOS.Ubuntu)));
        await Until(() => library.Setups.Single().State.Error is not null, "it failed again");
        await library.DismissSetupAsync("bad");
        Assert.Empty(library.Entries);

        var slow = library.Create(new("slow", GuestOS.Ubuntu));
        await Until(() => slow.State.Percent == 50, "it downloads");
        Assert.Contains("Stop that first", (await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("slow"))).Message);
        slow.Cancel();
        await Until(() => slow.State.Error is not null, "it stopped");
        Assert.Equal("Setup stopped.", slow.State.Error);
        Assert.False(home.Store.Exists("slow"));
    }

    /// <summary>A setup goes on when the app is closed; the next app finds it, with its progress, and can stop it.</summary>
    [Fact]
    public async Task ASetupOutlivesTheApp()
    {
        using var home = new TestHome();
        using (var first = Open(home))
        {
            var job = first.Create(new("slow", GuestOS.Ubuntu) { DisplayName = "Long one", Version = "26.04" });
            await Until(() => job.State.Percent == 50, "it downloads");
        }
        Assert.True(home.Store.IsSettingUp("slow"));
        using var second = Open(home);
        var found = Assert.Single(second.Setups);
        Assert.Equal(("slow", EntryState.SettingUp, "Long one"), (found.Name, second.Entry("slow")!.State, ((SetupJob)found).Request.DisplayName));
        await Until(() => found.State.Percent == 50, "its progress is there");
        Assert.Equal("Step 1 of 2: downloading Ubuntu 26.04 LTS from Canonical", found.State.Status);
        found.Cancel();
        await Until(() => found.State.Error is not null, "it stopped");
        Assert.Equal("Setup stopped.", found.State.Error);
        Assert.False(home.Store.IsSettingUp("slow"));
    }

    const string Good = """ "os":"ubuntu","cpu":2,"memoryGiB":4,"diskGiB":64,"installed":true """;

    /// <summary>A folder whose machine.json can't be used, and a part of the reason that is said for it.</summary>
    static string AddBad(TestHome home, string what)
    {
        var folder = Directory.CreateDirectory(Path.Combine(home.Store.MachinesFolder, "bad1")).FullName;
        var file = Path.Combine(folder, "machine.json");
        switch (what)
        {
            case "wrong name": File.WriteAllText(file, $$"""{"name":"../a \u001b[2J b",{{Good}}}"""); return "is for “../a [2J b”";
            case "no name": File.WriteAllText(file, $$"""{ {{Good}} }"""); return "has no name";
            case "null name": File.WriteAllText(file, $$"""{"name":null,{{Good}}}"""); return "has no name";
            case "another's name": File.WriteAllText(file, $$"""{"name":"vm1",{{Good}}}"""); return "is for “vm1”";
            case "a folder": Directory.CreateDirectory(file); return "is a folder";
            case "half a file": File.WriteAllText(file, """{"name":"ba"""); return "is not readable";
            case "null": File.WriteAllText(file, "null"); return "is empty";
            default: throw new ArgumentException(what);
        }
    }

    /// <summary>One bad folder is left out and said once in the log; the machines beside it are listed, start and stop.</summary>
    [Theory]
    [InlineData("wrong name"), InlineData("no name"), InlineData("null name"), InlineData("another's name"), InlineData("a folder"), InlineData("half a file"), InlineData("null")]
    public async Task ABadFolderStopsNoOther(string what)
    {
        using var home = new TestHome();
        home.Add("vm1");
        var why = AddBad(home, what);
        using var library = Open(home);
        Assert.Equal("vm1", Assert.Single(library.Entries).Machine.Name);
        Assert.Equal(home.Store.Directory("vm1"), library.Entries[0].Directory);
        Assert.Equal(RunState.Running, (await library.StartAsync("vm1")).State);
        await Task.Delay(4500);   // the timer looks twice meanwhile
        Assert.Equal(EntryState.Running, Assert.Single(library.Entries).State);
        await library.StopAsync("vm1");

        var log = System.Text.Encoding.UTF8.GetString(Files.Read(Path.Combine(home.Store.Root, "runtime.log")));
        var line = Assert.Single(log.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("The machine folder “bad1” was left out: its machine.json " + why, line);
        Assert.DoesNotContain(line, char.IsControl);

        var (code, output, error) = await home.RunAsync("ls");
        Assert.Equal(0, code);
        Assert.Equal("vm1", (string)Assert.Single(System.Text.Json.Nodes.JsonNode.Parse(output)!.AsArray())!["name"]!);
        Assert.StartsWith("sparehost: The machine folder “bad1” was left out: its machine.json " + why, error);
        Assert.DoesNotContain(error, char.IsControl);
        await home.RefusedAsync("start", "bad1");
        await home.RefusedAsync("set", "bad1", "memory", "6");
        Assert.Equal(4, home.Store.Load("vm1").MemoryGiB);
    }

    /// <summary>Makes a machine's own machine.json unusable.</summary>
    static void Damage(TestHome home, string name, string how)
    {
        var file = Path.Combine(home.Store.Directory(name), "machine.json");
        if (how == "gone") Files.Delete(file); else File.WriteAllText(file, how == "another's name" ? $$"""{"name":"vm9",{{Good}}}""" : """{"name":"vm""");
    }

    static string[] LogOf(TestHome home) => Path.Combine(home.Store.Root, "runtime.log") is var log && File.Exists(log)
        ? System.Text.Encoding.UTF8.GetString(Files.Read(log)).Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];

    /// <summary>The app asks the list what is on before it quits: a machine that is on stays there whatever becomes of its file.</summary>
    [Theory]
    [InlineData("half a file"), InlineData("another's name"), InlineData("gone")]
    public async Task AMachineThatIsOnStaysInTheList(string how)
    {
        using var home = new TestHome();
        home.Add("vm1", change: machine => machine.DisplayName = "Work PC");
        using var library = Open(home);
        await library.StartAsync("vm1");
        Damage(home, "vm1", how);
        library.Refresh();
        await Task.Delay(4500);   // the timer looks twice meanwhile
        var entry = Assert.Single(library.Entries);
        Assert.Equal(("vm1", "Work PC", EntryState.Running, 4), (entry.Machine.Name, entry.Machine.Title, entry.State, library.MemoryInUseGiB));
        Assert.NotNull(library.Running("vm1"));
        Assert.StartsWith("“vm1” is on and stays in the list as it was, but its machine.json ", Assert.Single(LogOf(home))[21..]);
        Assert.Contains(home.Store.All(), machine => machine.Name == "vm1" && home.Store.IsRunning("vm1"));   // what an update asks
        await library.StopAsync("vm1");
        await Until(() => library.Entries.Count == 0, "it is a bad folder like any other");
        Assert.Null(library.Running("vm1"));
        Assert.False(home.Store.IsRunning("vm1"));
        if (how != "gone") Assert.Contains("was left out", LogOf(home)[^1]);
        Assert.Empty(home.Store.All());
    }

    [Fact]
    public async Task AFileThatIsGoodAgainIsReadAgain()
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        await library.StartAsync("vm1");
        Damage(home, "vm1", "half a file");
        library.Refresh();
        Assert.Equal((EntryState.Running, 4), (library.Entry("vm1")!.State, library.Entry("vm1")!.Machine.MemoryGiB));
        home.Add("vm1", change: machine => machine.MemoryGiB = 6);
        await Until(() => library.Entry("vm1")!.Machine.MemoryGiB == 6, "what it says now");
        Assert.Equal(EntryState.Running, library.Entry("vm1")!.State);
        await library.StopAsync("vm1");
        await Until(() => library.Entry("vm1")!.State == EntryState.Stopped, "it is off and still there");
    }

    /// <summary>One started in a terminal is told to stop through its owner, which needs no file for that.</summary>
    [Theory]
    [InlineData("half a file", false), InlineData("half a file", true), InlineData("another's name", true), InlineData("gone", false)]
    public async Task StopNeedsNoReadableFile(string how, bool force)
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        await home.JsonAsync("start", "vm1");
        await Until(() => library.Entry("vm1")!.State == EntryState.RunningElsewhere, "it runs elsewhere");
        Damage(home, "vm1", how);
        Assert.Equal("running", (string)(await home.JsonAsync("status", "vm1"))["state"]!);
        library.Refresh();
        Assert.Equal(EntryState.RunningElsewhere, Assert.Single(library.Entries).State);
        Assert.Equal("vm1", Assert.Single(home.Store.All()).Name);
        Assert.EndsWith("It is on: sparehost stop vm1 shuts it down.", (await home.RunAsync("ls")).Error);
        Assert.Equal(force ? "stopped" : "shutdown-requested", (string)(await (force ? home.JsonAsync("stop", "vm1", "--force") : home.JsonAsync("stop", "vm1")))["state"]!);
        await Until(() => !home.Store.IsRunning("vm1"), "it is off");
        await Until(() => library.Entries.Count == 0, "it left the list");
        await home.RefusedAsync("status", "vm1");
        await home.RefusedAsync("stop", "vm1");
    }

    /// <summary>
    /// The thread that draws asks for the list, and the keyboard goes through that thread: whatever holds a file, it has its
    /// answer at once. A machine whose file is held stays as it was.
    /// </summary>
    [Theory]
    [InlineData(1), InlineData(2)]
    public async Task AHeldFileHoldsUpNobody(int count)
    {
        using var home = new TestHome();
        string[] held = [.. Enumerable.Range(1, count).Select(number => $"vm{number}")];
        foreach (var name in held) home.Add(name);
        using var library = Open(home);
        var (longest, least, asked, done) = (TimeSpan.Zero, int.MaxValue, 0, false);
        var asking = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var before = System.Diagnostics.Stopwatch.GetTimestamp();
                var (entries, _, _) = (library.Entries, library.Setups, library.Running("vm1"));
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(before);
                (longest, least, asked) = (took > longest ? took : longest, Math.Min(least, entries.Count(entry => held.Contains(entry.Machine.Name))), asked + 1);
                Thread.Sleep(10);
            }
        });
        var files = held.Select(name => new FileStream(Path.Combine(home.Store.Directory(name), "machine.json"), FileMode.Open, FileAccess.Read, FileShare.None)).ToList();
        asking.Start();
        try
        {
            var time = System.Diagnostics.Stopwatch.StartNew();
            home.Add("new");
            await Until(() => library.Entry("new") is not null, "others are still found", 5);
            await Task.Delay(TimeSpan.FromSeconds(10) - time.Elapsed);
        }
        finally { files.ForEach(file => file.Dispose()); Volatile.Write(ref done, true); asking.Join(); }
        Assert.True(longest < TimeSpan.FromMilliseconds(100), $"waited {longest.TotalMilliseconds} ms");
        Assert.True(asked > 100, $"asked {asked} times");
        Assert.Equal(count, least);
        Assert.Empty(LogOf(home));
        foreach (var name in held) home.Add(name, change: machine => machine.MemoryGiB = 6);
        await Until(() => held.All(name => library.Entry(name)!.Machine.MemoryGiB == 6), "they are read again");
    }

    [Fact]
    public void TheLogDoesNotGrowForEver()
    {
        using var home = new TestHome();
        var log = Path.Combine(home.Store.Root, "runtime.log");
        File.WriteAllLines(log, Enumerable.Range(0, 5000).Select(number => $"line {number} of an older day, as long as such lines are"));
        AddBad(home, "no name");
        using (Open(home)) { }
        var lines = LogOf(home);
        Assert.Equal(301, lines.Length);
        Assert.StartsWith("line 4700 ", lines[0]);
        Assert.Contains("“bad1” was left out", lines[^1]);
        File.WriteAllText(log, new string('x', 300_000) + "\n" + string.Concat(Enumerable.Range(0, 100).Select(number => $"{number} {new string('y', 1900)}\n")));
        using (Open(home)) { }
        Assert.InRange(new FileInfo(log).Length, 100_000, 140_000);
        Assert.Matches("^[0-9]+ y+$", LogOf(home)[0]);   // whole lines only
        Assert.Equal(["runtime.log"], Directory.GetFiles(home.Store.Root, "runtime.log*").Select(path => Path.GetFileName(path)));
    }

    /// <summary>It turns up, and the lock of a setup nobody can have made with it, while a machine is on.</summary>
    [Fact]
    public async Task ABadFolderThatComesLaterStopsNoOther()
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        await library.StartAsync("vm1");
        AddBad(home, "wrong name");
        File.WriteAllText(Path.Combine(home.Store.Root, "setup-a b.lock"), "");
        await Task.Delay(4500);
        Assert.Equal(EntryState.Running, Assert.Single(library.Entries).State);
        home.Add("vm2");
        await Until(() => library.Entries.Count == 2, "a new one is still found");
        await library.StopAsync("vm1");
    }

    /// <summary>Whatever goes wrong while it looks, or in who listens, no timer ends the process with it.</summary>
    [Fact]
    public async Task AnErrorWhileLookingIsOnlyWrittenDown()
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        var asked = 0;
        library.Changed += () => { asked++; throw new InvalidOperationException("The window broke."); };
        home.Add("vm2");
        await Until(() => asked > 0, "it was told");
        await library.StartAsync("vm1");
        home.Add("vm5");
        await Until(() => library.Entries.Count == 3, "it goes on looking");
        await library.StopAsync("vm1");
        Assert.Single(System.Text.Encoding.UTF8.GetString(Files.Read(Path.Combine(home.Store.Root, "runtime.log"))).Split('\n'), line => line.EndsWith("Showing a change failed: InvalidOperationException: The window broke."));

        // The whole data folder is gone for a while: it can't be looked through at all.
        Files.DeleteFolder(home.Store.Root);
        Assert.False(Directory.Exists(home.Store.Root));
        library.Refresh();
        await Task.Delay(2500);
        home.Store.Prepare();
        home.Add("vm4");
        await Until(() => library.Entries.Count == 1 && library.Entry("vm4") is not null, "it is back");
    }

    /// <summary>Without its console program (sparehost.com) nothing can be set up: it says so at once, and nothing stays "being set up".</summary>
    [Fact]
    public void WithoutItsConsoleProgramItMakesNothing()
    {
        using var home = new TestHome();
        using var library = new Library(home.Services(), TestHome.Kind) { Program = () => new(OwnProgram.ConsoleProgram(Path.Combine(home.Store.Root, "Sparehost.exe"), null), []) };
        Assert.Contains("A part of Sparehost is missing", Assert.Throws<Failure>(() => library.Create(new("vm1", GuestOS.Ubuntu))).Message);
        Assert.Empty(library.Setups);
        Assert.Empty(library.Entries);
    }

    [Fact]
    public async Task OneAppThatTheCommandLineOpensMachinesIn()
    {
        using var home = new TestHome();
        home.Add("vm1");
        using var library = Open(home);
        var shown = new List<string?>();
        await using (var app = AppControl.Claim(home.Store, library, shown.Add))
        {
            Assert.NotNull(app);
            Assert.Null(AppControl.Claim(home.Store, library, shown.Add));
            await AppControl.ActivateAsync(home.Store);
            Assert.Equal($$"""{"name":"vm1","pid":"{{Environment.ProcessId}}","state":"running"}""", (await home.JsonAsync("start", "vm1", "--window")).ToJsonString());
            Assert.NotNull(library.Running("vm1"));
            Assert.Equal([null, "vm1"], shown);
        }
        Assert.False(AppControl.IsRunning(home.Store));
    }
}
