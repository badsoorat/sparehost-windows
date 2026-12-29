using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

/// <summary>A Windows computer as the host. What needs Windows itself says so and does nothing elsewhere.</summary>
public class PcHostTests
{
    static readonly Machine Box = new() { Name = "box", Os = GuestOS.Ubuntu, Cpu = 4, MemoryGiB = 4, DiskGiB = 64, Width = 1440, Height = 900, Scale = 1 };
    static readonly Firmware Files = new(@"C:\Program Files\qemu\share\edk2-x86_64-code.fd", @"C:\Program Files\qemu\share\edk2-i386-vars.fd");

    // MARK: The command line

    [Fact]
    public void AnUbuntuOnAWindowsPC()
    {
        var command = UbuntuMachine.RunCommand(Box, arm64: false, Files, @"C:\s", PcHost.Sdl, microphone: true, microphoneTest: null) with { Accelerator = "whpx" };
        string S(string name) => Path.Combine(@"C:\s", name);
        Assert.Equal(
        [
            "-name", "box", "-nodefaults", "-no-user-config", "-machine", "q35", "-accel", "whpx", "-cpu", "host",
            "-smp", "cpus=4,sockets=1,cores=4,threads=1", "-m", "4G", "-rtc", "base=utc",
            "-drive", $"if=pflash,format=raw,readonly=on,file={Files.Code}", "-drive", "if=pflash,format=raw,file=firmware-vars.fd",
            "-drive", "if=none,id=system,format=qcow2,discard=unmap,detect-zeroes=unmap,file=disk.qcow2", "-device", "virtio-blk-pci,drive=system,serial=sparehost,bootindex=1",
            "-device", "virtio-vga,xres=1440,yres=900", "-device", "virtio-keyboard-pci", "-device", "virtio-tablet-pci", "-device", "virtio-rng-pci",
            "-netdev", "user,id=net", "-device", "virtio-net-pci,netdev=net,romfile=", "-device", "virtio-serial-pci,id=lines",
            "-chardev", $"socket,id=clipboard,path={S("clipboard")},server=on,wait=off", "-device", "virtserialport,bus=lines.0,chardev=clipboard,name=io.sparehost.clipboard,id=clipboard",
            "-chardev", $"socket,id=agent,path={S("agent")},server=on,wait=off", "-device", "virtserialport,bus=lines.0,chardev=agent,name=io.sparehost.agent,id=agent",
            "-audiodev", "sdl,id=sound", "-device", "intel-hda,id=hda", "-device", "hda-duplex,bus=hda.0,audiodev=sound",
            "-chardev", "null,id=serial", "-serial", "chardev:serial", "-qmp", $"unix:{S("control")},server=on,wait=off", "-display", "none", "-monitor", "none",
            "-vnc", $"unix:{S("screen")},key-delay-ms=0",
        ], command.Arguments());
        // Without a hypervisor (tests) there is no processor to lend.
        var slow = (command with { Accelerator = "tcg" }).Arguments().ToList();
        Assert.Equal(("tcg", "max"), (slow[slow.IndexOf("-accel") + 1], slow[slow.IndexOf("-cpu") + 1]));
        // SDL has no names for its sources, so a test's source is left out.
        Assert.Contains("sdl,id=sound", UbuntuMachine.RunCommand(Box, false, Files, "/s", PcHost.Sdl, true, "a-source").Arguments());
    }

    [Theory]
    [InlineData(true, false, true, true, "sdl,id=sound", "hda-output", null)]                                    // sound alone: nothing that could record
    [InlineData(true, true, true, true, "sdl,id=sound", "hda-duplex", null)]
    [InlineData(true, true, true, false, "sdl,id=sound", "hda-output", "microphone: this computer has no microphone, so the machine starts without one")]
    [InlineData(true, false, true, false, "sdl,id=sound", "hda-output", null)]                                   // not asked for, so not missed
    [InlineData(true, false, false, true, null, null, "sound: this computer has no speakers, so the machine starts without sound")]
    [InlineData(true, true, false, true, null, null, "sound: this computer has no speakers, so the machine starts without sound, and its microphone is off because of that")]
    [InlineData(false, true, true, false, null, null, null)]
    public void SoundIsWhatThisComputerHas(bool sound, bool microphone, bool speakers, bool hasMicrophone, string? driver, string? card, string? said)
    {
        var log = new List<string>();
        var (use, record) = QemuHost.SoundFor(sound, microphone, speakers ? PcHost.Sdl : null, hasMicrophone, windows: true, log.Add);
        Assert.Equal(said == null ? [] : [said], log);
        foreach (var arguments in new[] { UbuntuMachine.RunCommand(Box, false, Files, "/s", use, record, null).Arguments(),
                                          WindowsMachine.Command(Box, false, Files, "/s", WindowsMachine.Part.Run, sound: use, microphone: record, chip: false).Arguments() })
        {
            Assert.Equal(driver == null ? [] : [driver], arguments.Where((_, i) => i > 0 && arguments[i - 1] == "-audiodev"));
            Assert.Equal(card == null ? [] : [$"{card},bus=hda.0,audiodev=sound"], arguments.Where(word => word.StartsWith("hda-")));
        }
    }

