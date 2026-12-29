using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

public class WindowsMachineTests
{
    static readonly Machine Box = new() { Name = "w", Os = GuestOS.Windows, Cpu = 4, MemoryGiB = 8, DiskGiB = 64, Width = 1440, Height = 900, Scale = 1 };
    static readonly Firmware Arm = LinuxHost.FirmwareFiles(true, secure: true)[0], Intel = LinuxHost.FirmwareFiles(false, secure: true)[0];

    static string[] Line(bool arm64, WindowsMachine.Part part = WindowsMachine.Part.Run, string? disc = null, string? sound = null, bool microphone = false, string? test = null, Machine? machine = null) =>
        [.. WindowsMachine.Command(machine ?? Box, arm64, arm64 ? Arm : Intel, "/s", part, false, disc, sound, microphone, test).Arguments()];

    /// <summary>A socket as this computer writes its path.</summary>
    static string At(string socket) => Path.Combine("/s", socket);
    static readonly string[] Lines =
    [
        "-device", "virtio-serial-pci,id=lines",
        "-chardev", $"socket,id=companion,path={At("companion")},server=on,wait=off", "-device", "virtserialport,bus=lines.0,chardev=companion,name=com.sparehost.0,id=companion",
        "-chardev", $"socket,id=clipboard,path={At("clipboard")},server=on,wait=off", "-device", "virtserialport,bus=lines.0,chardev=clipboard,name=com.sparehost.clipboard,id=clipboard",
    ];
    static readonly string[] Ends = ["-chardev", "null,id=serial", "-serial", "chardev:serial", "-qmp", $"unix:{At("control")},server=on,wait=off", "-display", "none", "-monitor", "none", "-vnc", $"unix:{At("screen")},key-delay-ms=0"];
    static string[] Begins(string machine, string code) =>
    [
        "-name", "w", "-nodefaults", "-no-user-config", "-machine", machine, "-accel", "kvm", "-cpu", "host",
        "-smp", "cpus=4,sockets=1,cores=4,threads=1", "-m", "8G", "-rtc", "base=localtime",
        "-drive", $"if=pflash,format=raw,readonly=on,file={code}", "-drive", "if=pflash,format=raw,file=firmware-vars.fd",
        "-drive", "if=none,id=system,format=qcow2,discard=unmap,detect-zeroes=unmap,file=disk.qcow2", "-device", "nvme,drive=system,serial=sparehost,bootindex=1",
    ];
    static string[] Devices(string card) =>
    [
        "-device", $"{card},xres=1440,yres=900", "-device", "qemu-xhci,id=usb,p2=8,p3=8", "-device", "usb-kbd,bus=usb.0", "-device", "usb-tablet,bus=usb.0",
        "-device", "virtio-rng-pci", "-netdev", "user,id=net", "-device", "virtio-net-pci,netdev=net,romfile=",
    ];
    static readonly string[] ArmEnds = ["-chardev", "socket,id=tpm,path=tpm.sock", "-tpmdev", "emulator,id=tpm0,chardev=tpm", "-device", "tpm-tis-device,tpmdev=tpm0"];
    static readonly string[] IntelEnds =
    [
        "-chardev", "socket,id=tpm,path=tpm.sock", "-tpmdev", "emulator,id=tpm0,chardev=tpm", "-device", "tpm-crb,tpmdev=tpm0",
        "-machine", "smm=on", "-global", "driver=cfi.pflash01,property=secure,value=on", "-global", "ICH9-LPC.disable_s3=1", "-global", "ICH9-LPC.disable_s4=1",
        "-cpu", "host,hv-relaxed,hv-vapic,hv-spinlocks=0x1fff,hv-time",
    ];
    static readonly string[] AnswerDisk = ["-drive", "if=none,id=answers,format=raw,file=answers.img", "-device", "usb-storage,bus=usb.0,drive=answers,removable=on,bootindex=2"];

    [Fact]
    public void TheWholeCommandOnArm() => Assert.Equal(
        [.. Begins("virt", "/usr/share/AAVMF/AAVMF_CODE.ms.fd"), .. Devices("virtio-gpu-pci"), .. Lines, "-audiodev", "pipewire,id=sound", "-device", "intel-hda,id=hda", "-device", "hda-output,bus=hda.0,audiodev=sound", .. Ends, .. ArmEnds],
        Line(true, sound: "pipewire"));

