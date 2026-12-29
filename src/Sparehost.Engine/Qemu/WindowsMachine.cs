using System.Globalization;
using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// A running Windows 11: QEMU with a security chip and Secure Boot, the line to Sparehost Companion inside, and Sync
/// clipboard's line.
/// </summary>
public class WindowsMachine(Machine machine, HostServices host) : QemuMachine(machine, host)
{
    internal const string Disk = "disk.qcow2", FirmwareNotes = "firmware-vars.fd", Answers = "answers.img";
    /// <summary>There once Sparehost Companion was added: from then on it is waited for, never added again.</summary>
    internal const string CompanionMark = "companion.added";
    /// <summary>There until Windows has taken the added room of its disk for itself (Sparehost Companion asks it to).</summary>
    const string StorageMark = "storage.raised";

    WindowsTpm? tpm;
    WindowsCompanion? companion;
    WindowsClipboard? clipboard;
    Task? adding, updating;
    readonly object gate = new();

    internal enum Part
    {
        /// <summary>Windows Setup from its disc, with the answer disk.</summary>
        Install,
        /// <summary>Windows' first start: the answer disk is still there for its last step.</summary>
        FirstStart,
        Run,
    }

    /// <summary>Its command line. Sound and the microphone are only for Run; <paramref name="disc"/> only for Install.</summary>
    internal static QemuCommand Command(Machine machine, bool arm64, Firmware firmware, string sockets, Part part, bool nested = false,
        string? disc = null, string? sound = null, bool microphone = false, string? microphoneTest = null, bool chip = true) => new()
    {
        Arm64 = arm64, Nested = nested, Name = machine.Name, Cpus = machine.Cpu, MemoryGiB = machine.MemoryGiB,
        Width = machine.Width * (machine.Scale ?? 1), Height = machine.Height * (machine.Scale ?? 1), Network = machine.Network,
        FirmwareCode = firmware.Code, FirmwareNotes = FirmwareNotes, Disk = Disk, Control = Path.Combine(sockets, "control"),
        Screen = Path.Combine(sockets, "screen"),
        // Windows has no virtio drivers of its own: a disk it knows, and a USB keyboard and tablet. Its clock shows local time.
        DiskDevice = "nvme", VirtioInput = false, LocalClock = true,
        // Not in Setup: Windows has no driver for the lines yet.
        Ports = part == Part.Install ? [] :
        [
            new QemuPort(WindowsCompanion.Id, WindowsCompanion.Port, Path.Combine(sockets, WindowsCompanion.Id)),
            new QemuPort(WindowsClipboard.Id, WindowsClipboard.Port, Path.Combine(sockets, WindowsClipboard.Id)),
        ],
        Sound = part == Part.Run ? sound : null,
        Microphone = !microphone ? QemuMicrophone.Off : microphoneTest == "none" ? QemuMicrophone.Silence : QemuMicrophone.Computer,
        MicrophoneSource = microphoneTest is null or "" or "none" ? null : microphoneTest,
        Extra = [.. Security(arm64, chip), .. Media(arm64, part, disc)],
    };

    /// <summary>
    /// What Windows 11 asks of a PC beside the firmware's keys: a security chip, and firmware that nothing inside can rewrite.
    /// Without the chip (<paramref name="chip"/> false: this computer runs Windows, see WindowsHost.HasTpm) neither is there. The words
    /// that tell Windows it is a guest are KVM's; Windows Hypervisor Platform says that by itself.
    /// </summary>
    static IEnumerable<string> Security(bool arm64, bool chip)
    {
        if (!chip) return arm64 ? [] : ["-global", "ICH9-LPC.disable_s3=1", "-global", "ICH9-LPC.disable_s4=1"];
        List<string> list = ["-chardev", $"socket,id=tpm,path={WindowsTpm.Socket}", "-tpmdev", "emulator,id=tpm0,chardev=tpm",
                             "-device", $"{(arm64 ? "tpm-tis-device" : "tpm-crb")},tpmdev=tpm0"];
        if (!arm64)
            list.AddRange(
            [
                // Ubuntu's Secure Boot firmware for x64 keeps its notes behind the processor's own guarded mode (SMM).
                "-machine", "smm=on", "-global", "driver=cfi.pflash01,property=secure,value=on",
                // No sleep that a virtual PC doesn't wake up from.
                "-global", "ICH9-LPC.disable_s3=1", "-global", "ICH9-LPC.disable_s4=1",
                // Windows then knows it is a guest, and waits and reads the time without leaving the processor.
                "-cpu", "host,hv-relaxed,hv-vapic,hv-spinlocks=0x1fff,hv-time",
            ]);
        return list;
    }