    [Fact]
    public void LinuxHearsTheSameAsBefore()
    {
        var log = new List<string>();
        Assert.Equal(("pipewire", true), QemuHost.SoundFor(true, true, "pipewire", hasMicrophone: true, windows: false, log.Add));
        Assert.Empty(log);
        Assert.Equal((null, true), QemuHost.SoundFor(true, true, null, hasMicrophone: true, windows: false, log.Add));
        Assert.Equal(["sound: this session has no sound server, so the machine starts without sound"], log);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void AWindowsWithoutASecurityChip(bool arm64)
    {
        var list = WindowsMachine.Command(Box, arm64, Files, "/s", WindowsMachine.Part.Install, disc: "/d.iso", chip: false).Arguments();
        Assert.DoesNotContain(list, word => word.Contains("tpm") || word.Contains("smm") || word.Contains("secure") || word.Contains("hv-"));
        Assert.Single(list, "-cpu");
        Assert.Equal(!arm64, list.Contains("ICH9-LPC.disable_s3=1"));
        Assert.Contains("nvme,drive=system,serial=sparehost,bootindex=1", list);
    }

    // MARK: Windows without a chip

    [Fact]
    public void SetupIsToldNotToAskForWhatIsNotThere()
    {
        XNamespace space = "urn:schemas-microsoft-com:unattend";
        List<(string Order, string Path)> Commands(bool chip)
        {
            var file = new WindowsSetup(false, 6, "en-GB", "w", "W-PC", "UTC", chip).Files([]).Single(one => one.Path == "autounattend.xml");
            return [.. XDocument.Parse(Encoding.UTF8.GetString(file.Data)).Descendants(space + "RunSynchronousCommand").Select(one => (one.Element(space + "Order")!.Value, one.Element(space + "Path")!.Value.Trim()))];
        }
        var with = Assert.Single(Commands(chip: true));
        Assert.Equal("1", with.Order);
        var without = Commands(chip: false);
        Assert.Equal(["1", "2", "3"], without.Select(one => one.Order));
        Assert.Equal(@"reg add HKLM\SYSTEM\Setup\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f", without[0].Path);
        Assert.Equal(@"reg add HKLM\SYSTEM\Setup\LabConfig /v BypassSecureBootCheck /t REG_DWORD /d 1 /f", without[1].Path);
        Assert.Equal(with.Path, without[2].Path);
    }

    [Fact]
    public void ThePersonIsToldBefore()
    {
        Assert.Null(WindowsHost.Notice(hasTpm: true));
        Assert.Contains("no security chip", WindowsHost.Notice(hasTpm: false));
        Assert.Equal(OperatingSystem.IsWindows(), WindowsKind.Notice != null);
    }

    // MARK: Finding QEMU

    [Fact]
    public void TheFirstFolderWithTheProgramWins()
    {
        string[] folders = ["/one", "/two", "/three"];
        string Two = Path.Combine("/two", "qemu-img.exe"), Three = Path.Combine("/three", "qemu-img.exe");
        Assert.Equal(Two, PcHost.Find("qemu-img", folders, file => file == Two || file == Three));
        Assert.Null(PcHost.Find("qemu-img", folders, _ => false));
    }

    [Fact]
    public void FirmwareIsInQemusShareFolder()
    {
        var intel = PcHost.FirmwareFiles(arm64: false, "/q")[0];
        Assert.Equal((Path.Combine("/q", "share", "edk2-x86_64-code.fd"), Path.Combine("/q", "share", "edk2-i386-vars.fd")), (intel.Code, intel.Notes));
        Assert.Null(PcHost.FirmwareFiles(arm64: false, "/q")[1].Notes);   // QEMU 11.2 comes without them
        var blank = BlankNotes.ForX64();
        Assert.Equal((540672, 3653632), (blank.Length, BlankNotes.CodeSize));
        // The volume's header adds up to nothing, as the firmware checks.
        Assert.Equal(0, Enumerable.Range(0, 0x48 / 2).Sum(i => BitConverter.ToUInt16(blank, i * 2)) & 0xFFFF);
        Assert.Equal(["edk2-aarch64-vars.fd", "edk2-arm-vars.fd"], PcHost.FirmwareFiles(true, "/q").Select(one => Path.GetFileName(one.Notes)));
    }

    [Theory]
    [InlineData(@"file=C:\Program Files\qemu\share\code.fd", @"file=C:\Program Files\qemu\share\code.fd")]
    [InlineData(@"unix:C:\Users\Zoë\App\Sparehost\run\1-a\control,server=on", @"unix:..\..\run\1-a\control,server=on")]
    [InlineData(@"file=C:\Users\Zoë\Downloads\a,,b.iso", @"file=..\..\..\..\Downloads\a,,b.iso")]
    [InlineData(@"C:\Users\Zoë\App\Sparehost\machines\m\disk.qcow2", "disk.qcow2")]
    public void QemuNeedsNoPersonsName(string word, string plain) =>
        Assert.Equal(plain, PcHost.Plain(word, @"C:\Users\Zoë\App\Sparehost\machines\m"));

    [Theory]
    [InlineData(@"file=D:\Zoë.iso")]                       // another drive
    [InlineData(@"file=C:\Users\Zoë\Downloads\é.iso")]    // the rest has one too
    [InlineData(@"if=none,file=D:\Фильмы 電影\w.iso")]
    public void WhatQemuCantOpenNeverReachesIt(string word) =>
        Assert.Contains("plain letters", Assert.Throws<Failure>(() => PcHost.Plain(word, @"C:\Users\Zoë\App\Sparehost\machines\m")).Message);

    [Fact]
    public void AFileQemuCantOpenIsRefusedBefore()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("sparehost-").FullName;
        try
        {
            var machine = Path.Combine(root, "home", "machines", "w");
            string plain = Path.Combine(root, "a.iso"), foreign = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Фильмы 電影")).FullName, "диск 電.iso");
            File.WriteAllText(foreign, "x");
            Assert.Equal(plain, PcHost.ForQemu(plain, machine));
            // By its short name where the drive keeps one, else a sentence.
            try
            {
                var name = PcHost.ForQemu(foreign, machine);
                Assert.True(System.Text.Ascii.IsValid(name));
                Assert.Equal("x", File.ReadAllText(name));
            }
            catch (Failure e) { Assert.Contains("plain letters", e.Message); }
            // No file, so no short name anywhere.
            Assert.Contains("plain letters", Refusal(@"D:\Фильмы 電影\w.iso", machine));
        }
        finally { Sparehost.Engine.Files.DeleteFolder(root); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static string Refusal(string file, string machine)
    {
        try { return "It took " + PcHost.ForQemu(file, machine); }
        catch (Failure e) { return e.Message; }
    }

    // MARK: Ending at once

    static async Task<string> StartOf(Func<string, System.Diagnostics.Process> start)
    {
        var root = Directory.CreateTempSubdirectory("sparehost-").FullName;
        var sockets = Directory.CreateDirectory(Path.Combine(root, "s")).FullName;
        try
        {
            var failure = await Assert.ThrowsAsync<Failure>(() => QemuProcess.StartAsync(() => start(root), Path.Combine(sockets, "control"), root, sockets));
            for (var i = 0; i < 100 && Directory.Exists(sockets); i++) await Task.Delay(50);   // it goes a moment later
            Assert.False(Directory.Exists(sockets));
            return failure.Message;
        }
        finally { Sparehost.Engine.Files.DeleteFolder(root); }
    }

    [Fact]
    public async Task AQemuThatEndsAtOnceSaysWhy()
    {
        for (var i = 0; i < 10; i++)
            Assert.Equal("The virtual machine didn't start: WHPX: No accelerator found failed to initialize whpx", await StartOf(folder =>
            {
                if (OperatingSystem.IsWindows())
                    return PcProcess.Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", @"echo WHPX: No accelerator found& echo C:\q\qemu-system-x86_64.exe: failed to initialize whpx& exit 1"], folder, Path.Combine(folder, QemuProcess.Log));
                return Process.Start(LinuxHost.Launch("/bin/sh", ["-c", "echo WHPX: No accelerator found; echo qemu-system-x86_64: failed to initialize whpx; exit 1"], folder, QemuProcess.Log))!;
            }));
        Assert.Equal("The virtual machine didn't start.", await StartOf(folder => OperatingSystem.IsWindows()
            ? PcProcess.Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "exit 0"], folder, Path.Combine(folder, QemuProcess.Log))
            : Process.Start(LinuxHost.Launch("/bin/true", [], folder, QemuProcess.Log))!));
    }

