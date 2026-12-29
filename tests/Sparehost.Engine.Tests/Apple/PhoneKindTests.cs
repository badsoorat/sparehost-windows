using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Sparehost.Engine.Tests.Core;
using Xunit;

namespace Sparehost.Engine.Tests.Apple;

public sealed class PhoneKindTests
{
    const long GiB = ResourcePlan.BytesPerGiB;
    static readonly IPhoneTimes Quick = new()
    {
        Look = TimeSpan.FromMilliseconds(30), Appear = TimeSpan.FromMilliseconds(300), Start = TimeSpan.FromSeconds(5), FirstHello = TimeSpan.FromMilliseconds(20), Hello = TimeSpan.FromMilliseconds(30),
        Question = TimeSpan.FromSeconds(1), Stop = TimeSpan.FromSeconds(1), QuickStop = TimeSpan.FromMilliseconds(300), Gone = TimeSpan.FromSeconds(2), MakingEnds = TimeSpan.FromMilliseconds(500), Clipboard = TimeSpan.FromMilliseconds(30),
    };

    /// <summary>A PC with one of the tools, the notice agreed.</summary>
    sealed class Desk : IDisposable
    {
        public TestHome Home { get; } = new();
        public PretendPc Pc { get; }
        public PretendTool Tool { get; }
        public IPhoneKind Kind { get; }
        public PretendClipboard Clipboard { get; } = new();
        public HostServices Services { get; }
        public List<string> Said { get; } = [];

        public Desk(bool windows, PretendPhone? phone = null)
        {
            (Pc, Tool) = PretendTool.New(windows);
            Kind = new(Tool, Pc) { Times = Quick, Service = phone is null ? null : _ => new PhoneService(PhoneLine.Socket(phone.Path)) };
            Services = Home.Services(Clipboard) with { Info = new(false, !windows, windows, 32 * GiB, 16) };
            AppleNotice.Agree(Home.Store);
        }

        public Task CreateAsync(CreateRequest request, CancellationToken cancel = default) => Kind.CreateAsync(request, Services, line => { lock (Said) Said.Add(line); }, cancel);
        public Task LinkAsync(string name = "phone") => CreateAsync(new CreateRequest(name, GuestOS.IOS).Linking("work"));
        public async Task<string> RefusedAsync(CreateRequest request) => (await Assert.ThrowsAsync<Failure>(() => CreateAsync(request))).Message;
        public IRunningMachine Open(string name = "phone") => Kind.Open(Home.Store.Load(name), Services);
        /// <summary>Read while it may be written: Windows minds that.</summary>
        public string Log(string name = "phone") => new RealAppleHost().ReadText(Path.Combine(Home.Store.Directory(name), "runtime.log")) ?? "";
        public void Dispose() => Home.Dispose();
    }

    static CreateRequest New(string name = "phone") => new(name, GuestOS.IOS);

    // MARK: Who may, and where

    [Fact]
    public async Task NotOnAnArmPcAndNotBeforeAPersonAgreed()
    {
        using var desk = new Desk(windows: false);
        Assert.Equal("iPhone machines need a PC with an Intel or AMD processor. This PC has an Arm processor.", desk.Kind.Unavailable(desk.Services.Info with { IsArm64 = true }));
        Assert.Null(desk.Kind.Unavailable(desk.Services.Info));
        File.Delete(Path.Combine(desk.Home.Store.Root, "settings.json"));
        Assert.Equal(AppleNotice.NotAgreed, await desk.RefusedAsync(New().Linking("work")));
        Assert.Empty(desk.Tool.Commands);   // nothing was started
    }

    // MARK: Linking

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task LinkingPointsAtThePhoneAndTouchesNothingOfIt(bool windows)
    {
        using var desk = new Desk(windows);
        await desk.CreateAsync(New().Linking(desk.Tool.PhoneFolder) with { DisplayName = "Test phone", MemoryGiB = 10, Cpus = 6 });
        var machine = desk.Home.Store.Load("phone");
        Assert.Equal((true, 6, 10, "Test phone"), (machine.Installed, machine.Cpu, machine.MemoryGiB, machine.Title));
        Assert.Equal(new AppleFile { PhoneFolder = desk.Tool.PhoneFolder, PhoneName = "work" }, AppleFile.Load(desk.Home.Store.Directory("phone")));
        Assert.Equal(windows ? "iPad mini" : null, machine.DeviceName);
        Assert.DoesNotContain(desk.Tool.Commands, one => one.Arguments.Contains("start") || one.Arguments.Contains("-VM"));
        Assert.Equal("“phone” uses that phone already.", await desk.RefusedAsync(New("second").Linking("work")));
        Assert.Equal("phone", desk.Kind.Phones(desk.Services).Single().UsedBy);
        Assert.False(desk.Home.Store.Exists("second"));
    }