    [Fact]
    public void TheWholeCommandOnIntel() => Assert.Equal(
        [.. Begins("q35", "/usr/share/OVMF/OVMF_CODE_4M.ms.fd"), .. Devices("virtio-vga"), .. Lines, "-audiodev", "pa,id=sound", "-device", "intel-hda,id=hda", "-device", "hda-duplex,bus=hda.0,audiodev=sound", .. Ends, .. IntelEnds],
        Line(false, sound: "pa", microphone: true));

    [Theory, InlineData(true), InlineData(false)]
    public void SetupHasTheDiscAndTheAnswers(bool arm64)
    {
        string[] disc = ["-drive", "if=none,id=disc,media=cdrom,format=raw,readonly=on,file=/a,,b.iso", "-device", "usb-storage,bus=usb.0,drive=disc,bootindex=0"];
        string[] begins = arm64 ? [.. Begins("virt", Arm.Code), .. Devices("virtio-gpu-pci")] : [.. Begins("q35", Intel.Code), .. Devices("virtio-vga")];
        string[] security = arm64 ? ArmEnds : IntelEnds, plain = arm64 ? ["-device", "ramfb"] : [];
        // Neither lines nor sound: Windows Setup has no driver for them, and nobody listens.
        Assert.Equal([.. begins, .. Ends, .. security, .. plain, .. disc, .. AnswerDisk], Line(arm64, WindowsMachine.Part.Install, "/a,b.iso", "pipewire", true));
        Assert.Equal([.. begins, .. Lines, .. Ends, .. security, .. AnswerDisk], Line(arm64, WindowsMachine.Part.FirstStart, "/a,b.iso", "pipewire", true));
    }

    [Theory, InlineData(true), InlineData(false)]
    public void NothingListensOnTheNetwork(bool arm64)
    {
        var offline = Box.Clone();
        offline.Network = false;
        Assert.DoesNotContain(Line(arm64), word => word.Contains("tcp") || word.Contains("hostfwd") || word.Contains("host="));
        Assert.Contains("-nic", Line(arm64, machine: offline));
        Assert.DoesNotContain(Line(arm64, machine: offline), word => word.Contains("virtio-net"));
    }

    [Fact]
    public void TheMicrophoneCanBeTestedWithoutAnyones()
    {
        var silent = string.Join(' ', Line(true, sound: "pipewire", microphone: true, test: "none"));
        Assert.Contains("hda-output,bus=hda.0,audiodev=sound", silent);
        Assert.Contains("none,id=silence", silent);
        Assert.Contains("in.name=test.monitor", string.Join(' ', Line(true, sound: "pipewire", microphone: true, test: "test.monitor")));
        Assert.DoesNotContain("hda", string.Join(' ', Line(true, microphone: true)));
    }

    // MARK: The computer

    [Fact]
    public void WhatIsMissingIsSaidInOneSentence()
    {
        Assert.Equal("Windows machines need swtpm, the security chip Windows 11 asks for. Install it with: sudo apt install swtpm", WindowsHost.Problem(true, false, false, ""));
        Assert.EndsWith("sudo apt install qemu-efi-aarch64", WindowsHost.Problem(true, true, false, ""));
        Assert.EndsWith("sudo apt install ovmf", WindowsHost.Problem(false, true, false, ""));
        Assert.Null(WindowsHost.Problem(true, true, true, "Features\t: fp asimd atomics"));
        Assert.Null(WindowsHost.Problem(false, true, true, "flags\t: fpu sse4_2 popcnt"));
        Assert.Null(WindowsHost.Problem(true, true, true, ""));
        Assert.Equal("This computer's processor is too old for Windows 11.", WindowsHost.Problem(true, true, true, "Features\t: fp asimd"));
        static HostInfo With(int gib) => new(true, true, false, gib * QemuImage.GiB, 8);
        Assert.Equal("Windows 11 needs 4 GB of memory for itself, and this computer has 6 GB in all: too little for both.", WindowsHost.TooLittleMemory(With(6)));
        Assert.Null(WindowsHost.TooLittleMemory(With(7)));
        Assert.Contains("Windows", new WindowsKind().Unavailable(With(16) with { IsLinux = false }));
    }

