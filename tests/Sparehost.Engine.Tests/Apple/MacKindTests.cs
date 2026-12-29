using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Sparehost.Engine.Tests.Core;
using Xunit;
using static Sparehost.Engine.Tests.Core.TestHome;

namespace Sparehost.Engine.Tests.Apple;

public sealed class MacCheckTests
{
    const long GB = 1_073_741_824;
    static readonly MacChecks.Facts Good = new(IsLinux: true, 32 * GB, 500_000_000_000, "7.2.0-10-generic", null);

    [Fact]
    public void AGoodPcHasNothingToSay() { Assert.Null(MacChecks.Problem(Good)); Assert.Empty(MacChecks.Warnings(Good)); }

    [Fact]
    public void TooLittleMemoryOrDiskIsRefusedInOneSentence()
    {
        Assert.Equal("macOS machines need a PC with 8 GB of memory or more. This PC has 6 GB.", MacChecks.Problem(Good with { MemoryBytes = 6 * GB }));
        Assert.Equal("Not enough disk space for a macOS machine: it needs 80 GB, and 79 GB is free.", MacChecks.Problem(Good with { FreeBytes = 79_900_000_000 }));
        Assert.Equal("no KVM", MacChecks.Problem(Good with { Accelerator = "no KVM" }));
    }

    [Fact]
    public void EightGigabytesAsSoldIsEnoughWithAWarning()
    {
        var small = Good with { MemoryBytes = 8 * GB - 500_000_000 };   // Linux keeps some back
        Assert.Null(MacChecks.Problem(small));
        Assert.Contains("8 GB of memory", Assert.Single(MacChecks.Warnings(small)));
    }

    [Theory]
    [InlineData("7.0.0-14-generic", true)]
    [InlineData("6.8.0-90-generic", true)]
    [InlineData("7.2.0-3-generic", false)]
    [InlineData("7.10.1", false)]
    [InlineData("8.0", false)]
    [InlineData(null, true)]
    public void AnOldLinuxGetsPlainGraphicsAndIsTold(string? kernel, bool old)
    {
        var facts = Good with { KernelRelease = kernel };
        Assert.Equal(old, MacChecks.NeedsPlainGraphics(facts));
        Assert.Equal(old, MacChecks.Warnings(facts).Any(line => line.Contains("older than 7.2") && line.EndsWith("It will be slow.")));
    }

    [Fact]
    public void WindowsHasNoSuchRule() => Assert.False(MacChecks.NeedsPlainGraphics(Good with { IsLinux = false, KernelRelease = null }));

    [Fact]
    public void WithoutWindowsHypervisorPlatformItSaysWhatToTurnOn()
    {
        Assert.Null(MacChecks.WindowsProblem(running: true));
        Assert.Contains("“Windows Hypervisor Platform”", MacChecks.WindowsProblem(running: false));
    }
}

/// <summary>macOS machines from New to Delete, with the tool and the PC pretended.</summary>
public sealed class MacKindTests : IDisposable
{
    const string Program = "/home/you/reims-ctl/bin/reims-ctl", Vm = "sparehost-mac";
    static readonly HostInfo Pc = new(IsArm64: false, IsLinux: true, IsWindows: false, 34_000_000_000, 8);

    readonly TestHome home = new();
    readonly PretendReimsCtl tool = new();
    readonly PretendMacPc pc = new("/home/you") { Files = { Program } };
    readonly List<string> said = [];
    readonly MacKind kind;
    HostServices host;

    public MacKindTests()
    {
        kind = new(tool, pc, () => null) { Every = TimeSpan.FromMilliseconds(30), Times = new() { Short = TimeSpan.FromSeconds(1), Long = TimeSpan.FromSeconds(1), Silent = TimeSpan.FromSeconds(1) } };
        host = home.Services() with { Info = Pc };
        AppleNotice.Agree(home.Store);
    }
    public void Dispose() => home.Dispose();