    /// <summary>The app's Restart is: stop it, and when that returns, start it.</summary>
    [Fact]
    public async Task AShutDownThatFailsIsThrownSoARestartNeverComesLater()
    {
        using var desk = new Desk(windows: true);
        await desk.LinkAsync();
        using var library = new Library(desk.Services, _ => desk.Kind);
        await library.StartAsync("phone");
        desk.Tool.Instead["-Stop"] = (_, _, _) => Task.FromResult(PretendTool.Bad("The phone did not answer."));
        var restarted = false;
        async Task RestartAsync() { await library.StopAsync("phone"); restarted = true; await library.StartAsync("phone"); }
        Assert.Contains("The phone did not answer.", (await Assert.ThrowsAsync<Failure>(() => RestartAsync().WaitAsync(TimeSpan.FromSeconds(10)))).Message);
        Assert.Equal(EntryState.Running, library.Entry("phone")!.State);

        // `sparehost stop` in another process hears it too, and ends badly.
        var stop = await desk.Home.RunAsync("stop", "phone");
        Assert.Equal((1, ""), (stop.Code, stop.Out));
        Assert.Equal("sparehost: vphone-windows couldn't shut it down: The phone did not answer.", stop.Error);

        desk.Tool.TurnOff();   // later the person closes the tool's window
        await TestHome.Until(() => library.Entry("phone")!.State == EntryState.Stopped, "it is off");
        await Task.Delay(200);
        Assert.False(restarted || desk.Tool.IsOn);

        desk.Tool.Instead.Clear();
        await library.StartAsync("phone");
        Assert.Equal("stopped", (string)(await desk.Home.JsonAsync("stop", "phone"))["state"]!);
    }

    [Fact]
    public void APhoneThatIsStillBeingMadeIsNotOffered()
    {
        using var desk = new Desk(windows: true);
        var half = Path.Combine(desk.Home.Store.Directory("new"), "phone");
        desk.Pc.Write(@"C:\Users\you\AppData\Roaming\vphone-windows\phones.txt", $"D:\\Phones\\work\r\n{half}\r\n");
        Directory.CreateDirectory(half);
        File.WriteAllText(Path.Combine(half, "Disk.img"), "");   // the tool makes this file early
        Assert.Equal("work", Assert.Single(desk.Kind.Phones(desk.Services)).Name);
        desk.Home.Add("new", GuestOS.IOS);
        new AppleFile { PhoneFolder = half, PhoneName = "new", MadeBySparehost = true }.Save(desk.Home.Store.Directory("new"));
        Assert.Equal("new", desk.Kind.Phones(desk.Services).Single(phone => phone.UsedBy is not null).UsedBy);
    }

    [Theory] [InlineData(null)] [InlineData("{ half")] [InlineData("{}")]
    public async Task WithoutAReadableAppleFileThePhoneInTheFolderCounts(string? text)
    {
        using var desk = new Desk(windows: true);
        var machine = desk.Home.Add("phone", GuestOS.IOS);
        var (folder, store) = (desk.Home.Store.Directory("phone"), desk.Home.Store);
        if (text is not null) File.WriteAllText(Path.Combine(folder, "apple.json"), text);
        Assert.False(IPhoneKind.IsInside(store, machine));
        var phone = Path.Combine(folder, "phone");
        Directory.CreateDirectory(phone);
        Assert.True(IPhoneKind.IsInside(store, machine));   // deleting deletes it, and the question says so
        desk.Pc.Write(@"C:\Users\you\AppData\Roaming\vphone-windows\running\4711.json", System.Text.Json.JsonSerializer.Serialize(new { Pid = 4711, VM = phone.Replace('\\', '/') }));
        lock (desk.Pc.Processes) desk.Pc.Processes[4711] = "qemu-system-aarch64";
        using var library = new Library(desk.Services, _ => desk.Kind);
        Assert.Contains("still on", (await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("phone"))).Message);
        Assert.True(Directory.Exists(phone));
        desk.Tool.TurnOff();
        await library.DeleteAsync("phone");
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task OfSeveralSetupsAtTheSameMomentOnlyOneGetsThePhone()
    {
        using var desk = new Desk(windows: false);
        var names = Enumerable.Range(1, 8).Select(number => $"r{number}").ToList();
        var said = await Task.WhenAll(names.Select(name => Task.Run(async () => { try { await desk.LinkAsync(name); return null; } catch (Failure e) { return e.Message; } })));
        var made = Assert.Single(names, desk.Home.Store.Exists);
        Assert.Equal(7, said.Count(words => words == $"“{made}” uses that phone already."));
    }