    static IEnumerable<string> Media(bool arm64, Part part, string? disc)
    {
        if (part == Part.Run) return [];
        List<string> list = [];
        // Setup has no driver for the virtual screen card yet; on Arm it needs the firmware's plain one beside it.
        if (part == Part.Install && arm64) list.AddRange(["-device", "ramfb"]);
        if (part == Part.Install && disc != null)
            list.AddRange(["-drive", $"if=none,id={DiscId},media=cdrom,format=raw,readonly=on,file={QemuCommand.Escaped(disc)}", "-device", $"usb-storage,bus=usb.0,drive={DiscId},bootindex=0"]);
        // Removable: Windows Setup looks for its answers only on such a disk.
        list.AddRange(["-drive", $"if=none,id=answers,format=raw,file={Answers}", "-device", "usb-storage,bus=usb.0,drive=answers,removable=on,bootindex=2"]);
        return list;
    }
    internal const string DiscId = "disc";

    protected override string CannotType(char character) => "Windows takes only what a US keyboard can type. Nothing was typed.";

    protected override async Task<QemuCommand> PrepareAsync(string sockets, CancellationToken cancel)
    {
        if (!Machine.Installed) throw new Failure($"“{Machine.Name}” isn't finished yet. Make it again to finish it.");
        if (WindowsHost.Problem(Host.Info) is { } problem) throw new Failure(problem);
        var firmware = QemuHost.FindFirmware(Host.Info.IsArm64, secure: true)!;
        var notes = Path.Combine(Directory, FirmwareNotes);
        if (!File.Exists(notes)) UbuntuMachine.CopyNotes(firmware, notes);
        await GrowAsync(cancel);
        var (sound, microphone) = SoundNow();
        if (WindowsHost.HasTpm) tpm = await WindowsTpm.StartAsync(Directory, cancel);
        return Command(Machine, Host.Info.IsArm64, firmware, sockets, Part.Run, QemuHost.IsNested, null, sound,
            microphone, Environment.GetEnvironmentVariable("SPAREHOST_MIC_TEST"), WindowsHost.HasTpm) with { Accelerator = QemuHost.Accelerator };
    }

    protected override void Connect(QemuCommand command)
    {
        string Socket(string id) => command.Ports.First(port => port.Id == id).Socket;
        var line = companion = new WindowsCompanion(Socket(WindowsCompanion.Id));
        line.Came += () => _ = WelcomeAsync(line);
        clipboard = new WindowsClipboard(Socket(WindowsClipboard.Id), Host.Clipboard, Host.Switches.IsOn(Machine, Switches.Clipboard), Log);
    }

    protected override void Disconnect()
    {
        clipboard?.Dispose();
        companion?.Dispose();
        tpm?.Dispose();
        tpm = null;
    }

    protected override void OnEvent(string name, IReadOnlyDictionary<string, string> values)
    {
        if (name != "VSERPORT_CHANGE") return;
        var open = values.GetValueOrDefault("open") == "true";
        switch (values.GetValueOrDefault("id"))
        {
            case WindowsCompanion.Id: companion?.SetOpen(open); break;
            case WindowsClipboard.Id: clipboard?.SetOpen(open); break;
        }
    }

    // MARK: Storage

    /// <summary>More storage (Settings, Storage): the disk gets longer now, and Windows takes the room once its Companion answers.</summary>
    async Task GrowAsync(CancellationToken cancel)
    {
        string disk = Path.Combine(Directory, Disk), mark = Path.Combine(Directory, StorageMark);
        if (QemuImage.VirtualSize(disk) is not { } size || size >= Machine.DiskGiB * QemuImage.GiB) return;
        // Before the disk: a power cut between the two must not leave room that Windows is never told of.
        await File.WriteAllTextAsync(mark, $"{Machine.DiskGiB}\n", cancel);
        try { await QemuImage.GrowAsync(disk, Machine.DiskGiB, cancel); }
        catch { Files.Delete(mark); throw; }
        Log($"storage: raised from {size / QemuImage.GiB} to {Machine.DiskGiB} GB");
    }

    /// <summary>Windows adds the new room to its drive C, while it runs. Tried at every start until it's done.</summary>
    async Task TakeStorageAsync(WindowsCompanion line)
    {
        var mark = Path.Combine(Directory, StorageMark);
        if (!File.Exists(mark) || !int.TryParse((await File.ReadAllTextAsync(mark)).Trim(), out var size)) return;
        var values = await line.AskAsync("storage", patience: TimeSpan.FromSeconds(120));
        if (IsTaken(values, size)) { Files.Delete(mark); Log($"storage: Windows' drive C has {size} GB"); }
        else Log($"storage: Windows hasn't taken it yet: {GuestText.Sentence(values.GetValueOrDefault("steps") ?? "")}");
    }

