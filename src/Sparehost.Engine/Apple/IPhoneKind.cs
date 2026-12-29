namespace Sparehost.Engine.Apple;

/// <summary>
/// A real iOS in the phone emulator of a tool the person installed: vphone-windows or vphone-linux. A Sparehost machine points
/// at one of the tool's phones; on Windows Sparehost can have the tool make a new one inside the machine's folder.
/// Experimental: never started on a real PC.
/// </summary>
public sealed class IPhoneKind : IMachineKind
{
    readonly IToolRunner runner;
    readonly IAppleHost pc;

    public IPhoneKind() : this(new ProcessToolRunner(), new RealAppleHost()) { }
    public IPhoneKind(IToolRunner runner, IAppleHost host) => (this.runner, pc) = (runner, host);

    /// <summary>Tests make it impatient.</summary>
    internal IPhoneTimes Times { get; init; } = new();
    /// <summary>Tests put a phone of their own behind it.</summary>
    internal Func<PhoneLine, IPhoneService>? Service { get; init; }

    public GuestOS Os => GuestOS.IOS;

    public string? Unavailable(HostInfo host) => host.IsArm64 ? AppleWords.NeedsIntelOrAmd("iPhone") : host.IsLinux || host.IsWindows ? null : "iPhone machines can't be made on this computer.";

    // MARK: What the New page asks

    /// <summary>What a new phone can be (Windows).</summary>
    public static IReadOnlyList<PhoneModel> Models => PhoneModel.All;
    /// <summary>Ubuntu: what the person runs in the tool's own folder to make a phone, one after the other.</summary>
    public static IReadOnlyList<string> MakingCommands => VPhoneLinux.MakingCommands;
    /// <summary>Whether Sparehost can have the tool make a new phone here. If not, only one that exists can be linked.</summary>
    public static bool CanMake(HostInfo host) => host.IsWindows;
    /// <summary>"vphone-windows" or "vphone-linux".</summary>
    public static string ToolName(HostInfo host) => host.IsWindows ? "vphone-windows" : "vphone-linux";

    /// <summary>The tool on this PC: found or not, its page, its version, and why it can't be used.</summary>
    public Task<AppleTool> ToolAsync(HostInfo host, CancellationToken cancel = default) => Tool(host).LookAsync(cancel);