    string Folder => home.Store.Directory("mac");
    Task CreateAsync(CreateRequest? request = null, CancellationToken cancel = default) => kind.CreateAsync(request ?? new("mac", GuestOS.MacOS), host, said.Add, cancel);
    async Task<string> RefusedAsync(CreateRequest? request = null) => (await Assert.ThrowsAsync<Failure>(() => CreateAsync(request))).Message;

    async Task<IRunningMachine> StartedAsync()
    {
        await CreateAsync();
        var machine = kind.Open(home.Store.Load("mac"), host);
        await machine.StartAsync();
        return machine;
    }

    // MARK: Making

    [Fact]
    public async Task AnArmPcIsRefusedBeforeAnythingRuns()
    {
        host = host with { Info = Pc with { IsArm64 = true } };
        Assert.Equal("macOS machines need a PC with an Intel or AMD processor. This PC has an Arm processor.", kind.Unavailable(host.Info));
        Assert.Equal(kind.Unavailable(host.Info), await RefusedAsync());
        Assert.Empty(tool.Calls);
    }

    [Fact]
    public async Task NothingRunsUntilAPersonAgreedToTheNotice()
    {
        using var fresh = new TestHome();
        host = fresh.Services() with { Info = Pc };
        Assert.Equal(AppleNotice.NotAgreed, await RefusedAsync());
        Assert.Empty(tool.Calls);
        Assert.Empty(fresh.Store.All());
    }

    [Fact]
    public async Task WithoutTheToolItSaysWhereToGetItAndTheTileStaysUsable()
    {
        pc.Files.Clear();
        Assert.Null(kind.Unavailable(Pc));
        Assert.Contains("https://github.com/steelbrain/reims-vgpu", await RefusedAsync());
        Assert.False((await kind.OfferAsync(host)).IsToolFound);
    }

    [Fact]
    public async Task AnOldToolMakesAndStartsNothing()
    {
        await CreateAsync();
        tool.Instead["--version"] = _ => new(0, ["reims-ctl 2026-12-14.26fbaaa (x)"], []);
        Assert.Contains("2026-12-14.26fbaaa", await RefusedAsync(new("other", GuestOS.MacOS)));
        await Assert.ThrowsAsync<Failure>(() => kind.Open(home.Store.Load("mac"), host).StartAsync());
        Assert.DoesNotContain(tool.Calls, call => call.StartsWith("start") || call.StartsWith("create sparehost-other"));
    }

    [Fact]
    public async Task ANewMachineIsMadeInItsOwnFolderWithTheAgreedSizes()
    {
        await CreateAsync(new("mac", GuestOS.MacOS) { Version = "sequoia", Cpus = 2, MemoryGiB = 6, DiskGiB = 100, DisplayName = "My Mac" });
        Assert.Equal($"create {Vm} --dir {Path.Combine(Folder, "reims")} --macos sequoia --cpus 2 --memory 6G --disk-size 100G", Assert.Single(tool.Changes));
        var machine = home.Store.Load("mac");
        Assert.Equal((GuestOS.MacOS, "macOS 15", "My Mac", 2, 6, 100, true), (machine.Guest, machine.VersionTitle, machine.Title, machine.Cpu, machine.MemoryGiB, machine.DiskGiB, machine.Installed));
        Assert.True(MacKind.IsInstallPending(home.Store, "mac"));
        Assert.Contains("Downloading the image: 37% of 850 MB, about 2 min left", said);
        Assert.Contains("reims-ctl says: usb: no rule", said);   // the doctor failed, and it went on
        Assert.DoesNotContain(said, line => line.Contains("macOS is installed."));
        Assert.Contains(said, line => line.Contains("Reinstall macOS"));
    }

    [Fact]
    public async Task WithNoSizesAskedItGetsTheAgreedOnes()
    {
        await CreateAsync();
        Assert.EndsWith("--macos tahoe --cpus 4 --memory 8G --disk-size 128G", Assert.Single(tool.Changes));
    }