    [Fact]
    public void ALogStillOpenForWritingIsRead()
    {
        var folder = Directory.CreateTempSubdirectory("sparehost-").FullName;
        try
        {
            var log = Path.Combine(folder, QemuProcess.Log);
            using (var writer = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                writer.Write("one\r\n\r\ntwo\r\nthree\r\n"u8);
                writer.Flush();
                Assert.Equal("two three", QemuProcess.LastLines(log, 2));
                Assert.Equal("three", QemuProcess.LastLine(log));
            }
            Assert.Null(QemuProcess.LastLine(Path.Combine(folder, "none.log")));
        }
        finally { Sparehost.Engine.Files.DeleteFolder(folder); }
    }

    [Fact]
    public async Task WhateverGoesWrongAsItStartsIsAFailure()
    {
        // Unhandled on QEMU's own thread, each of these would end this test run.
        Assert.Equal("The virtual machine didn't start: gone", await StartOf(_ => throw new ArgumentException("gone")));
        Assert.Equal("The virtual machine didn't start: not here", await StartOf(_ => throw new PlatformNotSupportedException("not here")));
        Assert.Equal("Move it.", await StartOf(_ => throw new Failure("Move it.")));
    }

    // MARK: What is missing

    [Fact]
    public void WhatIsMissingIsSaidInOneSentence()
    {
        Assert.Null(PcHost.Problem("Ubuntu", true, true, null));
        Assert.Equal("Ubuntu machines need QEMU, which isn't on this computer yet.", PcHost.Problem("Ubuntu", false, false, "x"));
        Assert.Contains("firmware files", PcHost.Problem("Ubuntu", true, false, "x"));
        Assert.Equal("x", PcHost.Problem("Ubuntu", true, true, "x"));
        Assert.Null(PcHost.HypervisorProblem(PcHost.Hypervisor.Ready, isVirtual: true, false));
        foreach (var state in new[] { PcHost.Hypervisor.FeatureOff, PcHost.Hypervisor.RestartDue })
            Assert.Contains("a virtual machine itself, and may not be able to run others", PcHost.HypervisorProblem(state, isVirtual: true, false));
        Assert.Contains("the computer it runs on has to allow that", PcHost.HypervisorProblem(PcHost.Hypervisor.NotRunning, isVirtual: true, false));
        Assert.Contains("“Windows Hypervisor Platform” is off", PcHost.HypervisorProblem(PcHost.Hypervisor.FeatureOff, false, true));
        Assert.Contains("firmware settings", PcHost.HypervisorProblem(PcHost.Hypervisor.NotRunning, false, firmwareAllows: false));
        Assert.Contains("after a restart", PcHost.HypervisorProblem(PcHost.Hypervisor.RestartDue, false, true));
        Assert.Contains("hypervisorlaunchtype auto", PcHost.HypervisorProblem(PcHost.Hypervisor.NotRunning, false, firmwareAllows: true));
        Assert.True(PcHost.IsNewEnough(false, 19041, 0));
        Assert.False(PcHost.IsNewEnough(false, 18363, 9999));
        Assert.True(PcHost.IsNewEnough(true, 26100, 4061));
        Assert.False(PcHost.IsNewEnough(true, 26100, 1742));
        Assert.True(PcHost.IsNewEnough(true, 26200, 0));
        Assert.True(PcHost.LooksVirtual("QEMU", "QEMU Virtual Machine"));
        Assert.True(PcHost.LooksVirtual("Microsoft Corporation", "Virtual Machine"));
        Assert.False(PcHost.LooksVirtual("Micro-Star International Co., Ltd.", "MS-7E12"));
        Assert.False(PcHost.LooksVirtual("Microsoft Corporation", "Surface Laptop 5"));
    }

