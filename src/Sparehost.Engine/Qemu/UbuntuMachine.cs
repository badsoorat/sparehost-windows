namespace Sparehost.Engine.Qemu;

/// <summary>A running Ubuntu: QEMU, Sync clipboard's line and the line to Sparehost's helper inside.</summary>
public sealed class UbuntuMachine(Machine machine, HostServices host) : QemuMachine(machine, host)
{
    public const string Disk = "disk.qcow2", FirmwareNotes = "firmware-vars.fd", Seed = "seed.img", SerialLog = "serial.log";
    public const string ClipboardPort = "io.sparehost.clipboard", AgentPort = "io.sparehost.agent";
    const string ClipboardId = "clipboard", AgentId = "agent";

    GuestClipboard? clipboard;
    GuestAgent? agent;

    /// <summary>The parts of the command line that its first start and every later one share.</summary>
    internal static QemuCommand Command(Machine machine, bool arm64, Firmware firmware, string sockets, bool nested = false) => new()
    {
        Arm64 = arm64, VirtioInput = true, Nested = nested, Name = machine.Name, Cpus = machine.Cpu, MemoryGiB = machine.MemoryGiB,
        Width = machine.Width * (machine.Scale ?? 1), Height = machine.Height * (machine.Scale ?? 1), Network = machine.Network,
        FirmwareCode = firmware.Code, FirmwareNotes = FirmwareNotes, Disk = Disk, Control = Path.Combine(sockets, "control"),
    };

    /// <summary>Its whole command line when it runs.</summary>
    internal static QemuCommand RunCommand(Machine machine, bool arm64, Firmware firmware, string sockets, string? sound, bool microphone, string? microphoneTest, bool nested = false) =>
        Command(machine, arm64, firmware, sockets, nested) with
        {
            Screen = Path.Combine(sockets, "screen"),
            Ports = [new QemuPort(ClipboardId, ClipboardPort, Path.Combine(sockets, "clipboard")), new QemuPort(AgentId, AgentPort, Path.Combine(sockets, "agent"))],
            Sound = sound,
            Microphone = !microphone ? QemuMicrophone.Off : microphoneTest == "none" ? QemuMicrophone.Silence : QemuMicrophone.Computer,
            MicrophoneSource = microphoneTest is null or "" or "none" ? null : microphoneTest,
        };

    protected override string CannotType(char character) => "Ubuntu takes only what a US keyboard can type. Nothing was typed.";

    protected override async Task<QemuCommand> PrepareAsync(string sockets, CancellationToken cancel)
    {
        if (!Machine.Installed) throw new Failure($"“{Machine.Name}” isn't finished yet. Make it again to finish it.");
        if (QemuHost.Problem("Ubuntu", Host.Info) is { } problem) throw new Failure(problem);
        var firmware = QemuHost.FindFirmware(Host.Info.IsArm64)!;
        var notes = Path.Combine(Directory, FirmwareNotes);
        if (!File.Exists(notes)) CopyNotes(firmware, notes);
        // More storage (Settings, Storage): the disk gets longer now, and Ubuntu's own part takes the room as it starts.
        await QemuImage.GrowAsync(Path.Combine(Directory, Disk), Machine.DiskGiB, cancel);
        var (sound, microphone) = SoundNow();
        return RunCommand(Machine, Host.Info.IsArm64, firmware, sockets, sound,
            microphone, Environment.GetEnvironmentVariable("SPAREHOST_MIC_TEST"), QemuHost.IsNested) with { Accelerator = QemuHost.Accelerator };
    }

    /// <summary>A blank copy of the firmware's notes (which disk it starts), the machine's own from now on.</summary>
    internal static void CopyNotes(Firmware firmware, string to)
    {
        using var into = File.Open(to, Private.NewFile);
        if (firmware.Notes is { } notes)
        {
            using var from = File.OpenRead(notes);
            from.CopyTo(into);
        }
        else into.Write(BlankNotes.ForX64());
    }

