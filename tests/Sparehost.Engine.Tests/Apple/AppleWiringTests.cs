using System.Text.Json.Nodes;
using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Sparehost.Engine.Tests.Core;
using Xunit;

namespace Sparehost.Engine.Tests.Apple;

/// <summary>What the rest of the engine knows about the two Apple kinds: the notice, the command line, sizes, switches, progress.</summary>
public sealed class AppleWiringTests
{
    const long GiB = ResourcePlan.BytesPerGiB;
    static readonly HostInfo Pc = new(false, true, false, 16 * GiB, 8), Arm = Pc with { IsArm64 = true };

    [Fact]
    public async Task NoAppleMachineBeforeAPersonAgreedInTheApp()
    {
        using var home = new TestHome();
        Assert.False(AppleNotice.IsAgreed(home.Store));
        if (!HostInfo.Current.IsArm64)
            foreach (var os in new[] { "--ios", "--macos" }) Assert.Equal(AppleNotice.NotAgreed, await home.RefusedAsync("create", "a", os));
        AppleNotice.Agree(home.Store);
        Assert.True(AppleNotice.IsAgreed(new Store(home.Store.Root)));   // kept, for every process
        // The command line can't set it: it is no setting.
        Assert.StartsWith("Unknown Sparehost setting", await home.RefusedAsync("set", "appleNoticeAgreed", "on"));
    }

    [Fact]
    public void TheNoticeSaysWhatItMust()
    {
        var words = AppleNotice.Text("vphone-linux");
        Assert.Contains($"Apple's {Spelling.Licence} allows macOS and iOS only on Apple's own hardware.", words);
        Assert.Contains("that choice is yours, not Sparehost's", words);
        Assert.Contains("The tool you installed (vphone-linux) downloads Apple's files from Apple", words);
        Assert.Contains("never started one of these on a real PC", words);
        Assert.Contains("No App Store and no Apple ID sign-in.", words);
    }

    [Fact]
    public void CreateWords()
    {
        CreateRequest[] all =
        [
            new CreateRequest("i", GuestOS.IOS) { MemoryGiB = 8, Cpus = 6 }.Linking("work"),
            new CreateRequest("i", GuestOS.IOS).Linking(OperatingSystem.IsWindows() ? @"D:\data\phones\my phone" : "/data/phones/my phone"),
            new CreateRequest("i", GuestOS.IOS) { Device = "iPhone17,3", DisplayName = "Test" },
            new CreateRequest("m", GuestOS.MacOS) { Version = "sequoia", Cpus = 4, MemoryGiB = 8, DiskGiB = 128 },
        ];
        foreach (var request in all) Assert.Equal(request, CreateArguments.Parse(CreateArguments.Of(request), Pc));
        Assert.Contains("--phone", CreateArguments.Of(all[0]));
        Assert.Equal("work", CreateArguments.Parse(["i", "--ios", "--phone", "work"], Pc).LinkedPhone());
        Assert.Null(CreateArguments.Parse(["i", "--ios"], Pc).LinkedPhone());

        string Refused(HostInfo host, params string[] words) => Assert.Throws<Failure>(() => CreateArguments.Parse(words, host)).Message;
        Assert.Contains("not both", Refused(Pc, "i", "--ios", "--phone", "work", "--device", "iPhone17,3"));
        Assert.Equal("--memory must be in 8...16", Refused(Pc, "i", "--ios", "--phone", "work", "--memory", "4"));
        Assert.Equal("Unknown option: --disk", Refused(Pc, "i", "--ios", "--phone", "work", "--disk", "64"));
        Assert.Equal("Unknown option: --phone", Refused(Pc, "a", "--android", "--phone", "work"));
        Assert.Equal("--disk must be in 64...2048", Refused(Pc, "m", "--macos", "--disk", "32"));
        // On an Arm PC the processor is the answer, whatever else is asked.
        Assert.Equal(AppleWords.NeedsIntelOrAmd("macOS"), Refused(Arm, "m", "--macos", "--disk", "1"));
        Assert.Equal(AppleWords.NeedsIntelOrAmd("iPhone"), Refused(Arm, "i", "--ios"));
    }