    [Fact]
    public async Task EveryCallUsesSparehostsOwnListAndNotThePersons()
    {
        await using (var machine = await StartedAsync()) await machine.TurnOffAsync();
        await kind.DeleteAsync(host, "mac");
        Assert.NotEmpty(tool.Commands);
        Assert.All(tool.Commands, command =>
        {
            Assert.Equal(Program, command.Program);
            Assert.Equal(Path.Combine(home.Store.Root, "reims-ctl", "config"), command.Environment["REIMS_CTL_CONFIG_DIR"]);
            Assert.Equal(Path.Combine(home.Store.Root, "reims-ctl", "data"), command.Environment["REIMS_CTL_DATA_DIR"]);
        });
    }

    [Fact]
    public async Task OnAnOldUbuntuItIsMadeWithPlainGraphicsAndToldSo()
    {
        pc.KernelRelease = "7.0.0-14-generic";
        await CreateAsync();
        Assert.EndsWith("--graphics vmware-svga", Assert.Single(tool.Changes));
        Assert.Contains("This PC's Linux (7.0) is older than 7.2, so macOS runs without graphics acceleration. It will be slow.", said);
    }

    [Theory]
    [InlineData("memory", "--memory must be in 4...")]
    [InlineData("disk", "--disk must be in 64...")]
    [InlineData("version", "No such macOS: 27")]
    public async Task WhatCannotBeIsRefusedBeforeTheToolRuns(string what, string words)
    {
        var request = new CreateRequest("mac", GuestOS.MacOS);
        Assert.StartsWith(words, await RefusedAsync(what switch { "memory" => request with { MemoryGiB = 2 }, "disk" => request with { DiskGiB = 32 }, _ => request with { Version = "27" } }));
        Assert.Empty(tool.Calls);
    }

    [Fact]
    public async Task AFailedTryLeavesNothingAndSaysTheToolsWords()
    {
        tool.Instead["create"] = command =>
        {
            tool.Machines[command.Arguments[1]] = ("stopped", "", null);
            return PretendReimsCtl.Bad("Apple's server said 503");
        };
        Assert.Equal("reims-ctl: Apple's server said 503", await RefusedAsync());
        Assert.Empty(tool.Machines);
        Assert.False(Directory.Exists(Folder));
        tool.Instead.Clear();
        await CreateAsync();   // and the same name works again
    }

    [Fact]
    public async Task ATryThatWasCutOffIsMadeAgainFromTheStart()
    {
        await CreateAsync();
        var half = home.Store.Load("mac");
        half.Installed = false;
        home.Store.Save(half);
        await CreateAsync();
        Assert.Equal(["create", "stop", "delete", "create"], tool.Changes.Select(call => call.Split(' ')[0]));
        Assert.Contains("already exists", await RefusedAsync());   // a finished one is never made over
    }

    // MARK: Running

    [Fact]
    public async Task SettingsChangedSinceReachTheToolBeforeItStarts()
    {
        await CreateAsync();
        var changed = home.Store.Load("mac");
        (changed.MemoryGiB, changed.Cpu, changed.DiskGiB) = (12, 6, 256);
        home.Store.Save(changed);
        await using var machine = kind.Open(changed, host);
        await machine.StartAsync();
        Assert.Equal([$"set {Vm} --cpus 6 --memory 12G", $"resize {Vm} 256G", $"set {Vm} --audio=true", $"set {Vm} --audio-input off", $"set {Vm} --webcam off", $"start {Vm}"], tool.Changes.Skip(1));
        // The tool's three commands for inside macOS are passed on.
        var todo = (await machine.AskAsync("status", new Dictionary<string, string>()))["todo"];
        Assert.Contains("diskutil one\ndiskutil two\ndiskutil three", todo);

        await machine.TurnOffAsync();
        Assert.Contains("diskutil one\ndiskutil two\ndiskutil three", string.Join("\n", MacKind.ToDo(home.Store, "mac")));   // kept while it is off
        await using var again = kind.Open(home.Store.Load("mac"), host);
        await again.StartAsync();
        Assert.Single(tool.Changes, call => call.StartsWith("resize"));   // grown once
        Assert.Single(((MacMachine)again).Notes, line => line == "diskutil two");
    }