    protected override void Connect(QemuCommand command)
    {
        string Socket(string id) => command.Ports.First(port => port.Id == id).Socket;
        agent = new GuestAgent(Socket(AgentId));
        var helper = agent;
        helper.Line.OpenChanged += open => { if (open) _ = RenewHelpersAsync(helper); };
        clipboard = new GuestClipboard(Socket(ClipboardId), Host.Clipboard, Host.Switches.IsOn(Machine, Switches.Clipboard), Log);
    }

    /// <summary>
    /// The helpers inside are the ones this machine was made with; a Sparehost with newer ones hands them over. (On the Mac they
    /// run from a folder the Mac shares, so they are always the app's own.)
    /// </summary>
    async Task RenewHelpersAsync(GuestAgent helper)
    {
        try
        {
            // The firmware opens the port for a moment as it starts: nobody answers then.
            var state = await helper.AskAsync("state");
            Log("helper: Sparehost's helper inside it is on the line");
            if (!int.TryParse(state.GetValueOrDefault("build"), out var build) || build >= GuestFiles.Build) return;
            await helper.AskAsync("update", new Dictionary<string, string> { [GuestFiles.AgentName] = GuestFiles.Agent.ReplaceLineEndings("\n"), [GuestFiles.ClipboardName] = GuestFiles.Clipboard.ReplaceLineEndings("\n") });
            Log($"helper: gave it build {GuestFiles.Build} in place of {build}");
        }
        catch (Exception e) when (e is Failure or OperationCanceledException) { }
    }

    protected override void Disconnect()
    {
        clipboard?.Dispose();
        agent?.Dispose();
    }

    protected override void OnEvent(string name, IReadOnlyDictionary<string, string> values)
    {
        if (name != "VSERPORT_CHANGE") return;
        var line = values.GetValueOrDefault("id") switch { ClipboardId => clipboard?.Line, AgentId => agent?.Line, _ => null };
        line?.SetOpen(values.GetValueOrDefault("open") == "true");
    }

    /// <summary>
    /// Ubuntu's desktop answers the power button with a question and a minute's wait, so Sparehost's helper is asked to shut it
    /// down; the power button is for when the helper isn't there (the sign-in screen heeds it).
    /// </summary>
    protected override async Task AskToStopAsync(QemuProcess qemu)
    {
        try { if (agent is { IsThere: true }) { await agent.AskAsync("shutdown", patience: TimeSpan.FromSeconds(5)); return; } }
        catch (Failure) { if (Stopped.IsCompleted) return; }
        await qemu.PressPowerButtonAsync();
    }

    public override async Task<bool> ApplySwitchAsync(string name, bool on, CancellationToken cancel = default)
    {
        switch (name)
        {
            case Switches.Clipboard:
                if (clipboard == null) return false;
                await clipboard.SetOnAsync(on);
                return true;
            case Switches.Awake:
            case Switches.Passwordless:   // off needs a new password: AskAsync
                await AskAsync(name, new Dictionary<string, string> { ["on"] = on ? "true" : "false" }, cancel);
                return true;
            default: return false;        // sound and microphone are read when it starts
        }
    }

    /// <summary>
    /// "state", "passwordless" or "awake" ("on", and "newPassword" for passwordless off), or the Mac app's shape: "companion"
    /// with one of these as "verb". The answer: build, account, name, version, hasPassword, passwordless, awake, and after a
    /// change steps ("OK|..." a line).
    /// </summary>
    public override async Task<IReadOnlyDictionary<string, string>> AskAsync(string action, IReadOnlyDictionary<string, string> arguments, CancellationToken cancel = default)
    {
        var values = new Dictionary<string, string>(arguments);
        if (action == "companion") { action = values.GetValueOrDefault("verb") ?? ""; values.Remove("verb"); }
        values.Remove("password");   // the one it has now: only Windows needs it, so it never goes in
        if (action is not ("state" or Switches.Passwordless or Switches.Awake)) throw new Failure("Unknown lifecycle action");
        if (values.TryGetValue("on", out var on)) values["on"] = on is "true" or "on" ? "true" : "false";
        if (agent is not { } helper) throw new Failure("It isn't running.");
        return await helper.AskAsync(action, values, TimeSpan.FromSeconds(action == "state" ? 10 : 60), cancel);
    }
}