    static IReadOnlyList<HostFinding> Check(PcHost.Hypervisor state, bool arm64 = false, bool isVirtual = false, bool allows = true, string? qemu = @"C:\Program Files\qemu") =>
        HostCheck.Findings(arm64, state, isVirtual, allows, qemu, hasFirmware: true, @"C:\Windows\System32");

    [Fact]
    public void AReadyPCHasNothingToFix()
    {
        var all = Check(PcHost.Hypervisor.Ready);
        Assert.Equal(["virtualization", "hypervisor", "qemu"], all.Select(one => one.Id));
        Assert.All(all, one => { Assert.True(one.Ok); Assert.Null(one.Fix); Assert.Null(one.FixLabel); });
    }

    [Fact]
    public void WhatSparehostCanFixItOffers()
    {
        var fresh = Check(PcHost.Hypervisor.FeatureOff, qemu: null);
        var feature = fresh.Single(one => one.Id == "hypervisor");
        Assert.False(feature.Ok);
        Assert.EndsWith("dism.exe", feature.Fix!.Program);
        Assert.Equal("/Online /Enable-Feature /FeatureName:HypervisorPlatform /All /NoRestart", feature.Fix.Arguments);
        Assert.True(feature.Fix is { NeedsAdmin: true, NeedsRestart: true });
        Assert.Equal(new HostFix("winget", "install --id SoftwareFreedomConservancy.QEMU --exact --source winget --silent --disable-interactivity", false, false), fresh.Single(one => one.Id == "qemu").Fix);
        // Only a person can change the firmware's settings.
        var off = Check(PcHost.Hypervisor.NotRunning, allows: false).Single(one => one.Id == "virtualization");
        Assert.False(off.Ok);
        Assert.Null(off.Fix);
    }