    [Fact]
    public async Task ADiskThatCannotGrowKeepsItsSizeAndMacOSStarts()
    {
        await CreateAsync();
        var changed = home.Store.Load("mac");
        changed.DiskGiB = 256;
        home.Store.Save(changed);
        tool.Instead["resize"] = _ => PretendReimsCtl.Bad("no room");
        await using var machine = kind.Open(changed, host);
        await machine.StartAsync();
        Assert.Equal(RunState.Running, machine.State);
        Assert.Equal(128, home.Store.Load("mac").DiskGiB);
    }

    [Fact]
    public async Task OneThatAlreadyRunsCountsAsStarted()
    {
        await CreateAsync();
        // Started by someone between Sparehost's look and its start.
        tool.Instead["start"] = command => { tool.Be(Vm, "running"); return PretendReimsCtl.Bad($"{Vm} already runs (pid 7)"); };
        await using var machine = kind.Open(home.Store.Load("mac"), host);
        await machine.StartAsync();
        Assert.Equal(RunState.Running, machine.State);
        Assert.Null(machine.Screen);
    }

    [Fact]
    public async Task AStartTheToolRefusesShowsItsWordsAndIsOver()
    {
        await CreateAsync();
        tool.Instead["start"] = _ => PretendReimsCtl.Bad("this Linux is too old");
        var machine = kind.Open(home.Store.Load("mac"), host);
        Assert.Equal("reims-ctl: this Linux is too old", (await Assert.ThrowsAsync<Failure>(() => machine.StartAsync())).Message);
        Assert.Equal(RunState.Stopped, machine.State);
        await machine.Stopped;
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("missing")]
    public async Task OneTheToolCannotRunIsNotStarted(string state)
    {
        await CreateAsync();
        tool.Be(Vm, state);
        await Assert.ThrowsAsync<Failure>(() => kind.Open(home.Store.Load("mac"), host).StartAsync());
        Assert.DoesNotContain(tool.Calls, call => call.StartsWith("start"));
    }