    [Fact]
    public void ANewMachinesSizes()
    {
        var host = new HostInfo(true, true, false, 32 * QemuImage.GiB, 10);
        var request = new CreateRequest("w", GuestOS.Windows);
        var usual = WindowsKind.Plan(request, host);
        Assert.Equal((4, 8, 64, 1440, 900, true, false, "11"), (usual.Cpu, usual.MemoryGiB, usual.DiskGiB, usual.Width, usual.Height, usual.Network, usual.Installed, usual.OsVersion));
        Assert.Equal(4, WindowsKind.Plan(request, host with { MemoryBytes = 8 * QemuImage.GiB }).MemoryGiB);
        var own = WindowsKind.Plan(request with { Cpus = 2, MemoryGiB = 6, DiskGiB = 100, Offline = true, DisplayName = " Mine " }, host);
        Assert.Equal((2, 6, 100, false, "Mine"), (own.Cpu, own.MemoryGiB, own.DiskGiB, own.Network, own.DisplayName));
        Assert.Equal("--memory must be in 4...32", Assert.Throws<Failure>(() => WindowsKind.Plan(request with { MemoryGiB = 3 }, host)).Message);
        Assert.Equal("--disk must be in 64...2048", Assert.Throws<Failure>(() => WindowsKind.Plan(request with { DiskGiB = 32 }, host)).Message);
    }

    // MARK: Answers

    static WindowsSetup Setup(bool arm64) => new(arm64, 6, "en-GB", "windows11", "WINDOWS11-PC", "India Standard Time");
    static string Words(FatFile file) => Encoding.UTF8.GetString(file.Data);

    [Theory, InlineData(true, "arm64"), InlineData(false, "amd64")]
    public void TheAnswersAreForThisProcessorAndHoldNoNote(bool arm64, string processor)
    {
        var files = Setup(arm64).Files([new("NetKVM/netkvm.inf", "x"u8.ToArray())]);
        string At(string path) => Words(files.Single(file => file.Path == path));
        XNamespace space = "urn:schemas-microsoft-com:unattend";
        foreach (var name in new[] { "autounattend.xml", "sparehost/unattend.xml" })
        {
            var document = XDocument.Parse(At(name));
            Assert.Equal(space + "unattend", document.Root!.Name);
            Assert.All(document.Descendants(space + "component"), one => Assert.Equal(processor, (string)one.Attribute("processorArchitecture")!));
        }
        var first = XDocument.Parse(At("sparehost/unattend.xml"));
        string Said(string name) => first.Descendants(space + name).First().Value;
        Assert.Equal(["specialize", "oobeSystem"], first.Descendants(space + "settings").Select(one => (string)one.Attribute("pass")!));
        Assert.Equal(("WINDOWS11-PC", "India Standard Time", "windows11", "Administrators"), (Said("ComputerName"), Said("TimeZone"), Said("Name"), Said("Group")));
        Assert.Equal(("true", "true"), (Said("HideOnlineAccountScreens"), Said("Enabled")));
        Assert.All(first.Descendants(space + "Password"), one => Assert.Equal("", one.Element(space + "Value")!.Value));
        Assert.Contains("BypassNRO", Said("Path"));
        Assert.Contains("ready.cmd", Said("CommandLine"));
        Assert.Contains("install.cmd", XDocument.Parse(At("autounattend.xml")).Descendants(space + "Path").Single().Value);

        Assert.Contains("dism /Apply-Image /ImageFile:%WIM% /Index:6 /ApplyDir:W:\\ /Compact", At("sparehost/install.cmd"));
        Assert.Contains("for %%w in (C D", At("sparehost/install.cmd"));
        Assert.Contains("dism /Image:W:\\ /Add-Driver /Driver:%D%\\drivers /Recurse", At("sparehost/install.cmd"));
        Assert.Contains("if exist %1\\companion\\setup.cmd call %1\\companion\\setup.cmd %1\r\n", At("sparehost/ready.cmd"));
        Assert.Contains(files, file => file.Path == "drivers/NetKVM/netkvm.inf");
        foreach (var file in files.Where(file => file.Path.EndsWith(".cmd") || file.Path.EndsWith(".txt") || file.Path.EndsWith(".cs")))
        {
            Assert.DoesNotContain("\r\r", Words(file));
            Assert.DoesNotContain("\n", Words(file).Replace("\r\n", ""));
        }
        // Nothing on the disk looks like a note before the scripts ran.
        var image = FatImage.Make(files, WindowsSetup.DiskLabel);
        Assert.Equal(WindowsSetup.Note.None, WindowsSetup.ReadNote(image).Note);
        Assert.Equal(WindowsCompanionDisk.Note.None, WindowsCompanionDisk.ReadNote(image).Note);
    }

