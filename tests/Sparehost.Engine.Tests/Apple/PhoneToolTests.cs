using System.Diagnostics;
using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Xunit;

namespace Sparehost.Engine.Tests.Apple;

public sealed class PhoneToolTests
{
    const long GiB = ResourcePlan.BytesPerGiB;
    static readonly HostInfo Linux = new(false, true, false, 32 * GiB, 16), Windows = new(false, false, true, 32 * GiB, 16);

    // MARK: Finding it

    [Fact]
    public async Task TheLinuxToolIsFoundAndItsCheckoutSaysTheVersion()
    {
        var (pc, runner) = PretendTool.New(windows: false);
        var tool = await new IPhoneKind(runner, pc).ToolAsync(Linux);
        Assert.Equal(("vphone-linux", "/home/you/.local/bin/vphone", "v0.9.1", null), (tool.Name, tool.Location, tool.Version, tool.Problem));
        // The command on the PATH is a link; the tag is asked where it leads.
        Assert.Equal(["-C", "/home/you/vphone-linux", "describe", "--tags"], runner.Commands.Single().Arguments);
    }

    [Fact]
    public async Task ACopyThePersonNamedIsNeverSwappedForAnother()
    {
        var (pc, runner) = PretendTool.New(windows: false);
        pc.Variables["SPAREHOST_VPHONE"] = "/opt/mine/vphone";
        var tool = await new IPhoneKind(runner, pc).ToolAsync(Linux);
        Assert.False(tool.Found);
        Assert.Contains("https://github.com/YahiaAngelo/vphone-linux", tool.Problem);
        Assert.Contains("separate project by other people, unsigned and experimental", tool.Problem);
        pc.Write("/opt/mine/vphone", "");
        Assert.Equal("/opt/mine/vphone", (await new IPhoneKind(runner, pc).ToolAsync(Linux)).Location);
    }

    [Fact]
    public async Task TheWindowsToolIsFoundInTheRegistryThenInItsUsualFolder()
    {
        var (pc, runner) = PretendTool.New(windows: true);
        var kind = new IPhoneKind(runner, pc);
        Assert.Equal((PretendTool.WindowsInstall, "0.6.1", null), (await kind.ToolAsync(Windows)) is var tool ? (tool.Location, tool.Version, tool.Problem) : default);
        pc.Registry.Clear();
        Assert.False((await kind.ToolAsync(Windows)).Found);
        pc.Variables["LOCALAPPDATA"] = @"C:\Users\you\AppData\Local";
        pc.Write(@"C:\Users\you\AppData\Local\Programs\vphone-windows\vphone.ps1", "");
        Assert.True((await kind.ToolAsync(Windows)).Found);
    }

    [Theory]
    [InlineData(true, "0.5.68", false)] [InlineData(true, "0.5.69", true)] [InlineData(true, "0.7.0", true)] [InlineData(true, "", false)]
    [InlineData(false, "v0.9", false)] [InlineData(false, "v0.9.1", true)] [InlineData(false, "v0.9.1-12-g67f471d", true)] [InlineData(false, "v0.10", true)] [InlineData(false, "v1.0", true)] [InlineData(false, "main", false)]
    public async Task AnOlderOrUnreadableVersionStopsAndANewerGoesOn(bool windows, string version, bool goes)
    {
        var (pc, runner) = PretendTool.New(windows);
        pc.Write(PretendTool.WindowsInstall + @"\VERSION", version);
        runner.Instead["describe"] = (_, _, _) => Task.FromResult(new ToolResult(0, [version], []));
        var tool = await new IPhoneKind(runner, pc).ToolAsync(windows ? Windows : Linux);
        Assert.True(tool.Found);
        if (goes) Assert.Null(tool.Problem);
        else Assert.Equal($"This version of {tool.Name} ({(version.Length == 0 ? "unknown" : version)}) is not one Sparehost knows. Sparehost was written for {tool.TestedWith}.", tool.Problem);
    }

    [Fact]
    public async Task WithoutGitTheVersionIsUnknownAndThatIsOnlyAWarning()
    {
        var (pc, runner) = PretendTool.New(windows: false);
        pc.OnPath.Remove("git");
        var tool = await new IPhoneKind(runner, pc).ToolAsync(Linux);
        Assert.Equal((null, null), (tool.Version, tool.Problem));
        Assert.Contains("v0.9.1", tool.Warning);
    }