    /// <summary>Its drive C is the disk without Windows' two small start-up parts.</summary>
    internal static bool IsTaken(IReadOnlyDictionary<string, string> values, int size) =>
        long.TryParse(values.GetValueOrDefault("drive"), CultureInfo.InvariantCulture, out var bytes) && bytes > (size - 1) * QemuImage.GiB;

    // MARK: Sparehost Companion

    /// <summary>It answered for the first time since the machine started, or since it was replaced.</summary>
    async Task WelcomeAsync(WindowsCompanion line)
    {
        try
        {
            Log("companion: running in Windows");
            await File.WriteAllTextAsync(Path.Combine(Directory, CompanionMark), "");
            // The helper inside is the one this machine was made with; a Sparehost with a newer one hands it over.
            var state = await line.AskAsync("state", patience: TimeSpan.FromSeconds(8));
            if (int.TryParse(state.GetValueOrDefault("build"), out var build) && build < WindowsCompanion.Build) await UpdateAsync(line);
            await TakeStorageAsync(line);
        }
        catch (Exception e) when (e is Failure or IOException or UnauthorizedAccessException) { Log("companion: " + e.Message); }
    }

    /// <summary>Sends the newest source; Windows builds it and starts it in place of the old one. Asked twice, it is still one update.</summary>
    Task UpdateAsync(WindowsCompanion line)
    {
        lock (gate) return updating is { IsCompleted: false } now ? now : updating = Work();

        async Task Work()
        {
            await line.AskAsync("update", new Dictionary<string, string> { ["source"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(WindowsCompanionSource.Text)) }, TimeSpan.FromSeconds(60));
            for (var attempt = 0; attempt < 60; attempt++)
            {
                await Task.Delay(500);
                if (!line.IsThere) continue;
                try
                {
                    var now = await line.AskAsync("state", patience: TimeSpan.FromSeconds(8));
                    if (int.TryParse(now.GetValueOrDefault("build"), out var build) && build >= WindowsCompanion.Build) { Log($"companion: updated to build {build}"); return; }
                }
                catch (Failure) { }   // it is being replaced this moment
            }
            throw new Failure("Sparehost Companion in Windows didn't start again. Restart Windows, then try again.");
        }
    }

    /// <summary>Brings it into a Windows that has none. Asked twice, it is still once.</summary>
    Task AddAsync()
    {
        if (companion is not { } line || Qemu is not { } qemu || Screen is not { } screen) throw new Failure("It isn't running.");
        lock (gate)
            return adding is { IsCompleted: false } now ? now
                : adding = new WindowsCompanionSetup(Directory, Host.Store, Host.Info.IsArm64, qemu, screen, line, () => State == RunState.Running, Log).RunAsync();
    }

    public override async Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default)
    {
        switch (name)
        {
            case Switches.Clipboard:
                if (clipboard == null) return false;
                await clipboard.SetOnAsync(on);
                // The Companion shares it: without one, nothing would happen.
                if (on && companion is { IsThere: false } && !File.Exists(Path.Combine(Directory, CompanionMark))) _ = AddQuietlyAsync();
                return true;
            case Switches.Awake:
            case Switches.Passwordless:   // off needs a new password: AskAsync
                await AskAsync(name, new Dictionary<string, string> { ["on"] = on ? "true" : "false" }, cancel);
                return true;
            default: return false;        // sound and microphone are read when it starts
        }
    }

    /// <summary>WindowsCompanionSetup says in the log why it couldn't.</summary>
    async Task AddQuietlyAsync() { try { await AddAsync(); } catch (Exception e) when (e is Failure or IOException) { } }

    /// <summary>
    /// "state"; "passwordless" or "awake" ("on", "password" the one it has now, "newPassword" for passwordless off); "add", which
    /// brings Sparehost Companion in. "companion" with one of these as "verb" is the Mac app's shape. The answer: build, user,
    /// account ("local", "microsoft", "work", "none"), hasPassword, passwordless, awake, and after a change steps ("OK|..." a line).
    /// </summary>
    public override async Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default)
    {
        var values = new Dictionary<string, string>(arguments);
        if (action == "companion") { action = values.GetValueOrDefault("verb") ?? ""; values.Remove("verb"); }
        if (action is not ("state" or "add" or Switches.Passwordless or Switches.Awake)) throw new Failure("Unknown lifecycle action");
        if (companion is not { } line) throw new Failure("It isn't running.");
        if (action == "add") { await AddAsync().WaitAsync(cancel); return new Dictionary<string, string>(); }
        if (values.TryGetValue("on", out var on)) values["on"] = on is "true" or "on" ? "true" : "false";
        var answer = await line.AskAsync(action, values, TimeSpan.FromSeconds(action == "state" ? 8 : 55), cancel);
        if (action != "state") Log($"companion: {action} {(answer.GetValueOrDefault(action) == "true" ? "on" : "off")}");
        return answer;
    }
}