    [Fact]
    public void Sizes()
    {
        Assert.Equal((8, 12), ResourcePlan.MemoryRange(GuestOS.IOS, 16 * GiB));
        Assert.Equal((4, 12), ResourcePlan.MemoryRange(GuestOS.MacOS, 16 * GiB));
        Assert.Equal([8, 10, 12], ResourcePlan.MemoryChoices(GuestOS.IOS, 16 * GiB, 8));
        Assert.Equal(8, ResourcePlan.RecommendedMemory(GuestOS.IOS, Pc));
        var phone = new ResourcePlan(ResourcePlan.IPhone, 32 * GiB, 16, 100 * GiB);
        Assert.Equal((8, 8, 64), (phone.MemoryGiB, phone.Cores, phone.DiskGiB));
        Assert.Equal(4, new ResourcePlan(ResourcePlan.IPhone, 16 * GiB, 6, 100 * GiB).Cores);
        Assert.Equal((8, 128), new ResourcePlan(ResourcePlan.MacOS, 32 * GiB, 16, 500 * GiB) is var mac ? (mac.MemoryGiB, mac.DiskGiB) : default);
        Assert.Null(ResourcePlan.DiskRefusal(GuestOS.IOS, Pc, 1 * GiB, 0));   // linking takes no room
        Assert.NotNull(ResourcePlan.DiskRefusal(GuestOS.MacOS, Pc, 60 * GiB, 0));
        Assert.Contains("can't be changed", ResourcePlan.StorageRefusal(GuestOS.IOS, 128, 64, 900 * GiB));
        Assert.Equal([64], ResourcePlan.RaisedSizes(GuestOS.IOS, 64, 900 * GiB));
        Assert.Null(ResourcePlan.StorageRefusal(GuestOS.MacOS, 256, 128, 900 * GiB));
        Assert.Equal(64, ResourcePlan.NewSizes(GuestOS.MacOS, 900 * GiB)[0]);
    }

    [Fact]
    public void SwitchesAndWhyTheOthersAreMissing()
    {
        Assert.Equal(["clipboard", "memory"], SettingsCatalog.Of(GuestOS.IOS).Select(setting => setting.Name));
        Assert.Equal(["sound", "microphone", "camera", "memory", "storage"], SettingsCatalog.Of(GuestOS.MacOS).Select(setting => setting.Name));
        Assert.Contains("always on", SettingsCatalog.Refusal("sound", GuestOS.IOS));
        Assert.Contains("no microphone", SettingsCatalog.Refusal("microphone", GuestOS.IOS));
        Assert.Contains("no camera", SettingsCatalog.Refusal("camera", GuestOS.IOS));
        Assert.Contains(OperatingSystem.IsWindows() ? "vphone-windows makes every phone with 64 GB" : "chosen in vphone-linux", SettingsCatalog.Refusal("storage", GuestOS.IOS));
        Assert.Contains("no clipboard sharing", SettingsCatalog.Refusal("clipboard", GuestOS.MacOS));
        using var home = new TestHome();
        var switches = new MachineSwitches(home.Store);
        Machine phone = home.Add("i", GuestOS.IOS), mac = home.Add("m", GuestOS.MacOS);
        Assert.False(switches.IsOn(phone, Switches.Clipboard));   // nothing listens or shares by itself
        Assert.Equal((true, false, false), (switches.IsOn(mac, Switches.Sound), switches.IsOn(mac, Switches.Microphone), switches.IsOn(mac, Switches.Camera)));
    }

    [Fact]
    public void TheFeatureTableAgreesWithTheSwitches()
    {
        foreach (var os in new[] { GuestOS.MacOS, GuestOS.IOS })
        {
            var table = AppleFeatures.Of(os, Pc).ToDictionary(feature => feature.Name);
            Assert.Equal(["Camera", "Clipboard", "Memory", "Microphone", "Processors", "Setup", "Sound", "Storage"], table.Keys.Order());
            foreach (var (name, setting) in new[] { ("Clipboard", "clipboard"), ("Sound", "sound"), ("Microphone", "microphone"), ("Camera", "camera"), ("Memory", "memory"), ("Storage", "storage") })
                Assert.Equal(table[name].State == FeatureState.Built, SettingsCatalog.Refusal(setting, os) is null);
        }
    }

    [Fact]
    public void TheToolsOwnLinesAreShownWhileItIsMade()
    {
        var progress = new SetupProgress(new CreateRequest("i", GuestOS.IOS).Linking("work"));
        Assert.True(progress.Read("Step 2 of 2: Make the phone"));
        Assert.Equal(("Step 2 of 2: Make the phone", null), (progress.State.Status, progress.State.Percent));
        Assert.True(progress.Read("downloading the image: 37% of 850 MB, about 2 min left"));
        Assert.Equal(new SetupState("downloading the image", 37, "37% of 850 MB, about 2 min left", null, false), progress.State);
        Assert.False(progress.Read("sparehost: It broke."));
        Assert.Equal("It broke.", progress.LastError);
    }