    [Fact]
    public async Task WhatCantBeLinkedOrMadeIsSaid()
    {
        using var desk = new Desk(windows: false);
        Assert.Equal("vphone-linux has no finished phone “half”. Its phones: work.", await desk.RefusedAsync(New().Linking("half")));
        var make = await desk.RefusedAsync(New() with { Device = "iPhone17,3" });
        Assert.Contains("./setup/setup.sh and then ./setup/create-vm.sh", make);
        Assert.Contains("--ios --phone", make);
        desk.Pc.Release["ID"] = "ubuntu"; desk.Pc.Release["VERSION_ID"] = "24.04";
        Assert.Contains("needs Ubuntu 25.04 or newer", await desk.RefusedAsync(New().Linking("work")));
        desk.Pc.OnPath.Remove("vphone");
        Assert.StartsWith("vphone-linux isn't on this PC", await desk.RefusedAsync(New().Linking("work")));
        Assert.False(Directory.Exists(desk.Home.Store.Directory("phone")));
    }

    // MARK: Making (Windows)

    [Fact]
    public async Task ANewPhoneIsMadeInsideTheMachinesFolder()
    {
        using var desk = new Desk(windows: true);
        desk.Tool.Instead["vphone-make.ps1"] = (command, line, _) =>
        {
            var folder = command.Arguments[command.Arguments.ToList().IndexOf("-Destination") + 1];
            foreach (var one in new[] { "STEP 1/2 Check this PC", "chatter", "STEP 2/2 Make the phone", "PROGRESS Downloading: 40%" }) line!(one);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Disk.img"), "");
            line!("DONE " + folder);
            return Task.FromResult(new ToolResult(0, [], []));
        };
        await desk.CreateAsync(New() with { Device = "iPhone Duo" });
        Assert.Equal(["Finding vphone-windows…", "Step 1 of 2: Check this PC", "Step 2 of 2: Make the phone", "Downloading: 40%", "iPhone is ready: iPhone Duo on iOS 27.1 in “phone”."], desk.Said);
        var machine = desk.Home.Store.Load("phone");
        Assert.Equal(("iPhone19,4", "iPhone Duo", "27.1", 64), (machine.Device, machine.DeviceName, machine.OsVersion, machine.DiskGiB));
        var file = AppleFile.Load(desk.Home.Store.Directory("phone"))!;
        Assert.True(file.MadeBySparehost);
        Assert.Equal(Path.Combine(desk.Home.Store.Directory("phone"), "phone"), file.PhoneFolder);
        Assert.Contains("No such device: iPhone 4.", await desk.RefusedAsync(New("other") with { Device = "iPhone 4" }));
        desk.Pc.Free = 20_000_000_000;
        Assert.Contains("it needs 80 GB", await desk.RefusedAsync(New("other")));
    }