    [Theory]
    [InlineData(PcHost.Hypervisor.Ready), InlineData(PcHost.Hypervisor.FeatureOff), InlineData(PcHost.Hypervisor.RestartDue)]
    [InlineData(PcHost.Hypervisor.NotRunning), InlineData(PcHost.Hypervisor.OldWindows)]
    internal void AnArmComputerHearsNothingOfIntel(PcHost.Hypervisor state)
    {
        // What the x64 questions answer there is no news about it.
        var words = Check(state, arm64: true, allows: false).SelectMany(one => new[] { one.Title, one.Detail })
            .Append(PcHost.HypervisorProblem(state, false, firmwareAllows: true) ?? "").ToList();
        Assert.DoesNotContain(words, one => one.Contains("Intel") || one.Contains("AMD") || one.Contains("SVM") || one.Contains("firmware"));
        Assert.Equal(state == PcHost.Hypervisor.Ready, Check(state, arm64: true, allows: false).Any(one => one.Id == "virtualization"));
        if (state == PcHost.Hypervisor.FeatureOff) Assert.NotNull(Check(state, arm64: true, allows: false).Single(one => one.Id == "hypervisor").Fix);
    }

    [Fact]
    public void ARestartIsAdvisedOnlyWhenItHelps()
    {
        string Said(PcHost.Hypervisor state, bool allows = true) => Check(state, allows: allows).Single(one => one.Id == "hypervisor").Detail;
        Assert.Contains("starts when you restart", Said(PcHost.Hypervisor.RestartDue));
        Assert.Contains("bcdedit /set hypervisorlaunchtype auto", Said(PcHost.Hypervisor.NotRunning));
        Assert.Equal("It is turned on, but can't start while virtualization is off.", Said(PcHost.Hypervisor.NotRunning, allows: false));
    }

    [Fact]
    public void AVirtualMachineIsToldTheTruth()
    {
        // Off: nobody knows yet, and the same fix as on a real PC tells.
        foreach (var arm64 in new[] { true, false })
        {
            var off = Check(PcHost.Hypervisor.FeatureOff, arm64, isVirtual: true, allows: false);
            Assert.DoesNotContain(off, one => one.Id == "virtualization");
            var feature = off.Single(one => one.Id == "hypervisor");
            Assert.Contains("is a virtual machine, and may not be able to", feature.Detail);
            Assert.Equal(Check(PcHost.Hypervisor.FeatureOff).Single(one => one.Id == "hypervisor").Fix, feature.Fix);
            Assert.Contains("may not be able to", Check(PcHost.Hypervisor.RestartDue, arm64, isVirtual: true).Single(one => one.Id == "hypervisor").Detail);
        }
        // On, restarted, and still nothing: now it is known, and no switch in here helps.
        var on = Check(PcHost.Hypervisor.NotRunning, arm64: true, isVirtual: true);
        Assert.Equal([("virtualization", false), ("qemu", true), ("android", false)], on.Select(one => (one.Id, one.Ok)));
        Assert.DoesNotContain(on, one => one.Fix != null);
        // One that is lent the processor is a computer like any other.
        Assert.All(Check(PcHost.Hypervisor.Ready, isVirtual: true), one => Assert.True(one.Ok));
        // A real PC hears nothing of this.
        foreach (var state in Enum.GetValues<PcHost.Hypervisor>())
            Assert.DoesNotContain(Check(state), one => (one.Title + one.Detail).Contains("is a virtual machine"));
    }

