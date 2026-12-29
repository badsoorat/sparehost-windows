namespace Sparehost.Engine.Apple;

/// <summary>
/// macOS machines, made and run by reims-ctl, a tool the person installed themselves. Sparehost gives it commands and reads
/// its answers; the tool gets macOS from Apple, and the machine shows in the tool's own window. A person goes through
/// Apple's installer by hand. Experimental: never started on a real PC.
/// </summary>
/// <param name="accelerator">Why this PC can't run virtual machines now, or null; a host with a better answer than MacChecks gives its own.</param>
public sealed class MacKind(IToolRunner runner, IAppleHost pc, Func<string?>? accelerator = null) : IMachineKind
{
    public MacKind() : this(new ProcessToolRunner(), new RealAppleHost()) { }

    public GuestOS Os => GuestOS.MacOS;
    public string? Unavailable(HostInfo host) => host.IsArm64 ? AppleWords.NeedsIntelOrAmd("macOS") : null;
    public IRunningMachine Open(Machine machine, HostServices host) => new MacMachine(machine, host, this) { Every = Every };

    /// <summary>How often a machine that is on is looked at.</summary>
    internal TimeSpan Every { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long the tool's commands may take.</summary>
    internal ReimsCtlTimes Times { get; init; } = new();

    // MARK: The tool

    /// <summary>The tool, found and of a version Sparehost knows; else Failure.</summary>
    internal async Task<ReimsCtlTool> ToolAsync(HostServices host, CancellationToken cancel)
    {
        var tool = Find(host) ?? throw new Failure(AppleWords.ToolMissing(ReimsCtl.Name, ReimsCtl.Page));
        return ReimsCtl.VersionProblem(await tool.VersionAsync(cancel)) is { } problem ? throw new Failure(problem) : tool;
    }

    ReimsCtlTool? Find(HostServices host) => ReimsCtl.Find(pc, host.Info.IsWindows) is { } program ? new(runner, program, host.Store.Root, Times) : null;

    /// <summary>Looks for the tool and checks this PC. Takes some seconds: the tool's doctor looks at the graphics card too.</summary>
    public async Task<MacOffer> OfferAsync(HostServices host, CancellationToken cancel = default)
    {
        var facts = new MacChecks.Facts(host.Info.IsLinux, host.Info.MemoryBytes, pc.FreeBytes(host.Store.Root), pc.KernelRelease, (accelerator ?? MacChecks.AcceleratorProblem)());
        var warnings = MacChecks.Warnings(facts);
        var offer = new MacOffer(null, null, null, warnings) { PlainGraphics = MacChecks.NeedsPlainGraphics(facts) };
        if (Unavailable(host.Info) is { } never) return offer with { Problem = never };
        if (Find(host) is not { } tool) return offer with { Problem = AppleWords.ToolMissing(ReimsCtl.Name, ReimsCtl.Page) };
        offer = offer with { Program = tool.Program };
        try { offer = offer with { Version = await tool.VersionAsync(cancel) }; }
        catch (Failure e) { return offer with { Problem = e.Message }; }
        if ((ReimsCtl.VersionProblem(offer.Version) ?? MacChecks.Problem(facts)) is { } problem) return offer with { Problem = problem };
        return offer with { Warnings = [.. warnings, .. (await DoctorAsync(tool, cancel)).Select(line => $"{ReimsCtl.Name} says: {line}")] };
    }

    /// <summary>
    /// What the tool's doctor finds wrong. Only told, never a reason to stop: it also fails for things a machine works without.
    /// One that gets stuck (it talks to the graphics card) is left alone after a minute.
    /// </summary>
    static async Task<IReadOnlyList<string>> DoctorAsync(ReimsCtlTool tool, CancellationToken cancel)
    {
        try { return ReimsCtl.DoctorProblems((await tool.RunAsync(ReimsCtl.Doctor, cancel)).Output); }
        catch (Failure) { return []; }
    }

    // MARK: Making one

    /// <summary>The caller holds the machine's setup lock (Store.SetupLock) all the while.</summary>
    public async Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (Unavailable(host.Info) is { } never) throw new Failure(never);
        if (request.Offline) throw new Failure("macOS comes from Apple, so making this machine needs the internet.");
        var store = host.Store;
        var folder = store.Directory(request.Name);
        var release = ReimsCtl.Release(request.Version);
        var machine = Plan(request, release, host);
        if (!AppleNotice.IsAgreed(store)) throw new Failure(AppleNotice.NotAgreed);
        store.Prepare();
        // Only an unfinished macOS of this name is made again, from the start.
        if (Directory.Exists(folder) && (!store.Exists(request.Name) || store.Load(request.Name) is not { Guest: GuestOS.MacOS, Installed: false }))
            throw new Failure($"“{request.Name}” already exists. Choose another name.");

        say($"Looking for {ReimsCtl.Name}…");
        var offer = await OfferAsync(host, cancel);
        if (offer.Problem is { } problem) throw new Failure(problem);
        foreach (var warning in offer.Warnings) say(warning);

        var tool = new ReimsCtlTool(runner, offer.Program!, store.Root, Times);
        var vm = ReimsCtl.VmName(request.Name);
        await tool.RemoveAsync(vm, cancel);   // what a try that was cut off left behind
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Store.Private(folder);
        store.Save(machine);
        new AppleFile { VmName = vm, MadeBySparehost = true, InstallerPending = true, ToolDiskGiB = machine.DiskGiB }.Save(folder);
        try
        {
            say($"Making {release.Title} in “{machine.Name}” with {ReimsCtl.Name} {offer.Version}: {machine.Cpu} cores, {machine.MemoryGiB} GB memory. {AppleWords.Experimental}");
            var arguments = ReimsCtl.Create(vm, ToolFolder(folder), release, machine.Cpu, machine.MemoryGiB, machine.DiskGiB, offer.PlainGraphics);
            var made = await tool.RunAsync(arguments, cancel, line =>
            {
                RuntimeLog.Append(folder, line);
                if (ReimsCtl.Progress(vm, line) is { } words) say(words);
            });
            if (made.ExitCode != 0) throw new Failure(ReimsCtl.LastWords(made));
            if (ReimsCtl.EntryProblem(await tool.EntryAsync(vm, cancel)) is { } gone) throw new Failure(gone);
            cancel.ThrowIfCancellationRequested();
            machine.Installed = true;
            store.Save(machine);
        }
        catch
        {
            // Nothing half-made stays. What the tool downloaded does, in its own folder, for the next try.
            try { await tool.RemoveAsync(vm, CancellationToken.None); } catch (Failure) { }
            try { Directory.Delete(folder, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        say($"“{machine.Name}” is made. macOS isn't installed in it yet: a person does that. Start it, then do these steps in {ReimsCtl.Name}'s own window:");
        foreach (var step in InstallSteps(machine.Name)) say(step);
    }

    /// <summary>The tool wants a folder that is missing or empty, and the machine's own holds Sparehost's files.</summary>
    internal static string ToolFolder(string machineFolder) => Path.Combine(Path.GetFullPath(machineFolder), "reims");

    /// <summary>What machine.json will say. Throws Failure for a size this PC can't give.</summary>
    internal static Machine Plan(CreateRequest request, MacRelease release, HostServices host)
    {
        var needs = ResourcePlan.NeedsOf(GuestOS.MacOS, host.Info);
        var plan = ResourcePlan.For(GuestOS.MacOS, host.Info, host.Store);
        var (least, most) = ResourcePlan.MemoryRange(GuestOS.MacOS, host.Info.MemoryBytes);
        int Within(string option, int? asked, int from, int to, int own) =>
            asked is not { } value ? own : value >= from && value <= to ? value : throw new Failure($"--{option} must be in {from}...{to}");
        return new()
        {
            Name = request.Name, Os = GuestOS.MacOS, OsVersion = release.Version,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            Cpu = Within("cpus", request.Cpus, needs.MinimumCores, Math.Max(needs.MinimumCores, host.Info.Cores), plan.Cores),
            MemoryGiB = Within("memory", request.MemoryGiB, least, most, plan.MemoryGiB),
            DiskGiB = Within("disk", request.DiskGiB, needs.MinimumDiskGiB, needs.MaximumDiskGiB, plan.DiskGiB),
            Width = 1920, Height = 1080,   // the tool's own; its window can be any size
        };
    }

    // MARK: Apple's installer

    /// <summary>What a person does by hand the first time, one step a line. They are never done for them.</summary>
    public static IReadOnlyList<string> InstallSteps(string machine) =>
    [
        "1. Choose a language.",
        "2. Choose Reinstall macOS, then the disk Macintosh HD. The rest of macOS comes from Apple, and it restarts several times. This can take an hour.",
        "3. Answer Apple's questions: country, keyboard, your name and a password. Skip signing in with an Apple ID.",
        $"4. When you see the desktop, click “macOS is installed” in Sparehost, or run: sparehost ask {machine} finish-install",
    ];

    /// <summary>What a person still has to do inside it, on or off.</summary>
    public static IReadOnlyList<string> ToDo(Store store, string name) => AppleFile.Load(store.Directory(name)) is { } file
        ? [.. file.DiskSteps ?? [], .. file.InstallerPending == true ? InstallSteps(name) : []] : [];

    /// <summary>True until someone said that Apple's installer is done.</summary>
    public static bool IsInstallPending(Store store, string name) => AppleFile.Load(store.Directory(name))?.InstallerPending == true;

    /// <summary>
    /// "macOS is installed": the tool takes the installer out of the machine, on or off (one that is on loses it at its next
    /// start). Returns the tool's words for the person.
    /// </summary>
    public async Task<string> FinishInstallAsync(HostServices host, string name, CancellationToken cancel = default)
    {
        var folder = host.Store.Directory(name);
        var (file, vm) = Kept(folder);
        var result = await (await ToolAsync(host, cancel)).RunAsync(ReimsCtl.Eject(vm), cancel);
        if (result.ExitCode != 0) throw new Failure(ReimsCtl.LastWords(result));
        (file with { InstallerPending = null }).Save(folder);
        return string.Join(" ", result.Output.Select(line => ReimsCtl.Own(vm, line)).Where(line => line is { Length: > 0 })) is { Length: > 0 } words ? words : "installer removed";
    }

    /// <summary>What the tool calls the machine in this folder.</summary>
    internal static (AppleFile File, string Vm) Kept(string folder) => AppleFile.Load(folder) is { VmName: { Length: > 0 } vm } file ? (file, vm)
        : throw new Failure($"This machine's file apple.json is missing, so Sparehost doesn't know what {ReimsCtl.Name} calls it.");

    // MARK: Deleting one

    /// <summary>
    /// Has the tool turn the machine off and delete it. To be called before Sparehost deletes the machine's own folder; throws
    /// Failure when the tool still has it, and then that folder must stay.
    /// </summary>
    public async Task DeleteAsync(HostServices host, string name, CancellationToken cancel = default)
    {
        var folder = host.Store.Directory(name);
        // Without a readable apple.json the machine has the name it always gets. Without the tool's folder nothing was made with it.
        if (AppleFile.Load(folder) is not { VmName: { Length: > 0 } vm })
            if (Directory.Exists(ToolFolder(folder))) vm = ReimsCtl.VmName(name); else return;
        var tool = Find(host);
        if (tool is not null && await tool.AnswersAsync(cancel)) await tool.RemoveAsync(vm, cancel);
        // The tool can be gone from this PC, or broken, or not know this machine, and the whole machine is inside the folder. Only
        // one that is still on must stay.
        if (int.TryParse(pc.ReadText(Path.Combine(ToolFolder(folder), "qemu.pid"))?.Trim(), out var process) && pc.ProcessAlive(process, "qemu"))
            throw new Failure($"“{name}” is on in {ReimsCtl.Name}'s own window, and Sparehost can't {(tool is null ? $"find {ReimsCtl.Name} any more" : "turn it off")}. Shut macOS down there first.");
    }
}