    [Theory]
    [InlineData(128, "")]   // "No names found": a ZIP or a shallow clone
    [InlineData(0, "")]
    public async Task ACheckoutWithoutTagsIsOnlyAWarningToo(int code, string line)
    {
        var (pc, runner) = PretendTool.New(windows: false);
        runner.Instead["describe"] = (_, _, _) => Task.FromResult(new ToolResult(code, [line], ["fatal: No names found"]));
        var tool = await new IPhoneKind(runner, pc).ToolAsync(Linux);
        Assert.Equal((null, null), (tool.Version, tool.Problem));
        Assert.Contains("v0.9.1", tool.Warning);
    }

    // MARK: Its phones

    [Fact]
    public void OnlyFinishedPhonesAreListed()
    {
        using var home = new Core.TestHome();
        var (pc, runner) = PretendTool.New(windows: false);
        pc.Write("/home/you/vphone-setup-work/devices/-rf/.create-state", "booted");   // the tool would read it as an option
        var linux = new IPhoneKind(runner, pc).Phones(home.Services() with { Info = Linux });
        Assert.Equal([("work", PretendTool.LinuxPhone, (string?)null)], linux.Select(phone => (phone.Name, phone.Folder, phone.Model)));

        (pc, runner) = PretendTool.New(windows: true);
        var windows = new IPhoneKind(runner, pc).Phones(home.Services() with { Info = Windows });
        var only = Assert.Single(windows);   // "gone" is still in the tool's list, but its disk isn't there
        Assert.Equal(("work", PretendTool.WindowsPhone, "iPad mini"), (only.Name, only.Folder, only.ModelName));
    }

    [Fact]
    public void AnotherFolderForLinuxPhonesIsRespected()
    {
        using var home = new Core.TestHome();
        var (pc, runner) = PretendTool.New(windows: false);
        pc.Variables["VSETUP_DEVICES"] = "/data/phones";
        pc.Write("/data/phones/big/.create-state", "booted\n");
        Assert.Equal("/data/phones/big", Assert.Single(new IPhoneKind(runner, pc).Phones(home.Services() with { Info = Linux })).Folder);
    }

    // MARK: What the tools say

    [Theory]
    [InlineData("work running (QEMU pid 4711), vsock CID 3", "work", true, 4711, 3)]
    [InlineData("work stopped, vsock CID 3", "work", false, null, 3)]
    [InlineData("stopped, vsock CID 4", "work", false, null, 4)]
    [InlineData("running stopped, vsock CID 3", "running", false, null, 3)]
    [InlineData("stopped running (QEMU pid 9), vsock CID 3", "stopped", true, 9, 3)]
    [InlineData("other running (QEMU pid 9), vsock CID 3", "work", null, null, null)]
    [InlineData("ERROR no such phone", "work", null, null, null)]
    public void TheStatusWordCounts(string line, string name, bool? on, int? process, int? cid) => Assert.Equal((on, process, cid), VPhoneLinux.Status([line], name));

    [Fact]
    public void AStateFileThatIsHalfWrittenOrOddSaysNothing()
    {
        Assert.Equal((12, "D:/Phones/work", (int?)4466), VPhoneWindows.Running("\uFEFF{\"Pid\":12,\"Vsock\":\"4466\",\"VM\":\"D:/Phones/work\"}"));
        foreach (var odd in new[] { null, "", "{\"Pid\":12", "[]", "{\"VM\":\"x\"}", "{\"Pid\":0,\"VM\":\"x\"}", "{\"Pid\":12,\"VM\":null}" }) Assert.Null(VPhoneWindows.Running(odd));
        Assert.Null(VPhoneWindows.Running("{\"Pid\":12,\"Vsock\":70000,\"VM\":\"x\"}")!.Value.Port);
    }