    [Fact]
    public void ThisComputerCanBeAsked()
    {
        var all = HostCheck.Run();
        Assert.Equal(OperatingSystem.IsWindows(), all.Count > 0);
        Assert.All(all, one => { Assert.NotEmpty(one.Title); Assert.EndsWith(".", one.Detail); Assert.Equal(one.Fix == null, one.FixLabel == null); });
    }

    // MARK: On Windows itself

    [Theory]
    [InlineData("a", "a")]
    [InlineData("", "\"\"")]
    [InlineData("a b", "\"a b\"")]
    [InlineData(@"C:\a b\", @"""C:\a b\\""")]
    [InlineData(@"C:\a\", @"C:\a\")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"a\""b", @"""a\\\""b""")]
    public void WordsKeepTheirShape(string word, string written)
    {
        if (OperatingSystem.IsWindows()) Assert.Equal("p " + written, PcProcess.CommandLine("p", [word]));
    }

    [Fact]
    public void AProgramsWordsGoIntoItsLog()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("sparehost test ").FullName;
        try
        {
            var log = Path.Combine(folder, "words.log");
            var shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            using (var process = PcProcess.Start(shell, ["/c", "echo %SPAREHOST_WORD%& echo bad 1>&2& cd& exit 3"], folder, log, new Dictionary<string, string> { ["SPAREHOST_WORD"] = "good" }))
            {
                process.WaitForExit();
                Assert.Equal(3, process.ExitCode);
            }
            Assert.Equal(["good", "bad", folder], File.ReadAllLines(log).Select(line => line.Trim()));
            try { PcProcess.Start(Path.Combine(folder, "none.exe"), [], folder, null).Dispose(); Assert.Fail("It started."); }
            catch (System.ComponentModel.Win32Exception) { }
        }
        finally { Sparehost.Engine.Files.DeleteFolder(folder); }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task SocketsAreInAFolderOfThisPersonsAlone(bool isLong)
    {
        if (!OperatingSystem.IsWindows()) return;
        var own = Directory.CreateTempSubdirectory("sh-").FullName;
        try
        {
            string data = Path.Combine(own, isLong ? new string('d', 100) : "data"), temporary = Path.Combine(own, "t");
            var folder = PcHost.NewSocketFolder(data, temporary);
            // In the data folder it works for; in the temporary one only when a socket's path there would be too long.
            Assert.Equal(isLong ? Path.Combine(temporary, "sparehost") : Path.Combine(data, "run"), Path.GetDirectoryName(folder));
            Assert.Equal(!isLong, Directory.Exists(data));
            var rules = new DirectoryInfo(folder).GetAccessControl();
            Assert.True(rules.AreAccessRulesProtected);
            Assert.Equal(2, rules.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count);
            var path = Path.Combine(folder, "clipboard");
            Assert.True(UnixSocket.Fits(path));
            using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            listener.Listen();
            using var line = await UnixSocket.ConnectAsync(path);
            Assert.NotNull(line);
        }
        finally { Sparehost.Engine.Files.DeleteFolder(own); }
    }

    [Theory]
    [InlineData("India Standard Time", "Asia/Calcutta", "Asia/Kolkata")]
    [InlineData("Pacific Standard Time_dstoff", "America/Los_Angeles", "America/Los_Angeles")]
    [InlineData("No Such Time", "Etc/UTC", "Etc/UTC")]
    [InlineData("Europe/Paris", "Europe/Paris", "Europe/Paris")]
    public void WindowsTimeZonesHaveLinuxNames(string windows, string name, string newer)
    {
        if (OperatingSystem.IsWindows()) Assert.Contains(PcHost.LinuxTimeZone(windows), new[] { name, newer });
    }

    [Fact]
    public void ADiskOfNothingTakesNoSpace()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Path.GetTempFileName();
        try
        {
            using (var stream = File.Create(file)) { PcProcess.MakeSparse(stream.SafeFileHandle); stream.SetLength(4L << 30); }
            Assert.Equal(4L << 30, new FileInfo(file).Length);
            Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.SparseFile));
        }
        finally { File.Delete(file); }
    }
}