    [Fact]
    public async Task AskIsOnlyForTheseMachines()
    {
        using var home = new TestHome();
        home.Add("u"); home.Add("i", GuestOS.IOS);
        Assert.Contains("has nothing to ask", await home.RefusedAsync("ask", "u", "state"));
        Assert.StartsWith("Usage: sparehost ask", await home.RefusedAsync("ask", "i"));
        Assert.Equal("“i” is off. Start it first: sparehost start i", await home.RefusedAsync("ask", "i", "finish-install"));
        await home.JsonAsync("start", "i");
        Assert.Contains("can't be asked “stop”", await home.RefusedAsync("ask", "i", "stop"));   // it has a command of its own
        Assert.Equal("Unknown lifecycle action", await home.RefusedAsync("ask", "i", "dance"));   // the machine's own answer
    }

    [Fact]
    public async Task AMachineWhoseFileCannotBeReadCanStillBeDeleted()
    {
        using var home = new TestHome();
        home.Add("m", GuestOS.MacOS);
        File.WriteAllText(Path.Combine(home.Store.Directory("m"), "machine.json"), "{ half");
        using var library = new Library(home.Services(), TestHome.Kind);
        await library.DeleteAsync("m");
        Assert.False(Directory.Exists(home.Store.Directory("m")));
    }

    [Fact]
    public async Task TheCommandLineSaysOnlyWhatIsKnown()
    {
        using var home = new TestHome();
        foreach (var name in new[] { "linked", "made" })
        {
            home.Add(name, GuestOS.IOS);
            new AppleFile { PhoneFolder = "/x/" + name, PhoneName = name, MadeBySparehost = name == "made" }.Save(home.Store.Directory(name));
        }
        home.Add("m", GuestOS.MacOS);
        new AppleFile { VmName = "sparehost-m", MadeBySparehost = true, InstallerPending = true }.Save(home.Store.Directory("m"));
        var list = (await home.JsonAsync("ls")).AsArray().ToDictionary(one => (string)one!["name"]!, one => one!.AsObject());
        // Only the tool that made a phone knows its size.
        Assert.Equal((false, true, true), (list["linked"].ContainsKey("diskGiB"), list["made"].ContainsKey("diskGiB"), list["m"].ContainsKey("diskGiB")));
        Assert.Equal((true, false), ((bool)list["linked"]["installed"]!, (bool)list["m"]["installed"]!));   // Apple's installer is still to come
        Assert.False((await home.JsonAsync("settings", "linked")).AsObject().ContainsKey("disk"));
        Assert.True((await home.JsonAsync("settings", "made")).AsObject().ContainsKey("disk"));
        new AppleFile { VmName = "sparehost-m", MadeBySparehost = true }.Save(home.Store.Directory("m"));
        Assert.True((bool)(await home.JsonAsync("ls")).AsArray().Single(one => (string)one!["name"]! == "m")!["installed"]!);
    }

    [Fact]
    public void AMachinesAppleFileComesBackAsItWasSaved()
    {
        using var home = new TestHome();
        var folder = home.Store.Directory("i");
        Assert.Null(AppleFile.Load(folder));
        var file = new AppleFile { PhoneFolder = "/x", PhoneName = "work", MadeBySparehost = true };
        file.Save(folder);
        Assert.Equal(file, AppleFile.Load(folder));
        Assert.DoesNotContain("vmName", File.ReadAllText(Path.Combine(folder, "apple.json")));
        File.WriteAllText(Path.Combine(folder, "apple.json"), "{ half");
        Assert.Null(AppleFile.Load(folder));
    }
}

/// <summary>The real start and stop against the stand-in in tests/standins, with real processes.</summary>
public sealed class PhoneStandInTests
{
    static string StandIns([System.Runtime.CompilerServices.CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "standins"));