    /// <summary>
    /// The tool's finished phones, each with the Sparehost machine that points at it already. One in Sparehost's own folder that no
    /// machine points at is being made now, or was left behind: it isn't offered. Reads files: not for the thread that draws.
    /// </summary>
    public IReadOnlyList<PhoneEntry> Phones(HostServices host)
    {
        var used = Used(host.Store);
        var own = Plain(host.Store.MachinesFolder) + "/";
        return Tool(host.Info).Phones().Select(phone => phone with { UsedBy = used.GetValueOrDefault(Plain(phone.Folder)) })
            .Where(phone => phone.UsedBy is not null || !Plain(phone.Folder).StartsWith(own, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Why this PC can't have one; null when it can. <paramref name="making"/>: a new phone, not one that exists.</summary>
    public string? Refusal(HostServices host, bool making) =>
        IPhoneChecks.Refusal(ToolName(host.Info), host.Info, (pc.OsRelease("ID"), pc.OsRelease("VERSION_ID")), making, making ? pc.FreeBytes(host.Store.Root) : 0);

    /// <summary>Sentences to show beside the form. They stop nothing.</summary>
    public async Task<IReadOnlyList<string>> WarningsAsync(HostInfo host, CancellationToken cancel = default) =>
        IPhoneChecks.Warnings(ToolName(host), host, Tool(host) is VPhoneWindows windows ? await windows.GraphicsAsync(cancel) : []);

    VPhoneTool Tool(HostInfo host) => host.IsWindows ? new VPhoneWindows(runner, pc) { Short = Times.Question } : new VPhoneLinux(runner, pc) { Short = Times.Question };

    static string Plain(string folder) => folder.Replace('\\', '/').TrimEnd('/');

    static Dictionary<string, string> Used(Store store)
    {
        var used = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var machine in store.All().Where(machine => machine.Guest == GuestOS.IOS))
            if (AppleFile.Load(store.Directory(machine.Name))?.PhoneFolder is { } folder) used.TryAdd(Plain(folder), machine.Name);
        return used;
    }

    // MARK: Making a machine

    /// <summary>The caller holds the machine's setup lock (Store.SetupLock) all the while.</summary>
    public async Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (Unavailable(host.Info) is { } problem) throw new Failure(problem);
        if (!AppleNotice.IsAgreed(host.Store)) throw new Failure(AppleNotice.NotAgreed);
        Store.ValidateName(request.Name);
        var store = host.Store;
        if (store.Exists(request.Name)) throw new Failure($"“{request.Name}” already exists. Choose another name.");
        var linked = request.LinkedPhone();
        var making = linked is null;
        var (least, most) = ResourcePlan.MemoryRange(GuestOS.IOS, host.Info.MemoryBytes);
        if (request.MemoryGiB is { } asked && (asked < least || asked > most)) throw new Failure($"--memory must be in {least}...{most}");
        var model = making ? PhoneModel.Find(request.Device ?? PhoneModel.All[0].Id)
            ?? throw new Failure($"No such device: {request.Device}. Devices: {string.Join(", ", PhoneModel.All.Select(one => $"{one.Id} ({one.Name})"))}.") : null;

        var tool = Tool(host.Info);
        say(Say.Finding(tool.Name));
        var found = await tool.LookAsync(cancel);
        if (found.Problem is { } missing) throw new Failure(missing);
        if (making && !CanMake(host.Info))
            throw new Failure($"{tool.Name} makes its phones itself, because its setup asks for an administrator's password in a terminal. In its folder run {string.Join(" and then ", MakingCommands)}. After that: sparehost create {request.Name} --ios --phone PHONE");
        if (Refusal(host, making) is { } no) throw new Failure(no);
        foreach (var warning in (found.Warning is { } own ? new[] { own } : []).Concat(await WarningsAsync(host.Info, cancel))) say(warning);

        store.Prepare();
        var directory = store.Directory(request.Name);
        // One at a time from here to the save below: two setups that look at the same moment would both find the phone free.
        using var link = linked is null ? null : await LinkLockAsync(store, cancel);
        var phone = linked is null ? await MakeAsync((VPhoneWindows)tool, found.Location!, model!, directory, say, cancel) : Pick(tool, Phones(host), linked);
        model ??= PhoneModel.Find(phone.Model);
        cancel.ThrowIfCancellationRequested();

        var plan = ResourcePlan.For(GuestOS.IOS, host.Info, store);
        var machine = new Machine
        {
            Name = request.Name, Os = GuestOS.IOS, OsVersion = making ? model!.Ios : null, Device = phone.Model ?? model?.Id, DeviceName = phone.Model is null && model is null ? null : model?.Name ?? phone.ModelName,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            Cpu = request.Cpus ?? plan.Cores, MemoryGiB = request.MemoryGiB ?? plan.MemoryGiB, DiskGiB = plan.DiskGiB,
            Width = model?.Width ?? PhoneModel.All[0].Width, Height = model?.Height ?? PhoneModel.All[0].Height, Installed = true,
        };
        Store.Private(directory);
        new AppleFile { PhoneFolder = phone.Folder, PhoneName = phone.Name, MadeBySparehost = making }.Save(directory);
        store.Save(machine);
        say(making ? $"iPhone is ready: {model!.Name} on iOS {model.Ios} in “{machine.Name}”." : $"iPhone is ready: “{machine.Name}” starts {tool.Name}'s phone “{phone.Name}”.");
    }

    /// <summary>Held while a phone is chosen and noted, by one Sparehost at a time on these machines (the app or a command).</summary>
    static async Task<FileLock> LinkLockAsync(Store store, CancellationToken cancel)
    {
        for (var since = System.Diagnostics.Stopwatch.StartNew(); since.Elapsed < TimeSpan.FromSeconds(30); await Task.Delay(50, cancel))
            if (FileLock.Attempt(Path.Combine(store.Root, "iphone-link.lock")) is { } held) return held;
        throw new Failure("Another Sparehost is linking an iPhone now. Try again.");
    }

    /// <summary>The phone a person named, by its name in the tool or by its folder.</summary>
    static PhoneEntry Pick(VPhoneTool tool, IReadOnlyList<PhoneEntry> phones, string wanted)
    {
        var fits = phones.Where(phone => phone.Name == wanted || Plain(phone.Folder) == Plain(wanted)).ToList();
        if (fits.Count > 1) throw new Failure($"{tool.Name} has more than one phone called “{wanted}”. Give its folder: {string.Join(", ", fits.Select(phone => phone.Folder))}");
        if (fits.Count == 0)
            throw new Failure(phones.Count == 0 ? $"{tool.Name} has no finished phone on this PC yet. Make one with it first."
                : $"{tool.Name} has no finished phone “{wanted}”. Its phones: {string.Join(", ", phones.Select(phone => phone.Name))}.");
        // Two machines on one phone would show each other's state, and stopping one would stop the other.
        return fits[0].UsedBy is { } other ? throw new Failure($"“{other}” uses that phone already.") : fits[0];
    }

    async Task<PhoneEntry> MakeAsync(VPhoneWindows tool, string location, PhoneModel model, string directory, Action<string> say, CancellationToken cancel)
    {
        string destination = Path.Combine(directory, Inside), log = Path.Combine(directory, "make.log");
        if (destination.Length > VPhoneWindows.LongestFolder)
            throw new Failure($"{tool.Name} takes folders of at most {VPhoneWindows.LongestFolder} characters, and this phone's would have {destination.Length}. Choose a shorter name.");
        Clear(directory);   // what a setup that was ended half way left behind: it never became a machine
        Store.Private(directory);
        try
        {
            string? failed = null;
            var done = false;
            void Hear(string line)
            {
                var step = MakeLine.Read(line);
                if (step.Kind is MakeStep.Step or MakeStep.Progress && step.Text.Length > 0) say(step.Text);
                else if (step.Kind == MakeStep.Failed) failed = step.Text;
                else if (step.Kind == MakeStep.Done) done = true;
            }
            // The tool stops when it finds LOG.cancel, and tidies up; if it doesn't, it is ended.
            using var end = new CancellationTokenSource();
            using var asked = cancel.Register(() =>
            {
                try { File.WriteAllText(log + ".cancel", ""); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                end.CancelAfter(Times.MakingEnds);
            });
            var result = await runner.RunAsync(tool.Make(location, destination, model, log), tool.Name, Times.MakingSilent, end.Token, Hear, untilSilent: true);
            cancel.ThrowIfCancellationRequested();
            if (failed is not null || result.ExitCode != 0) throw new Failure($"{tool.Name} couldn't make the phone: {(string.IsNullOrEmpty(failed) ? VPhoneTool.LastWords(result) : failed)}");
            if (!done || !tool.IsFinished(destination)) throw new Failure($"{tool.Name} ended without making the phone: {VPhoneTool.LastWords(result)}");
            return new(model.Name, destination, model.Id);
        }
        catch
        {
            Clear(directory);
            throw;
        }
    }

    static void Clear(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>False for a linked phone: only its own tool knows how big it is.</summary>
    public static bool KnowsStorage(Store store, Machine machine) => IsInside(store, machine);

    /// <summary>
    /// The phone is in the machine's folder, so deleting the machine deletes it. A linked one is elsewhere and stays. When
    /// apple.json is missing or unreadable, the folder itself tells.
    /// </summary>
    public static bool IsInside(Store store, Machine machine) => store.Directory(machine.Name) is var folder && AppleFile.Load(folder) is { PhoneFolder: not null } file
        ? file.MadeBySparehost : Directory.Exists(Path.Combine(store.Directory(machine.Name), Inside));

    /// <summary>What a phone's folder is called when Sparehost has it made.</summary>
    const string Inside = "phone";

    // MARK: Running and deleting

    public IRunningMachine Open(Machine machine, HostServices host) =>
        new IPhoneMachine(machine, host, Tool(host.Info), Phone(machine, host), pc, runner, Times, Service ?? (line => new PhoneService(line)));

    static PhoneEntry Phone(Machine machine, HostServices host) => AppleFile.Load(host.Store.Directory(machine.Name)) is { PhoneFolder: { } folder } file
        ? new(file.PhoneName ?? Path.GetFileName(folder), folder, machine.Device)
        : throw new Failure($"“{machine.Title}” doesn't say which phone it is: its apple.json is missing or unreadable.");

    /// <summary>
    /// Called when the machine is off, before its folder goes; throws Failure when that must not happen now. A linked phone stays as it is. One that Sparehost had made is in the machine's folder and goes with it, but not while the
    /// tool still runs it (a Sparehost that crashed can leave it on).
    /// </summary>
    public async Task DeletingAsync(Machine machine, HostServices host, CancellationToken cancel = default)
    {
        // Only the Windows tool makes phones for Sparehost, and it needn't be found for this: its notes on what runs are elsewhere.
        if (!IsInside(host.Store, machine) || Tool(host.Info) is not VPhoneWindows tool) return;
        var folder = host.Store.Directory(machine.Name);
        var phone = AppleFile.Load(folder) is { PhoneFolder: not null } ? Phone(machine, host) : new(Inside, Path.Combine(folder, Inside), null);
        if ((await tool.StateAsync(tool.Find() ?? "", phone, cancel)).On == true)
            throw new Failure($"“{machine.Title}” is still on in {tool.Name}'s own window. Close it there first.");
    }
}

/// <summary>How long things may take. None of it was measured by Sparehost: the numbers follow what the tools' own scripts wait.</summary>
internal sealed record IPhoneTimes
{
    /// <summary>For a question the tool answers at once: is it on, which version.</summary>
    public TimeSpan Question { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>A shutdown. The tools wait up to two minutes for iOS.</summary>
    public TimeSpan Stop { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Making a phone takes any time, but the tool gives up itself after 45 minutes without a word.</summary>
    public TimeSpan MakingSilent { get; init; } = TimeSpan.FromMinutes(60);
    /// <summary>How often the tool is asked whether the phone is on.</summary>
    public TimeSpan Look { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Until the emulator is up (not iOS in it). vphone-windows can wait three minutes for another start to finish.</summary>
    public TimeSpan Start { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>The tool said it is done starting, and still no emulator shows.</summary>
    public TimeSpan Appear { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>vphone-windows notes that asking the phone's service too early can hang it.</summary>
    public TimeSpan FirstHello { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan Hello { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Turning off at once: how long the tool's own stop may take before the emulator is ended.</summary>
    public TimeSpan QuickStop { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>After its process was ended.</summary>
    public TimeSpan Gone { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan MakingEnds { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan Clipboard { get; init; } = TimeSpan.FromSeconds(1);
}