    [Fact]
    public async Task ASetupThatFailsOrIsStoppedLeavesNothingBehind()
    {
        using var desk = new Desk(windows: true);
        desk.Tool.Instead["vphone-make.ps1"] = (_, line, _) => { line!("FAILED Not enough memory"); return Task.FromResult(PretendTool.Bad("noise")); };
        Assert.Equal("vphone-windows couldn't make the phone: Not enough memory", await desk.RefusedAsync(New()));
        Assert.False(Directory.Exists(desk.Home.Store.Directory("phone")));

        desk.Tool.Instead["vphone-make.ps1"] = (_, line, _) => { line!("DONE somewhere"); return Task.FromResult(new ToolResult(0, [], [])); };
        Assert.StartsWith("vphone-windows ended without making the phone", await desk.RefusedAsync(New()));   // its word alone is not enough

        // Stopped: the tool is asked in its own way first, and gets the time to tidy up.
        using var stop = new CancellationTokenSource();
        var asked = false;
        desk.Tool.Instead["vphone-make.ps1"] = async (command, line, cancel) =>
        {
            stop.Cancel();
            while (!(asked = File.Exists(command.Arguments[^1] + ".cancel"))) await Task.Delay(10, cancel);
            line!("FAILED Cancelled");
            return PretendTool.Bad();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.CreateAsync(New(), stop.Token));
        Assert.True(asked);
        Assert.False(Directory.Exists(desk.Home.Store.Directory("phone")));
    }