    [Fact]
    public async Task TheLinuxStandInIsLinkedStartedAndStopped()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var home = new TestHome();
        var (tool, devices) = (Path.Combine(home.Store.Root, "vphone-linux"), Path.Combine(home.Store.Root, "devices"));
        Directory.CreateDirectory(tool); Directory.CreateDirectory(Path.Combine(devices, "work"));
        foreach (var file in new[] { "vphone", "qemu-system-aarch64" }) File.Copy(Path.Combine(StandIns(), "vphone-linux", file), Path.Combine(tool, file));
        File.WriteAllText(Path.Combine(devices, "work", ".create-state"), "booted\n");
        var pc = new StandInPc(new() { ["SPAREHOST_VPHONE"] = Path.Combine(tool, "vphone"), ["VSETUP_DEVICES"] = devices });
        // The stand-in is no git checkout, so its version is answered for it; everything else is the real thing.
        var kind = new IPhoneKind(new StandInRunner("VSETUP_DEVICES", devices), pc) { Times = new() { Look = TimeSpan.FromMilliseconds(100) } };
        AppleNotice.Agree(home.Store);
        var services = home.Services() with { Info = new(false, true, false, 32 * ResourcePlan.BytesPerGiB, 8) };
        await kind.CreateAsync(new CreateRequest("phone", GuestOS.IOS) { MemoryGiB = 9, Cpus = 5 }.Linking("work"), services, _ => { }, default);
        await using var phone = kind.Open(home.Store.Load("phone"), services);
        await phone.StartAsync();
        Assert.True(File.Exists(Path.Combine(devices, "work", "standin.pid")));
        await phone.RequestStopAsync();
        await phone.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
        var calls = File.ReadAllLines(Path.Combine(tool, "calls.txt"));
        Assert.Contains("start work SMP=5 MEM=9G", calls);
        Assert.Contains(calls, call => call.StartsWith("stop work"));
    }

    /// <summary>With an APPDATA of its own, so a real vphone-windows on the same PC never hears of it.</summary>
    [Fact]
    public async Task TheWindowsStandInMakesAPhoneAndItIsStartedAndStopped()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        var (tool, roaming) = (Path.Combine(home.Store.Root, "vphone-windows"), Path.Combine(home.Store.Root, "appdata"));
        Directory.CreateDirectory(tool); Directory.CreateDirectory(roaming);
        foreach (var file in new[] { "VERSION", "vphone.ps1", "vphone-make.ps1" }) File.Copy(Path.Combine(StandIns(), "vphone-windows", file), Path.Combine(tool, file));
        var pc = new StandInPc(new() { ["SPAREHOST_VPHONE"] = tool, ["APPDATA"] = roaming, ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows) });
        var kind = new IPhoneKind(new StandInRunner("APPDATA", roaming), pc) { Times = new() { Look = TimeSpan.FromMilliseconds(100) } };
        AppleNotice.Agree(home.Store);
        var services = home.Services() with { Info = new(false, false, true, 32 * ResourcePlan.BytesPerGiB, 8) };
        var said = new List<string>();
        await kind.CreateAsync(new CreateRequest("p", GuestOS.IOS) { Device = "iPhone17,3", MemoryGiB = 9, Cpus = 5 }, services, line => { lock (said) said.Add(line); }, default);
        Assert.Contains("Step 2 of 2: Make the phone", said);
        Assert.Contains("Making the phone: 40%", said);
        var folder = AppleFile.Load(home.Store.Directory("p"))!.PhoneFolder!;
        Assert.True(File.Exists(Path.Combine(folder, "Disk.img")));
        await using (var phone = kind.Open(home.Store.Load("p"), services))
        {
            await phone.StartAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Assert.Single(Directory.GetFiles(Path.Combine(roaming, "vphone-windows", "running")));
            await phone.RequestStopAsync();
            await phone.Stopped.WaitAsync(TimeSpan.FromMinutes(2));
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(roaming, "vphone-windows", "running")));
        var calls = File.ReadAllLines(Path.Combine(tool, "calls.txt"));
        Assert.Contains($"vphone.ps1 VM={folder} Smp=5 Mem=9G Stop=False ListRunning=False", calls);
        Assert.Contains(calls, call => call.StartsWith($"vphone.ps1 VM={folder} ") && call.Contains("Stop=True"));
    }

    /// <summary>The real runner, with one more variable for the tool.</summary>
    sealed class StandInRunner(string variable, string folder) : IToolRunner
    {
        readonly ProcessToolRunner real = new();
        public Task<ToolResult> RunAsync(ToolCommand command, Action<string>? line = null, CancellationToken cancel = default) => command.Arguments.Contains("describe")
            ? Task.FromResult(new ToolResult(0, ["v0.9.1"], []))
            : real.RunAsync(command with { Environment = command.Environment.Append(new(variable, folder)).ToDictionary() }, line, cancel);
    }

    sealed class StandInPc(Dictionary<string, string> variables) : IAppleHost
    {
        readonly RealAppleHost real = new();
        public string? Environment(string name) => variables.GetValueOrDefault(name);
        public string HomeDirectory => "/nowhere";
        public bool FileExists(string path) => real.FileExists(path);
        public bool DirectoryExists(string path) => real.DirectoryExists(path);
        public string? ReadText(string path) => real.ReadText(path);
        public IReadOnlyList<string> Directories(string path) => real.Directories(path);
        public IReadOnlyList<string> Files(string path) => real.Files(path);
        public string? FindOnPath(string program) => program == "git" ? "/usr/bin/git" : null;
        public string? RegistryValue(string key, string name) => null;
        public long FreeBytes(string path) => 500_000_000_000;   // the stand-ins need none
        public bool ProcessAlive(int pid, string nameContains) => real.ProcessAlive(pid, nameContains);
        public void Kill(int pid) => real.Kill(pid);
        public string? KernelRelease => null;
        public string? OsRelease(string key) => null;
    }
}