    [Theory]
    [InlineData("STEP 1/2 Check this PC", "Step", "Step 1 of 2: Check this PC")]
    [InlineData("PROGRESS Downloading: 12%", "Progress", "Downloading: 12%")]
    [InlineData(@"DONE D:\Phones\new", "Done", @"D:\Phones\new")]
    [InlineData("FAILED Not enough memory", "Failed", "Not enough memory")]
    [InlineData("STEPS are fun", "Other", "STEPS are fun")]
    public void TheMakersLines(string line, string kind, string text) => Assert.Equal((kind, text), (MakeLine.Read(line).Kind.ToString(), MakeLine.Read(line).Text));

    [Fact]
    public void AToolsLastWordsAreKeptWithoutPowerShellsNotes()
    {
        Assert.Equal("The phone is in use.", VPhoneTool.LastWords(new(1, ["starting"], ["The phone is in use.", @"At C:\x\vphone.ps1:88 char:5", "+     throw 'x'", "    + CategoryInfo : OperationStopped", ""])));
        Assert.Equal("ERROR CID 3 is taken", VPhoneTool.LastWords(new(1, ["ERROR CID 3 is taken"], [])));
        Assert.Contains("code 9", VPhoneTool.LastWords(new(9, [], [])));
    }

    // MARK: The commands

    [Fact]
    public void MemoryAndProcessorsAreGivenAtEveryStart()
    {
        var phone = new PhoneEntry("my phone; rm -rf", @"D:\Phones\my phone", null);
        var linux = new VPhoneLinux(new ProcessToolRunner(), new PretendPc()).Start("/x/vphone", phone, 6, 12);
        Assert.Equal(["start", "my phone; rm -rf"], linux.Arguments);   // one argument, whatever is in it
        Assert.Equal(("6", "12G"), (linux.Environment["SMP"], linux.Environment["MEM"]));

        var pc = new PretendPc { Variables = { ["SystemRoot"] = @"C:\Windows" } };
        var windows = new VPhoneWindows(new ProcessToolRunner(), pc);
        var start = windows.Start(@"C:\vphone", phone, 6, 12);
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", start.Program);
        Assert.Equal(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", @"C:\vphone\vphone.ps1", "-VM", @"D:\Phones\my phone", "-Smp", "6", "-Mem", "12G"], start.Arguments);
        Assert.Equal(["-Stop", "-VM", @"D:\Phones\my phone"], windows.Stop(@"C:\vphone", phone).Arguments.Skip(5));
        Assert.Equal([@"C:\vphone\vphone-make.ps1", "-Destination", @"D:\new", "-Device", "iPhone19,4", "-Log", @"D:\make.log"],
            windows.Make(@"C:\vphone", @"D:\new", PhoneModel.Find("iPhone Duo")!, @"D:\make.log").Arguments.Skip(4));
    }

    // MARK: What the PC must have

    [Fact]
    public void WhatThisPcLacksIsSaidInOneSentence()
    {
        string? On(HostInfo pc, string? version = "26.04", bool making = false, long free = 0, string id = "ubuntu") => IPhoneChecks.Refusal("vphone-linux", pc, (id, version), making, free);
        Assert.Null(On(Linux));
        Assert.Null(On(Linux, "25.04"));
        Assert.Equal("vphone-linux needs Ubuntu 25.04 or newer. This PC has Ubuntu 24.04.", On(Linux, "24.04"));
        Assert.Null(On(Linux, "13", id: "debian"));
        Assert.Null(On(Linux, null));
        Assert.Null(On(Linux with { MemoryBytes = (long)(15.4 * GiB) }));   // a 16 GB PC as Linux counts it
        Assert.Equal("An iPhone needs a PC with 16 GB of memory or more. This PC has 8 GB.", On(Linux with { MemoryBytes = 8 * GiB }));
        Assert.Null(On(Windows, making: true, free: 80_000_000_000));
        Assert.Equal("Not enough disk space for a new iPhone: it needs 80 GB, and 40 GB is free.", On(Windows, making: true, free: 40_500_000_000));
    }

    [Fact]
    public void WarningsStopNothing()
    {
        Assert.Empty(IPhoneChecks.Warnings("vphone-linux", Linux, []));
        Assert.Equal(["vphone-linux asks for 8 or more processor threads; this PC has 6."], IPhoneChecks.Warnings("vphone-linux", Linux with { Cores = 6 }, []));
        Assert.Empty(IPhoneChecks.Warnings("vphone-windows", Windows with { Cores = 6 }, ["Intel(R) UHD Graphics", "NVIDIA GeForce RTX 3060 Ti"]));
        Assert.Equal(["Only NVIDIA cards are reported to work with vphone-windows."], IPhoneChecks.Warnings("vphone-windows", Windows, ["AMD Radeon RX 9070 XT"]));
        Assert.StartsWith("Sparehost couldn't read which graphics card", IPhoneChecks.Warnings("vphone-windows", Windows, []).Single());
    }

    // MARK: Running a program

    /// <summary>A few lines of the system's own script language, as a program: PowerShell on Windows, else sh.</summary>
    static ToolCommand Script(Core.TestHome home, string sh, string powerShell, params string[] arguments)
    {
        if (!OperatingSystem.IsWindows()) return new("/bin/sh", ["-c", sh, "sh", .. arguments]);
        var file = Path.Combine(home.Store.Root, "test.ps1");
        File.WriteAllText(file, powerShell);
        return new(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", file, .. arguments]);
    }

    [Fact]
    public async Task AProgramGetsItsArgumentsAsTheyAreAndNothingToRead()
    {
        using var home = new Core.TestHome();
        var heard = new List<string>();
        var (gone, folder) = OperatingSystem.IsWindows() ? ("OS", Environment.SystemDirectory) : ("HOME", "/usr");
        var result = await new ProcessToolRunner().RunAsync(Script(home, "cat; echo \"$1\"; echo \"[$SPARE_A][${HOME-none}]\"; pwd; echo oops >&2; exit 3", """
            $read = [Console]::In.ReadToEnd()
            "$read$($args[0])"
            "[$env:SPARE_A][$(if (Test-Path env:OS) { $env:OS } else { 'none' })]"
            (Get-Location).ProviderPath
            [Console]::Error.WriteLine('oops')
            exit 3
            """, "a b; $(id)") with
        {
            Environment = new Dictionary<string, string?> { ["SPARE_A"] = "yes", [gone] = null }, WorkingDirectory = folder,
        }, heard.Add);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal(["a b; $(id)", "[yes][none]", folder], result.Output, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["oops"], result.Errors);
        Assert.Equal(4, heard.Count);
        Assert.Contains("nothing-here", (await Assert.ThrowsAsync<Failure>(() => new ProcessToolRunner().RunAsync(new("/nothing-here", [])))).Message);
    }

    /// <summary>A program that closes its output a moment before it ends once made the runner wait for ever.</summary>
    [Fact]
    public async Task AToolThatClosesItsOutputAndThenEndsIsNeverWaitedForForEver()
    {
        var runner = new ProcessToolRunner();
        for (var round = 0; round < 200; round++)
        {
            // At once, and with a rest in between, so its output is surely read to the end first.
            var rest = round % 20 == 0 ? "sleep 0.1; " : "";
            // Windows' cmd can't close its output, so there it only ends at once.
            var result = await runner.RunAsync(OperatingSystem.IsWindows() ? new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "echo hello& exit 4"])
                : new("/bin/sh", ["-c", $"echo hello; exec >&- 2>&-; {rest}exit 4"])).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal((4, "hello"), (result.ExitCode, result.Output.Single()));
        }
    }

