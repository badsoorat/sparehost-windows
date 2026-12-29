using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

public class QemuCommandTests
{
    static readonly Machine Box = new() { Name = "box", Os = GuestOS.Ubuntu, Cpu = 4, MemoryGiB = 3, DiskGiB = 64, Width = 1440, Height = 900, Scale = 1 };

    const string Sockets = "/run/user/1000/sparehost/1-abc";
    /// <summary>A socket as this computer writes its path.</summary>
    static string At(string socket) => Path.Combine(Sockets, socket);

    static List<string> Run(bool arm64, string? sound = "pipewire", bool microphone = true, string? test = null, Machine? machine = null) =>
        [.. UbuntuMachine.RunCommand(machine ?? Box, arm64, LinuxHost.FirmwareFiles(arm64, secure: false)[0], Sockets, sound, microphone, test).Arguments()];

    static string After(List<string> list, string option) => list[list.IndexOf(option) + 1];

    [Fact]
    public void ArmAndIntelComputersEachRunTheirOwnKind()
    {
        var arm = Run(arm64: true);
        Assert.Equal("qemu-system-aarch64", QemuCommand.Program(arm64: true));
        Assert.Equal("virt", After(arm, "-machine"));
        Assert.Contains("if=pflash,format=raw,readonly=on,file=/usr/share/AAVMF/AAVMF_CODE.no-secboot.fd", arm);
        Assert.Contains("virtio-gpu-pci,xres=1440,yres=900", arm);

        var intel = Run(arm64: false);
        Assert.Equal("qemu-system-x86_64", QemuCommand.Program(arm64: false));
        Assert.Equal("q35", After(intel, "-machine"));
        Assert.Contains("if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd", intel);
        Assert.Contains("virtio-vga,xres=1440,yres=900", intel);

        foreach (var list in new[] { arm, intel })
        {
            Assert.Equal("kvm", After(list, "-accel"));
            Assert.Equal("host", After(list, "-cpu"));
            Assert.Equal("3G", After(list, "-m"));
            Assert.Equal("cpus=4,sockets=1,cores=4,threads=1", After(list, "-smp"));
            Assert.Contains("if=pflash,format=raw,file=firmware-vars.fd", list);
            Assert.Contains("if=none,id=system,format=qcow2,discard=unmap,detect-zeroes=unmap,file=disk.qcow2", list);
        }
        // Nothing else differs between the two.
        Assert.Equal(arm.Count, intel.Count);
        Assert.Equal(3, arm.Zip(intel).Count(pair => pair.First != pair.Second));
    }

    [Theory, InlineData(true), InlineData(false)]
    public void NothingListensOnTheNetworkAndNoWindowOpens(bool arm64)
    {
        var list = Run(arm64);
        Assert.Equal($"unix:{At("screen")},key-delay-ms=0", After(list, "-vnc"));
        Assert.Equal($"unix:{At("control")},server=on,wait=off", After(list, "-qmp"));
        Assert.Equal("none", After(list, "-display"));
        Assert.Equal("none", After(list, "-monitor"));
        Assert.Contains("-nodefaults", list);
        Assert.DoesNotContain(list, word => word.Contains("tcp") || word.Contains("hostfwd") || word.Contains("host="));
    }

    [Fact]
    public void TheHelpersHaveALineEach()
    {
        var list = Run(true);
        Assert.Contains($"socket,id=clipboard,path={At("clipboard")},server=on,wait=off", list);
        Assert.Contains("virtserialport,bus=lines.0,chardev=clipboard,name=io.sparehost.clipboard,id=clipboard", list);
        Assert.Contains($"socket,id=agent,path={At("agent")},server=on,wait=off", list);
        Assert.Contains("virtserialport,bus=lines.0,chardev=agent,name=io.sparehost.agent,id=agent", list);
        Assert.True(list.IndexOf("virtio-serial-pci,id=lines") < list.IndexOf("virtserialport,bus=lines.0,chardev=agent,name=io.sparehost.agent,id=agent"));
    }