    [Fact]
    public void TheNotesAreRead()
    {
        static (WindowsSetup.Note, string) Read(string words) => WindowsSetup.ReadNote([.. new byte[900], .. Encoding.ASCII.GetBytes(words), .. new byte[900]]);
        Assert.Equal((WindowsSetup.Note.Copied, ""), Read("SPAREHOST-COPIED \r\n"));
        Assert.Equal((WindowsSetup.Note.Ready, ""), Read("SPAREHOST-COPIED SPAREHOST-READY"));
        Assert.Equal((WindowsSetup.Note.Failed, "copying Windows"), Read("SPAREHOST-FAILED:copying Windows \r\n"));
        static (WindowsCompanionDisk.Note, string) Added(string words) => WindowsCompanionDisk.ReadNote([.. new byte[900], .. Encoding.ASCII.GetBytes(words), .. new byte[900]]);
        Assert.Equal((WindowsCompanionDisk.Note.Refused, ""), Added("SPAREHOST-COMPANION-ASKING SPAREHOST-COMPANION-REFUSED"));
        Assert.Equal((WindowsCompanionDisk.Note.Running, ""), Added("SPAREHOST-COMPANION-ASKING SPAREHOST-COMPANION-RUNNING"));
        Assert.Equal((WindowsCompanionDisk.Note.Added, ""), Added("SPAREHOST-COMPANION-RUNNING SPAREHOST-COMPANION-ADDED"));
        const string failed = "SPAREHOST-COMPANION-RUNNING SPAREHOST-COMPANION-FAILED:building Sparehost Companion \r\n";
        Assert.Equal((WindowsCompanionDisk.Note.Failed, "building Sparehost Companion"), Added(failed));
        Assert.Equal((WindowsSetup.Note.None, ""), Read(failed));   // a new Windows is ready without it too
    }

    [Fact]
    public void NamesThatWindowsTakes()
    {
        Assert.Equal("windows11", WindowsSetup.AccountFor("Windows 11"));
        Assert.Equal("sparehost", WindowsSetup.AccountFor("विंडोज"));
        Assert.Equal("myguest", WindowsSetup.AccountFor("Guest"));
        Assert.Equal(20, WindowsSetup.AccountFor("A very long name for a machine").Length);
        Assert.Equal("WINDOWS11-PC", WindowsSetup.ComputerNameFor("Windows 11"));
        foreach (var name in new[] { "A very long name for a machine", "x", "विंडोज", "a-b-c-d-e-f-g-h-i", "windows-dev-pc", "my-windows11-pc", "a-pc" })
        {
            Assert.InRange(WindowsSetup.ComputerNameFor(name).Length, 1, 15);
            Assert.NotEqual(WindowsSetup.AccountFor(name), WindowsSetup.ComputerNameFor(name).ToLowerInvariant());
        }
        Assert.Equal("India Standard Time", WindowsSetup.TimeZoneFor("Asia/Kolkata"));
        Assert.Equal("UTC", WindowsSetup.TimeZoneFor("Mars/Base"));
    }

    // MARK: Progress and storage

    [Fact]
    public void TheWordsOfProgressAreTheOnesTheAppReads()
    {
        Assert.Equal("Checking the Windows disc…", Say.Checking("Windows disc"));
        Assert.Equal("Installing Windows: 41%", Say.Installing("Windows", 41));
        Assert.Equal("Downloading Windows: 53% (4.5 / 8.5 GB)", Say.Downloading("Windows", 4_520_900_000, WindowsDownload.TypicalBytes));
        Assert.Equal("Windows is installed.", Say.Installed("Windows"));
    }

    [Fact]
    public void QemusCountOfWhatWasRead()
    {
        using var answer = JsonDocument.Parse("""[{"device":"system","stats":{"rd_bytes":5}},{"device":"disc","stats":{"rd_bytes":31000000}},{"node-name":"x","stats":{"rd_bytes":1}}]""");
        Assert.Equal(31_000_000, WindowsInstall.BytesRead(answer.RootElement, "disc"));
        Assert.Equal(0, WindowsInstall.BytesRead(answer.RootElement, "none"));
    }

    [Fact]
    public void AddedStorageIsTakenOnceDriveCIsAsLong()
    {
        static bool Taken(string? drive) => WindowsMachine.IsTaken(drive == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["drive"] = drive }, 100);
        Assert.True(Taken((100L * QemuImage.GiB - 300_000_000).ToString()));
        Assert.False(Taken((64L * QemuImage.GiB).ToString()));
        Assert.False(Taken(null));
    }
}