    // MARK: On and off

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task ItStartsStopsAndNoticesWhenItsOwnWindowWasClosed(bool windows)
    {
        using var desk = new Desk(windows);
        await desk.LinkAsync();
        await using (var phone = desk.Open())
        {
            await phone.StartAsync();
            Assert.Equal(RunState.Running, phone.State);
            Assert.Null(phone.Screen);
            await phone.RequestStopAsync();
            await phone.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((RunState.Stopped, false), (phone.State, desk.Tool.IsOn));
        }
        await using (var phone = desk.Open())
        {
            await phone.StartAsync();
            desk.Tool.TurnOff();   // the person closed the tool's window
            await phone.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunState.Stopped, phone.State);
        }
    }

    [Fact]
    public async Task ABreakdownTheToolNotedIsTold()
    {
        using var desk = new Desk(windows: true);
        await desk.LinkAsync();
        await using var phone = desk.Open();
        await phone.StartAsync();
        desk.Pc.Write(PretendTool.WindowsPhone + @"\qemu.err.log", "hello\nvphone: crash: access violation at 0x0\nbye\n");
        desk.Tool.TurnOff();
        Assert.Contains("vphone: crash: access violation at 0x0", (await Assert.ThrowsAsync<Failure>(() => phone.Stopped.WaitAsync(TimeSpan.FromSeconds(5)))).Message);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AStartTheToolRefusesShowsItsWords(bool windows)
    {
        using var desk = new Desk(windows);
        await desk.LinkAsync();
        desk.Tool.Instead[windows ? "vphone.ps1" : "start"] = (_, _, _) => Task.FromResult(PretendTool.Bad("ERROR CID 7 is taken"));
        await using var phone = desk.Open();
        Assert.EndsWith("didn't start the phone: ERROR CID 7 is taken", (await Assert.ThrowsAsync<Failure>(() => phone.StartAsync())).Message);
        Assert.Equal(RunState.Stopped, phone.State);
        Assert.True(phone.Stopped.IsCompleted);
    }

    [Fact]
    public async Task AStartThatClaimsSuccessWithoutAPhoneIsNotBelieved()
    {
        using var desk = new Desk(windows: true);
        await desk.LinkAsync();
        desk.Tool.Instead["vphone.ps1"] = (_, _, _) => Task.FromResult(new ToolResult(0, ["vphone-windows started (pid 1)"], []));
        await using var phone = desk.Open();
        Assert.Contains("said it started the phone, but it isn't on", (await Assert.ThrowsAsync<Failure>(() => phone.StartAsync())).Message);
    }

    [Fact]
    public async Task TheLinuxStartGoesOnForMinutesAndIsNotWaitedFor()
    {
        using var desk = new Desk(windows: false);
        await desk.LinkAsync();
        var ended = false;
        desk.Tool.Instead["start"] = async (_, _, cancel) =>
        {
            desk.Tool.TurnOn();
            try { await Task.Delay(Timeout.Infinite, cancel); } finally { ended = true; }
            throw new InvalidOperationException();
        };
        await using var phone = desk.Open();
        await phone.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(ended);
        await phone.TurnOffAsync();
        await TestHome.Until(() => ended, "the start command is let go with the phone");
    }

    [Fact]
    public async Task APhoneThatIsOnAlreadyIsTakenOverNotStartedTwice()
    {
        using var desk = new Desk(windows: false);
        await desk.LinkAsync();
        desk.Tool.TurnOn();
        await using var phone = desk.Open();
        await phone.StartAsync();
        Assert.DoesNotContain(desk.Tool.Commands, one => one.Arguments[0] == "start");   // two emulators on one disk would ruin it
        Assert.Contains("is on already", desk.Log());
    }

    [Fact]
    public async Task AShutDownThatFailsLeavesItOnAndSaysSo()
    {
        using var desk = new Desk(windows: true);
        await desk.LinkAsync();
        await using var phone = desk.Open();
        await phone.StartAsync();
        desk.Tool.Instead["-Stop"] = (_, _, _) => Task.FromResult(PretendTool.Bad("The phone did not answer."));
        await phone.RequestStopAsync();
        await TestHome.Until(() => phone.State == RunState.Running, "it is on again");
        Assert.Contains("couldn't shut it down: The phone did not answer.", desk.Log());
        Assert.Equal("vphone-windows couldn't shut it down: The phone did not answer.", await phone.StopRefused!.WaitAsync(TimeSpan.FromSeconds(5)));
        await phone.TurnOffAsync();   // this doesn't need the tool
        Assert.False(desk.Tool.IsOn);
        Assert.True(phone.Stopped.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("gedit")]
    [InlineData("qemu-system-x86_64")]   // Sparehost's own Ubuntu and Windows machines
    public async Task TurningOffEndsOnlyAProcessThatIsStillTheEmulator(string program)
    {
        using var desk = new Desk(windows: false);
        await desk.LinkAsync();
        await using var phone = desk.Open();
        await phone.StartAsync();
        // The tool's stop hangs, and the number it names belongs to another program by now.
        desk.Tool.Instead["stop"] = async (_, _, cancel) => { await Task.Delay(Timeout.Infinite, cancel); throw new InvalidOperationException(); };
        desk.Tool.Instead["status"] = (_, _, _) => Task.FromResult(new ToolResult(0, ["work running (QEMU pid 4712), vsock CID 7"], []));
        lock (desk.Pc.Processes) desk.Pc.Processes[4712] = program;
        Assert.Contains("couldn't be turned off", (await Assert.ThrowsAsync<Failure>(phone.TurnOffAsync)).Message);
        Assert.True(desk.Pc.ProcessAlive(4712, program));
        desk.Tool.Instead.Remove("status");
        await phone.TurnOffAsync();
        Assert.False(desk.Tool.IsOn);
    }

    [Fact]
    public async Task OnWindowsToo_AnotherMachineWithTheSameNumberIsNotThePhone()
    {
        using var desk = new Desk(windows: true);
        await desk.LinkAsync();
        await using var phone = desk.Open();
        await phone.StartAsync();
        lock (desk.Pc.Processes) desk.Pc.Processes[PretendTool.Emulator] = "qemu-system-x86_64";
        await phone.TurnOffAsync();
        Assert.Equal(RunState.Stopped, phone.State);
        Assert.True(desk.Pc.ProcessAlive(PretendTool.Emulator, "qemu-system-x86_64"));
    }

    [Fact]
    public async Task AToolThatIsStuckNeitherHoldsAStartNorKeepsThePhoneOn()
    {
        static async Task<ToolResult> Stuck(ToolCommand command, Action<string>? line, CancellationToken cancel) { await Task.Delay(Timeout.Infinite, cancel); throw new InvalidOperationException(); }
        using var desk = new Desk(windows: false);
        await desk.LinkAsync();
        desk.Tool.Instead["status"] = Stuck;
        await using (var phone = desk.Open())
            Assert.Contains("vphone-linux didn't answer", (await Assert.ThrowsAsync<Failure>(() => phone.StartAsync().WaitAsync(TimeSpan.FromSeconds(20)))).Message);
        desk.Tool.Instead.Clear();
        await using (var phone = desk.Open())
        {
            await phone.StartAsync();
            (desk.Tool.Instead["status"], desk.Tool.Instead["stop"]) = (Stuck, Stuck);
            await phone.RequestStopAsync();
            await TestHome.Until(() => phone.State == RunState.Running, "it is on again");
            await phone.TurnOffAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(desk.Tool.IsOn);
        }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AToolThatWasChangedSinceIsLookedAtAgainBeforeAStart(bool windows)
    {
        using var desk = new Desk(windows);
        await desk.LinkAsync();
        desk.Pc.Write(PretendTool.WindowsInstall + @"\VERSION", "0.4.0");
        desk.Tool.Instead["describe"] = (_, _, _) => Task.FromResult(new ToolResult(0, ["v0.8.0"], []));
        await using var phone = desk.Open();
        Assert.Contains("is not one Sparehost knows", (await Assert.ThrowsAsync<Failure>(() => phone.StartAsync())).Message);
        Assert.False(desk.Tool.IsOn);
    }

    [Fact]
    public async Task CallingOffAStartLeavesNoEmulator()
    {
        using var desk = new Desk(windows: false);
        await desk.LinkAsync();
        var begun = new TaskCompletionSource();
        desk.Tool.Instead["start"] = async (_, _, cancel) => { begun.SetResult(); try { await Task.Delay(Timeout.Infinite, cancel); } finally { desk.Tool.TurnOn(); } throw new InvalidOperationException(); };
        await using var phone = desk.Open();
        var starting = phone.StartAsync();
        await begun.Task;
        await phone.RequestStopAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        Assert.False(desk.Tool.IsOn);
    }

    [Fact]
    public async Task ItsScreenCantBeUsedFromHere()
    {
        using var desk = new Desk(windows: false);
        await desk.LinkAsync();
        await using var phone = desk.Open();
        foreach (var verb in new[] { "screenshot", "type", "key", "click" })
            Assert.Equal("This machine's screen is in vphone-linux's own window, so Sparehost can't see or press it yet.", (await Assert.ThrowsAsync<Failure>(() => phone.AskAsync(verb, new Dictionary<string, string>()))).Message);
        Assert.Equal("This machine runs in vphone-linux's own window.", (await phone.AskAsync("status", new Dictionary<string, string>()))["window"]);
    }

    // MARK: Deleting

    [Fact]
    public async Task DeletingNeverTouchesALinkedPhone()
    {
        using var desk = new Desk(windows: false);
        var real = Path.Combine(desk.Home.Store.Root, "the-tools-folder", "work");
        Directory.CreateDirectory(real);
        desk.Pc.Variables["VSETUP_DEVICES"] = Path.GetDirectoryName(real)!;
        desk.Pc.Write(Path.Combine(real, ".create-state"), "booted");
        await desk.LinkAsync();
        desk.Tool.TurnOn();   // even one that is on in the tool
        using var library = new Library(desk.Services, _ => desk.Kind);
        await library.DeleteAsync("phone");
        Assert.False(Directory.Exists(desk.Home.Store.Directory("phone")));
        Assert.True(Directory.Exists(real));
    }

    [Fact]
    public async Task APhoneSparehostMadeIsNotDeletedWhileTheToolRunsIt()
    {
        using var desk = new Desk(windows: true);
        await desk.LinkAsync();
        (AppleFile.Load(desk.Home.Store.Directory("phone"))! with { MadeBySparehost = true }).Save(desk.Home.Store.Directory("phone"));
        desk.Tool.TurnOn();
        using var library = new Library(desk.Services, _ => desk.Kind);
        Assert.Contains("still on in vphone-windows's own window", (await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("phone"))).Message);
        desk.Pc.Registry.Clear();   // the tool can't be found any more: its notes still say what runs
        await Assert.ThrowsAsync<Failure>(() => library.DeleteAsync("phone"));
        Assert.True(desk.Home.Store.Exists("phone"));
        desk.Tool.TurnOff();
        await library.DeleteAsync("phone");
        Assert.False(Directory.Exists(desk.Home.Store.Directory("phone")));
    }

    // MARK: The clipboard, through a whole phone

    [Fact]
    public async Task TheClipboardWaitsForASwitchAndForAServiceItKnows()
    {
        await using var service = new PretendPhone();
        using var desk = new Desk(windows: false, service);
        await desk.LinkAsync();
        await using (var phone = desk.Open())
        {
            await phone.StartAsync();
            await TestHome.Until(() => desk.Log().Contains("iOS 27.0.1 has started"), "the phone answers");
            service.Copy("private");
            await Task.Delay(150);
            Assert.Empty(desk.Clipboard.Written);   // off until someone turns it on
            Assert.DoesNotContain(service.Requests, one => one.Contains("clipboard"));
            Assert.True(await phone.ApplySwitchAsync(Switches.Clipboard, true));
            Assert.False(await phone.ApplySwitchAsync(Switches.Sound, true));
            await TestHome.Until(() => service.Requests.Any(one => one.Contains("clipboard.get")), "the phone is asked");
            await Task.Delay(100);
            service.Copy("from the phone");
            await TestHome.Until(() => desk.Clipboard.Text == "from the phone", "it arrives");
            Assert.Equal(["from the phone"], desk.Clipboard.Written);
            await phone.TurnOffAsync();
        }

        service.Health = """{"status":"ok","name":"vphoned","api_version":2}""";
        desk.Services.Switches.Set(desk.Home.Store.Load("phone"), Switches.Clipboard, true);
        service.Requests.Clear();
        await using var other = desk.Open();
        await other.StartAsync();
        await TestHome.Until(() => desk.Log().Contains("speaks version 2; Sparehost knows version 1"), "it is said");
        Assert.DoesNotContain(service.Requests, one => one.Contains("clipboard"));
    }
}

public sealed class PhoneServiceTests
{
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task HealthAndCallsOverASocketAndAPort(bool port)
    {
        await using var phone = new PretendPhone(port);
        using var service = new PhoneService(port ? PhoneLine.Port(phone.Port) : PhoneLine.Socket(phone.Path));
        var health = await service.HealthAsync();
        Assert.Equal((true, null, "27.0.1", true, false), (health.IsReady, health.Problem, health.Ios, health.Can("clipboard"), health.Can("camera")));
        Assert.Equal("copied long before", (await service.CallAsync("clipboard.get")).GetProperty("text").GetString());
        Assert.Equal("The phone refused: no such method", (await Assert.ThrowsAsync<Failure>(() => service.CallAsync("dance"))).Message);
        Assert.Equal(["GET /v1/health", """POST /v1/rpc {"method":"clipboard.get","params":{},"id":1}"""], phone.Requests.Take(2));
    }

    [Fact]
    public async Task SomethingElseThereIsNoticedAndNobodyThereIsAFailure()
    {
        await using var phone = new PretendPhone { Health = """{"status":"ok","name":"nginx"}""" };
        using (var service = new PhoneService(PhoneLine.Socket(phone.Path))) Assert.Contains("something else answers", (await service.HealthAsync()).Problem);
        using var nobody = new PhoneService(PhoneLine.Socket("/tmp/no-such-phone.sock"));
        Assert.StartsWith("The phone's control service doesn't answer", (await Assert.ThrowsAsync<Failure>(() => nobody.HealthAsync())).Message);
    }

    [Fact]
    public async Task TextCrossesBothWaysOnceAndNeverComesBack()
    {
        await using var phone = new PretendPhone();
        using var service = new PhoneService(PhoneLine.Socket(phone.Path));
        var computer = new PretendClipboard();
        var log = new List<string>();
        await using var clipboard = new PhoneClipboard(computer, () => service, log.Add, TimeSpan.FromMilliseconds(20));
        await clipboard.SetAsync(true);
        await Task.Delay(200);
        Assert.Empty(computer.Written);   // what was on the phone before stays there

        computer.Copy("to the phone");
        await TestHome.Until(() => phone.Text == "to the phone", "it is on the phone");
        await Task.Delay(200);
        Assert.Empty(computer.Written);   // no echo

        phone.Copy("héllo 👋");
        await TestHome.Until(() => computer.Text == "héllo 👋", "it is here");
        computer.Copy("to the phone");   // the same text as before, after another
        await TestHome.Until(() => phone.Text == "to the phone", "it is sent again");
        computer.Copy(null);   // a picture
        computer.Copy(new string('x', PhoneClipboard.Longest + 1));
        await TestHome.Until(() => log.Count == 1, "too long is said");
        Assert.Equal("to the phone", phone.Text);
        Assert.Equal(2, phone.Requests.Count(one => one.Contains("clipboard.set")));

        await clipboard.SetAsync(false);
        var (reads, asked) = (computer.Reads, phone.Requests.Count);
        computer.Copy("secret");
        await Task.Delay(150);
        Assert.Equal((reads, asked), (computer.Reads, phone.Requests.Count));   // off: neither side is read
    }
}