    [Fact]
    public void NetworkCanBeOff()
    {
        Assert.Contains("user,id=net", Run(true));
        var machine = Box.Clone();
        machine.Network = false;
        var list = Run(true, machine: machine);
        Assert.Equal("none", After(list, "-nic"));
        Assert.DoesNotContain(list, word => word.Contains("net,"));
    }

    [Fact]
    public void SoundAndMicrophoneFollowTheirSwitches()
    {
        var both = Run(true);
        Assert.Equal("pipewire,id=sound", After(both, "-audiodev"));
        Assert.Contains("hda-duplex,bus=hda.0,audiodev=sound", both);

        var speaker = Run(true, microphone: false);
        Assert.Contains("hda-output,bus=hda.0,audiodev=sound", speaker);
        Assert.DoesNotContain(speaker, word => word.Contains("duplex") || word.Contains("micro"));

        Assert.DoesNotContain("-audiodev", Run(true, sound: null));

        // A test's microphone never touches the computer's.
        var silent = Run(true, test: "none");
        Assert.Contains("hda-output,bus=hda.0,audiodev=sound", silent);
        Assert.Contains("hda-duplex,bus=mic.0,audiodev=silence", silent);
        Assert.Contains("none,id=silence", silent);
        Assert.Equal("pipewire,id=sound,in.name=test-source", After(Run(true, test: "test-source"), "-audiodev"));
    }

    [Fact]
    public void TheFirstStartHasItsAnswersAndNoScreen()
    {
        var command = UbuntuMachine.Command(Box, true, new Firmware("/f/code", "/f/vars"), "/s") with { Seed = "seed.img", ProgressLog = "serial.log" };
        var list = command.Arguments().ToList();
        Assert.Contains("if=none,id=seed,format=raw,readonly=on,file=seed.img", list);
        Assert.Contains("file,id=progress,path=serial.log", list);
        Assert.Contains("virtconsole,bus=lines.0,chardev=progress", list);
        Assert.DoesNotContain("-vnc", list);
        Assert.DoesNotContain("-audiodev", list);
        Assert.Contains("virtio-keyboard-pci", list);
        Assert.Contains("usb-kbd,bus=usb.0", (command with { VirtioInput = false }).Arguments());
        // The network card sits where it will sit later.
        Assert.DoesNotContain(Run(true), word => word.Contains("seed") || word.Contains("serial.log"));
    }

    [Fact]
    public void OneLevelInArmGoesWithoutMessageInterrupts()
    {
        var command = UbuntuMachine.Command(Box, true, new Firmware("/f/code", "/f/vars"), "/s", nested: true);
        Assert.Contains("virt,its=off", command.Arguments());
        Assert.Contains("q35", (command with { Arm64 = false }).Arguments());
    }

    [Fact]
    public void ACommaInAPathIsWrittenTwice()
    {
        var command = UbuntuMachine.Command(Box, true, new Firmware("/a,b/code", "/f/vars"), "/x,y") with { Extra = ["-snapshot"] };
        var list = command.Arguments();
        Assert.Contains("if=pflash,format=raw,readonly=on,file=/a,,b/code", list);
        Assert.Contains($"unix:{Path.Combine("/x,,y", "control")},server=on,wait=off", list);
        Assert.Equal("-snapshot", list[^1]);
    }