    [Fact]
    public async Task ShutDownInItsOwnWindowItShowsAsStoppedHere()
    {
        await using var machine = await StartedAsync();
        tool.Be(Vm, "paused");
        await Task.Delay(150);
        Assert.Equal(RunState.Running, machine.State);
        tool.Be(Vm, "stopped");
        await machine.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunState.Stopped, machine.State);
    }

    [Theory]
    [InlineData("stopped", "QEMU ended", "QEMU ended")]
    [InlineData("missing", null, "is gone")]
    [InlineData("broken", null, "can't read")]
    public async Task OneThatEndsBadlySaysWhy(string state, string? why, string words)
    {
        await using var machine = await StartedAsync();
        tool.Be(Vm, state, why);
        Assert.Contains(words, (await Assert.ThrowsAsync<Failure>(() => machine.Stopped.WaitAsync(TimeSpan.FromSeconds(10)))).Message);
    }

    [Fact]
    public async Task AToolThatDoesNotAnswerForAWhileStopsNothing()
    {
        await using var machine = await StartedAsync();
        tool.Instead["list"] = _ => PretendReimsCtl.Bad("busy");
        await Task.Delay(300);
        Assert.Equal(RunState.Running, machine.State);
        tool.Instead.Clear();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]   // macOS didn't shut down in time, so the tool turned it off
    public async Task AskedToStopItSaysSoAtOnceAndStopsWhenTheToolIsDone(int code)
    {
        await using var machine = await StartedAsync();
        var slow = new TaskCompletionSource();
        tool.ShutsDown = slow.Task;
        tool.Instead["stop"] = _ => { tool.Be(Vm, "stopped"); return new(code, [], []); };
        await machine.RequestStopAsync();
        Assert.Equal(RunState.Stopping, machine.State);
        slow.SetResult();
        await machine.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AStopThatFailedCanBeTriedAgain()
    {
        await using var machine = await StartedAsync();
        tool.Instead["stop"] = _ => PretendReimsCtl.Bad("busy");
        await machine.RequestStopAsync();
        await Until(() => machine.State == RunState.Running, "it says it is still on");
        Assert.Equal("reims-ctl: busy", await machine.StopRefused!.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<Failure>(machine.TurnOffAsync);
        Assert.Equal(RunState.Running, machine.State);
        tool.Instead.Clear();
        await machine.RequestStopAsync();
        await machine.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TurningItOffDoesNotWaitForMacOSToShutDown()
    {
        await using var machine = await StartedAsync();
        tool.ShutsDown = new TaskCompletionSource().Task;   // never
        await machine.RequestStopAsync();
        await machine.TurnOffAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunState.Stopped, machine.State);
        Assert.Equal($"stop {Vm} --force", tool.Changes[^1]);
    }

    [Fact]
    public async Task OnlyTheCameraChangesWhileItRuns()
    {
        await using var machine = await StartedAsync();
        Assert.True(await machine.ApplySwitchAsync(Switches.Camera, true));
        Assert.False(await machine.ApplySwitchAsync(Switches.Sound, false));
        Assert.False(await machine.ApplySwitchAsync(Switches.Microphone, true));
        Assert.False(await machine.ApplySwitchAsync(Switches.Clipboard, true));
        Assert.Equal([$"set {Vm} --webcam default", $"set {Vm} --audio=false", $"set {Vm} --audio-input default"], tool.Changes.TakeLast(3));
    }

    [Fact]
    public async Task TheStepsStayUntilSomeoneSaysMacOSIsInstalled()
    {
        await using var machine = await StartedAsync();
        var none = new Dictionary<string, string>();
        Assert.Contains("Reinstall macOS", (await machine.AskAsync("status", none))["todo"]);
        Assert.Equal("the installer goes at the next start", (await machine.AskAsync("finish-install", none))["note"]);
        Assert.Equal($"eject {Vm}", tool.Changes[^1]);
        Assert.False((await machine.AskAsync("status", none)).ContainsKey("todo"));
        Assert.False(MacKind.IsInstallPending(home.Store, "mac"));
    }

    [Fact]
    public async Task ItsScreenCannotBeUsedFromSparehost()
    {
        await using var machine = await StartedAsync();
        foreach (var verb in (string[])["screenshot", "type", "key", "click"])
            Assert.Equal("This machine's screen is in reims-ctl's own window, so Sparehost can't see or press it yet.",
                (await Assert.ThrowsAsync<Failure>(() => machine.AskAsync(verb, new Dictionary<string, string>()))).Message);
    }

    // MARK: A tool that is stuck or broken

    [Theory]
    [InlineData("--version")]
    [InlineData("list")]
    [InlineData("set")]
    [InlineData("start")]
    public async Task AStartWithAToolThatNeverAnswersEndsAndSaysSo(string verb)
    {
        await CreateAsync();
        tool.Hangs.Add(verb);
        var machine = kind.Open(home.Store.Load("mac"), host);
        var said = (await Assert.ThrowsAsync<Failure>(() => machine.StartAsync().WaitAsync(TimeSpan.FromSeconds(20)))).Message;
        Assert.Equal("reims-ctl didn't answer for 1 seconds, so Sparehost ended that command. Try again.", said);
        Assert.Equal(RunState.Stopped, machine.State);
        // A start that was cut off may have got as far as macOS.
        Assert.Equal(verb == "start", tool.Calls.Contains($"stop {Vm} --force"));
    }

    [Fact]
    public async Task ACommandToOneThatIsOnNeverWaitsForEver()
    {
        await using var machine = await StartedAsync();
        foreach (var verb in (string[])["eject", "stop", "set"]) tool.Hangs.Add(verb);
        var none = new Dictionary<string, string>();
        foreach (var stuck in (Func<Task>[])[() => machine.AskAsync("finish-install", none), machine.TurnOffAsync, () => machine.ApplySwitchAsync(Switches.Camera, true)])
            Assert.Contains("didn't answer", (await Assert.ThrowsAsync<Failure>(() => stuck().WaitAsync(TimeSpan.FromSeconds(20)))).Message);
        Assert.Equal(RunState.Running, machine.State);
        tool.Hangs.Clear();
    }

    [Fact]
    public async Task MakingOneThatSaysNothingIsGivenUp()
    {
        tool.Hangs.Add("create");
        Assert.Contains("reims-ctl said nothing for", await RefusedAsync());
        Assert.False(Directory.Exists(Folder));
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task ABrokenToolDoesNotKeepAMachineThatIsOff(bool hangs)
    {
        await CreateAsync();
        if (hangs) tool.Hangs.Add("list"); else tool.Instead["list"] = _ => throw new Failure("reims-ctl couldn't be started: no such program");
        pc.Texts[Path.Combine(Folder, "reims", "qemu.pid")] = "77\n";
        pc.Alive.Add(77);
        Assert.Contains("can't turn it off", (await Assert.ThrowsAsync<Failure>(() => kind.DeleteAsync(host, "mac"))).Message);
        pc.Alive.Clear();
        await kind.DeleteAsync(host, "mac");
    }

    // MARK: Deleting

    [Fact]
    public async Task DeletingTurnsItOffDeletesItAndLooks()
    {
        await CreateAsync();
        tool.Be(Vm, "running");   // left on in the tool's own window
        await kind.DeleteAsync(host, "mac");
        Assert.Equal([$"stop {Vm} --force", $"delete {Vm} --yes"], tool.Changes.TakeLast(2));
        Assert.Empty(tool.Machines);
    }

    [Fact]
    public async Task WithoutAReadableAppleFileItIsStillTurnedOffAndDeletedAndNeverWhileOn()
    {
        await CreateAsync();
        tool.Be(Vm, "running");
        File.WriteAllText(Path.Combine(Folder, "apple.json"), "{ half");
        await kind.DeleteAsync(host, "mac");   // the tool made nothing in this pretence, so there is no folder of its own
        Assert.NotEmpty(tool.Machines);
        Directory.CreateDirectory(Path.Combine(Folder, "reims"));
        await kind.DeleteAsync(host, "mac");
        Assert.Empty(tool.Machines);
        pc.Texts[Path.Combine(Folder, "reims", "qemu.pid")] = "77";   // one the tool's list doesn't have, and it is on
        pc.Alive.Add(77);
        await Assert.ThrowsAsync<Failure>(() => kind.DeleteAsync(host, "mac"));
    }

    [Fact]
    public async Task ADeleteThatDidNothingIsNoticed()
    {
        await CreateAsync();
        tool.Instead["delete"] = _ => new(0, ["nothing deleted"], []);
        Assert.Contains("nothing deleted", (await Assert.ThrowsAsync<Failure>(() => kind.DeleteAsync(host, "mac"))).Message);
    }

    [Fact]
    public async Task WithTheToolGoneAMachineThatIsOffCanStillBeDeleted()
    {
        await CreateAsync();
        pc.Files.Clear();
        await kind.DeleteAsync(host, "mac");
        pc.Texts[Path.Combine(Folder, "reims", "qemu.pid")] = "77\n";
        pc.Alive.Add(77);
        await Assert.ThrowsAsync<Failure>(() => kind.DeleteAsync(host, "mac"));
    }
}