    [Fact]
    public async Task AToolThatLeavesItsMachineRunningIsNotWaitedForAndACancelledOneIsEnded()
    {
        // The machine keeps the tool's output open, as an emulator started by a script does.
        using var home = new Core.TestHome();
        const string leaves = """
            $info = New-Object Diagnostics.ProcessStartInfo 'powershell.exe', '-NoProfile -Command "Start-Sleep 60"'
            $info.UseShellExecute = $false
            $left = [Diagnostics.Process]::Start($info)
            $left.Id
            if ($args[0] -eq 'wait') { $left.WaitForExit() }
            """;
        var since = Stopwatch.StartNew();
        var result = await new ProcessToolRunner().RunAsync(Script(home, "sleep 60 & echo $!", leaves));
        Assert.True(since.Elapsed < TimeSpan.FromSeconds(40));
        using (var left = Process.GetProcessById(int.Parse(result.Output.Single()))) { Assert.False(left.HasExited); left.Kill(); }

        using var stop = new CancellationTokenSource();
        var number = 0;
        var running = new ProcessToolRunner().RunAsync(Script(home, "sleep 60 & echo $!; wait", leaves, "wait"), line => { number = int.Parse(line); stop.Cancel(); }, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Core.TestHome.Until(() => !new RealAppleHost().ProcessAlive(number, OperatingSystem.IsWindows() ? "powershell" : "sleep"), "what it started is ended too");
    }

    [Fact]
    public async Task ACommandThatTakesTooLongIsEndedButOneThatGoesOnTalkingIsNot()
    {
        using var home = new Core.TestHome();
        var since = Stopwatch.StartNew();
        var said = await Assert.ThrowsAsync<Failure>(() => new ProcessToolRunner().RunAsync(Script(home, "sleep 60", "Start-Sleep 60"), "the-tool", TimeSpan.FromSeconds(2), default));
        Assert.Equal("the-tool didn't answer for 2 seconds, so Sparehost ended that command. Try again.", said.Message);
        Assert.True(since.Elapsed < TimeSpan.FromSeconds(30));

        var talker = new Talker();
        Assert.Equal(0, (await talker.RunAsync(new("x", []), "the-tool", TimeSpan.FromSeconds(1.5), default, untilSilent: true)).ExitCode);
        await Assert.ThrowsAsync<Failure>(() => talker.RunAsync(new("x", []), "the-tool", TimeSpan.FromSeconds(1.5), default));
    }

    /// <summary>Works for three seconds and says something ten times a second.</summary>
    sealed class Talker : IToolRunner
    {
        public async Task<ToolResult> RunAsync(ToolCommand command, Action<string>? line = null, CancellationToken cancel = default)
        {
            for (var since = Stopwatch.StartNew(); since.Elapsed < TimeSpan.FromSeconds(3); await Task.Delay(100, cancel)) line?.Invoke("still at it");
            return new(0, [], []);
        }
    }

    [Fact]
    public async Task AToolsLettersArriveAsTheyAre()
    {
        // It writes the bytes itself, as reims-ctl does: UTF-8, whatever Windows' own encoding is.
        using var home = new Core.TestHome();
        var command = Script(home, "printf '/home/J\\303\\266rg\\n'", "$out = [Console]::OpenStandardOutput(); $out.Write([byte[]](0x2F,0x4A,0xC3,0xB6,0x0A), 0, 5)");
        Assert.EndsWith("J\u00F6" + (OperatingSystem.IsWindows() ? "" : "rg"), (await new ProcessToolRunner().RunAsync(command with { IsUtf8 = true })).Output.Single());
    }

    /// <summary>The Linux tool's socket is in /tmp, where another user of the PC could have put one first.</summary>
    [Fact]
    public async Task ASocketOfAnotherUserIsNotTalkedTo()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        await using var phone = new PretendPhone();
        using var mine = new PhoneService(PhoneLine.Socket(phone.Path));
        Assert.True((await mine.HealthAsync()).IsReady);
        using var other = new PhoneService(PhoneLine.Socket(phone.Path, owner: 4242));   // as if this test's user were someone else
        Assert.Contains("another user of this PC", (await Assert.ThrowsAsync<Failure>(() => other.HealthAsync())).Message);
        Assert.Single(phone.Requests);
    }

    [Fact]
    public void ThisComputersOwnFacts()
    {
        var pc = new RealAppleHost();
        Assert.True(pc.ProcessAlive(Environment.ProcessId, ""));
        Assert.False(pc.ProcessAlive(Environment.ProcessId, "qemu-system"));   // the number alone is never enough
        Assert.Equal("26.04", RealAppleHost.OsReleaseValue("NAME=\"Ubuntu\"\nVERSION_ID=\"26.04\"\nVERSION=\"26.04 LTS\"", "VERSION_ID"));
        Assert.Null(pc.ReadText("/no/such/file"));
        Assert.Empty(pc.Files("/no/such/folder"));
        if (OperatingSystem.IsWindows()) Assert.EndsWith(@"\cmd.exe", pc.FindOnPath("cmd"), StringComparison.OrdinalIgnoreCase);
        else Assert.StartsWith("/", pc.FindOnPath("sh"));
        Assert.Null(pc.FindOnPath("no-such-program"));
    }
}