    [Fact]
    public void WhatIsMissingIsSaidInOneSentence()
    {
        Assert.Null(LinuxHost.KvmProblem(isThere: true, mayUse: true));
        Assert.Contains("virtualization", LinuxHost.KvmProblem(false, false));
        Assert.Contains("usermod -aG kvm", LinuxHost.KvmProblem(true, false));
        Assert.Equal(["qemu-system-arm", "qemu-system-gui", "qemu-utils", "qemu-efi-aarch64"], LinuxHost.Packages(true));
        Assert.Equal(["qemu-system-x86", "qemu-system-gui", "qemu-utils", "ovmf"], LinuxHost.Packages(false));
        Assert.NotNull(LinuxHost.Problem("Ubuntu", new HostInfo(true, false, true, 8L << 30, 4)));
        Assert.EndsWith("OVMF_CODE_4M.ms.fd", LinuxHost.FirmwareFiles(false, secure: true)[0].Code);
        Assert.EndsWith("AAVMF_VARS.ms.fd", LinuxHost.FirmwareFiles(true, secure: true)[0].Notes);
    }

    [Fact]
    public void SocketPathsAreCountedInBytes()
    {
        Assert.True(UnixSocket.Fits("/" + new string('a', 106)));
        Assert.False(UnixSocket.Fits("/" + new string('a', 107)));
        Assert.False(UnixSocket.Fits("/" + new string('é', 54)));
    }

    [Fact]
    public void QemusLastWordsAreTheReason()
    {
        var log = Path.GetTempFileName();
        File.WriteAllText(log, "something\nqemu-system-aarch64: -vnc unix:/x: Failed to bind socket: No such file\n\n");
        Assert.Equal("-vnc unix:/x: Failed to bind socket: No such file", QemuProcess.LastLine(log));
        File.WriteAllText(log, "C:\\Program Files\\qemu\\qemu-system-x86_64.exe: -accel whpx: no accelerator\r\n");
        Assert.Equal("-accel whpx: no accelerator", QemuProcess.LastLine(log));
        File.WriteAllText(log, "");
        Assert.Null(QemuProcess.LastLine(log));
        File.Delete(log);
        Assert.Null(QemuProcess.LastLine(log));
    }

    [Fact]
    public void ADisksSizeIsReadFromItsFirstBytes()
    {
        var file = Path.GetTempFileName();
        var head = new byte[104];
        ((ReadOnlySpan<byte>)[(byte)'Q', (byte)'F', (byte)'I', 0xFB, 0, 0, 0, 3]).CopyTo(head);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(head.AsSpan(24), 64 * QemuImage.GiB);
        File.WriteAllBytes(file, head);
        Assert.Equal(64 * QemuImage.GiB, QemuImage.VirtualSize(file));
        File.WriteAllBytes(file, new byte[104]);
        Assert.Null(QemuImage.VirtualSize(file));
        File.Delete(file);
    }

    [Fact]
    public void ControlMessagesAreRead()
    {
        Assert.IsType<QmpMessage.Greeting>(QmpMessage.Parse("""{"QMP": {"version": {}, "capabilities": ["oob"]}}"""));
        Assert.Equal(7, Assert.IsType<QmpMessage.Reply>(QmpMessage.Parse("""{"return": {}, "id": 7}""")).Id);
        var refusal = Assert.IsType<QmpMessage.Refusal>(QmpMessage.Parse("""{"id": 8, "error": {"class": "CommandNotFound", "desc": "The command x has not been found"}}"""));
        Assert.Equal((8, "The command x has not been found"), (refusal.Id, refusal.Message));
        var port = Assert.IsType<QmpMessage.Event>(QmpMessage.Parse("""{"timestamp": {"seconds": 1}, "event": "VSERPORT_CHANGE", "data": {"open": true, "id": "agent"}}"""));
        Assert.Equal(("VSERPORT_CHANGE", "true", "agent"), (port.Name, port.Values["open"], port.Values["id"]));
        Assert.Empty(Assert.IsType<QmpMessage.Event>(QmpMessage.Parse("""{"event": "RESET"}""")).Values);
        foreach (var bad in new[] { "", "x", "[1]", "{}", "3" }) Assert.Null(QmpMessage.Parse(bad));
        Assert.Equal("{\"execute\":\"quit\",\"id\":3}\n", QmpMessage.Command("quit", null, 3));
    }
}
