namespace Sparehost.Engine.Qemu;

/// <summary>What the machine's microphone hears.</summary>
public enum QemuMicrophone
{
    /// <summary>It has none.</summary>
    Off,
    /// <summary>This computer's.</summary>
    Computer,
    /// <summary>It has one that hears nothing, and this computer's is never touched: for tests (SPAREHOST_MIC_TEST=none).</summary>
    Silence,
}

/// <summary>A line to a helper inside: a virtio-serial port by this name in the machine, a unix socket here.</summary>
public sealed record QemuPort(string Id, string Name, string Socket);

/// <summary>
/// One machine as QEMU's command line, for an arm64 or an x64 computer. Pure: it reads nothing and starts nothing. Files
/// without a folder are in the machine's own folder, where QEMU runs.
/// </summary>
public sealed record QemuCommand
{
    public required bool Arm64 { get; init; }
    public required string Name { get; init; }
    public required int Cpus { get; init; }
    public required int MemoryGiB { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public bool Network { get; init; } = true;
    /// <summary>"kvm" on Linux, "whpx" on Windows; "tcg", no hypervisor at all, only for tests (QemuHost.Accelerator).</summary>
    public string Accelerator { get; init; } = "kvm";

    /// <summary>The firmware's program (Ubuntu's or QEMU's own file, read only) and the machine's own copy of its notes.</summary>
    public required string FirmwareCode { get; init; }
    public required string FirmwareNotes { get; init; }

    public required string Disk { get; init; }
    public string DiskFormat { get; init; } = "qcow2";
    /// <summary>"virtio-blk-pci", or "nvme" for a system without a virtio driver of its own.</summary>
    public string DiskDevice { get; init; } = "virtio-blk-pci";
    /// <summary>
    /// A virtio keyboard and tablet, for a system that has their drivers (Linux). Otherwise USB ones, which every system knows,
    /// but whose queue holds 16 movements and gives one every 8 ms: when the machine is busy for a moment, the rest is lost.
    /// </summary>
    public bool VirtioInput { get; init; }
    /// <summary>A small raw disk with answers for the first start; read only.</summary>
    public string? Seed { get; init; }

    /// <summary>The control socket (QMP) and the screen's (VNC). No screen: null.</summary>
    public required string Control { get; init; }
    public string? Screen { get; init; }
    public IReadOnlyList<QemuPort> Ports { get; init; } = [];
    /// <summary>Its first virtio console (/dev/hvc0) goes into this file. Only for a first start: a system could write to it without end.</summary>
    public string? ProgressLog { get; init; }

    /// <summary>How sound reaches this computer: "pipewire", "pa" or, on Windows, "sdl". Null: the machine has no sound card.</summary>
    public string? Sound { get; init; }
    /// <summary>Only used with the sound on.</summary>
    public QemuMicrophone Microphone { get; init; } = QemuMicrophone.Off;
    /// <summary>Record from this source by name instead of the usual one (tests).</summary>
    public string? MicrophoneSource { get; init; }

    /// <summary>The clock inside shows local time (Windows) and not UTC (Linux).</summary>
    public bool LocalClock { get; init; }
    /// <summary>
    /// This computer is a virtual machine itself. On Arm the processor's part that delivers message interrupts (the ITS)
    /// doesn't work one level further in (seen on Apple's virtualization, 2026-12-29: the machine stops at its first disk),
    /// so the machine gets none and its devices use plain interrupts, which work everywhere and cost a little speed.
    /// </summary>
    public bool Nested { get; init; }
    /// <summary>Added at the end, for what only one system needs.</summary>
    public IReadOnlyList<string> Extra { get; init; } = [];

    /// <summary>The program's name (in Ubuntu's packages qemu-system-arm and qemu-system-x86); on Windows with .exe.</summary>
    public static string Program(bool arm64) => arm64 ? "qemu-system-aarch64" : "qemu-system-x86_64";

    /// <summary>This computer's own processor; with none to lend, the best one QEMU can play.</summary>
    string Processor => Accelerator == "tcg" ? "max" : "host";

    /// <summary>QEMU splits its options at commas; a comma in a value is written twice.</summary>
    public static string Escaped(string text) => text.Replace(",", ",,");

    public IReadOnlyList<string> Arguments()
    {
        List<string> list =
        [
            "-name", Escaped(Name), "-nodefaults", "-no-user-config",
            "-machine", (Arm64, Nested) switch { (true, true) => "virt,its=off", (true, false) => "virt", _ => "q35" }, "-accel", Accelerator, "-cpu", Processor,
            "-smp", $"cpus={Cpus},sockets=1,cores={Cpus},threads=1", "-m", $"{MemoryGiB}G",
            "-rtc", LocalClock ? "base=localtime" : "base=utc",
            "-drive", $"if=pflash,format=raw,readonly=on,file={Escaped(FirmwareCode)}",
            "-drive", $"if=pflash,format=raw,file={Escaped(FirmwareNotes)}",
            // Room the system inside gives back (discard) is given back to this computer's disk too.
            "-drive", $"if=none,id=system,format={DiskFormat},discard=unmap,detect-zeroes=unmap,file={Escaped(Disk)}",
            "-device", $"{DiskDevice},drive=system,serial=sparehost,bootindex=1",
        ];
        if (Seed != null) list.AddRange(["-drive", $"if=none,id=seed,format=raw,readonly=on,file={Escaped(Seed)}", "-device", "virtio-blk-pci,drive=seed"]);
        // x64's firmware and first messages draw on a plain VGA screen; Arm's firmware knows the virtio one.
        list.AddRange(["-device", $"{(Arm64 ? "virtio-gpu-pci" : "virtio-vga")},xres={Width},yres={Height}"]);
        if (VirtioInput) list.AddRange(["-device", "virtio-keyboard-pci", "-device", "virtio-tablet-pci"]);
        // 8 ports: with the usual 4, QEMU puts later devices behind a slow USB 1 hub.
        else list.AddRange(["-device", "qemu-xhci,id=usb,p2=8,p3=8", "-device", "usb-kbd,bus=usb.0", "-device", "usb-tablet,bus=usb.0"]);
        list.AddRange(["-device", "virtio-rng-pci"]);
        if (Network) list.AddRange(["-netdev", "user,id=net", "-device", "virtio-net-pci,netdev=net,romfile="]); else list.AddRange(["-nic", "none"]);
        if (Ports.Count > 0 || ProgressLog != null) list.AddRange(["-device", "virtio-serial-pci,id=lines"]);
        // Before the named ports: a console takes the first place on the bus, which is the one meant for it.
        if (ProgressLog != null) list.AddRange(["-chardev", $"file,id=progress,path={Escaped(ProgressLog)}", "-device", "virtconsole,bus=lines.0,chardev=progress"]);
        foreach (var port in Ports)
            list.AddRange(["-chardev", $"socket,id={port.Id},path={Escaped(port.Socket)},server=on,wait=off",
                           "-device", $"virtserialport,bus=lines.0,chardev={port.Id},name={port.Name},id={port.Id}"]);
        // The sound card is the last of ours, so the network card keeps its place (and its name inside) when a switch changes.
        if (Sound != null) list.AddRange(SoundCard(Sound));
        list.AddRange(
        [
            // Nobody reads the old serial port, but Canonical's kernel command line names it, and some starts wait for one.
            "-chardev", "null,id=serial", "-serial", "chardev:serial",
            "-qmp", $"unix:{Escaped(Control)},server=on,wait=off",
            "-display", "none", "-monitor", "none",
        ]);
        // No wait after each key: by default QEMU rests 10 ms, holds a limited number of movements and silently drops the rest.
        if (Screen != null) list.AddRange(["-vnc", $"unix:{Escaped(Screen)},key-delay-ms=0"]);
        list.AddRange(Extra);
        return list;
    }

    IEnumerable<string> SoundCard(string driver)
    {
        // SDL has no names for its sources: it takes the one chosen in Windows.
        var source = MicrophoneSource != null && Microphone == QemuMicrophone.Computer && driver != PcHost.Sdl ? $",in.name={Escaped(MicrophoneSource)}" : "";
        // Two-way or speaker only: with the microphone off there is nothing inside that could record.
        List<string> list = ["-audiodev", $"{driver},id=sound{source}", "-device", "intel-hda,id=hda",
                             "-device", $"{(Microphone == QemuMicrophone.Computer ? "hda-duplex" : "hda-output")},bus=hda.0,audiodev=sound"];
        if (Microphone == QemuMicrophone.Silence)
            list.AddRange(["-audiodev", "none,id=silence", "-device", "intel-hda,id=mic", "-device", "hda-duplex,bus=mic.0,audiodev=silence"]);
        return list;
    }
}
