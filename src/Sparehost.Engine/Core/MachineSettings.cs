namespace Sparehost.Engine;

/// <summary>What a change of a setting came to: the value it has now, and a line for the person when it doesn't work at once.</summary>
public sealed record SettingChange(string Value, string? Note);

/// <summary>
/// Reads and changes one machine's settings, the same way from the Settings window and from `sparehost set`: through the
/// process that runs the machine while it is on (its mailbox), else directly in the files.
/// </summary>
public static class MachineSettings
{
    const string NextStart = "Applies the next time it starts.";

    /// <summary>"on"/"off", "8 GB"; null for what only the running machine knows (passwordless, awake).</summary>
    public static string? Current(Machine machine, SettingInfo setting, IMachineSwitches switches) => setting.Kind switch
    {
        SettingKind.Switch => switches.IsOn(machine, setting.Name) ? "on" : "off",
        SettingKind.Memory => $"{machine.MemoryGiB} GB",
        SettingKind.Storage => $"{machine.DiskGiB} GB",
        _ => null,
    };

    /// <summary>Changes a switch ("on"/"off"), the memory or the storage ("8": whole GB). Passwordless and awake go through GuestSwitches.</summary>
    public static async Task<SettingChange> SetAsync(HostServices host, string name, string settingName, string rawValue, CancellationToken cancel = default)
    {
        var store = host.Store;
        var machine = store.Load(name);
        if (SettingsCatalog.Refusal(settingName, machine.Guest) is { } why) throw new Failure(why);
        var setting = SettingsCatalog.Named(settingName, SettingScope.Machine);
        var value = SettingsCatalog.Value(rawValue, setting);
        bool? live = null;
        if (store.IsRunning(name))
        {
            var reply = await Mailbox.AskAsync(HostControl(store, name), "set", new Dictionary<string, string> { ["setting"] = setting.Name, ["value"] = value },
                TimeSpan.FromSeconds(30), () => store.IsRunning(name), cancel);
            live = reply.GetValueOrDefault("live") == "true";
        }
        else Apply(host, machine, setting, value);

        string? note = null;
        if (setting.Kind is SettingKind.Memory or SettingKind.Storage)
        {
            note = NextStart;
            if (setting.Kind == SettingKind.Memory && ResourcePlan.MemoryCaution(int.Parse(value), host.Info.MemoryBytes) is { } caution) note += " " + caution;
        }
        else if (live == false || (live is null && setting.Name is Switches.Microphone or Switches.Camera && !machine.IsUbuntu)) note = NextStart;
        // On Windows and Android the microphone is part of the sound device.
        if (setting.Name == Switches.Microphone && value == "on" && !machine.IsUbuntu && !host.Switches.IsOn(machine, Switches.Sound)) note = (note is null ? "" : note + " ") + "It needs Sound on too.";
        return new(Current(store.Load(name), setting, host.Switches) ?? value, note);
    }

    /// <summary>The change itself, in the files.</summary>
    internal static void Apply(HostServices host, Machine machine, SettingInfo setting, string value)
    {
        switch (setting.Kind)
        {
            case SettingKind.Switch:
                host.Switches.Set(machine, setting.Name, value == "on");
                break;
            case SettingKind.Memory or SettingKind.Storage:
                var memory = setting.Kind == SettingKind.Memory;
                var size = int.Parse(value);
                machine = host.Store.Load(machine.Name);   // as it is now: the file is written whole
                if (!machine.Installed) throw new Failure($"“{machine.Name}” is still being set up. Change its {setting.Name} when that's done.");
                // A phone's storage has rules of its own (it can be raised once), which its kind knows.
                var refusal = memory ? ResourcePlan.MemoryRefusal(machine, size, host.Info.MemoryBytes)
                    : machine.IsAndroid ? Android.AndroidStorage.Refusal(host.Store, machine, size)
                    : ResourcePlan.StorageRefusal(machine.Guest, size, machine.DiskGiB, DiskSpace.Free(host.Store.Directory(machine.Name)));
                if (refusal is not null) throw new Failure(refusal);
                if (memory) machine.MemoryGiB = size; else machine.DiskGiB = size;
                host.Store.Save(machine);
                break;
            default: throw new Failure($"{setting.Name} is changed inside the machine");
        }
    }

    internal static string HostControl(Store store, string name) => Path.Combine(store.Directory(name), "host-control");
}

/// <summary>The switches a machine keeps inside itself, as its helper reports them.</summary>
public sealed record GuestState(bool Passwordless, bool Awake, bool HasPassword, string? Account)
{
    public bool IsOn(string name) => name == Switches.Passwordless ? Passwordless : name == Switches.Awake && Awake;
}

/// <summary>
/// Make it passwordless and Keep it awake: Sparehost's helper changes them inside the running machine. Asked through the
/// machine's mailbox (action "companion"), whoever runs it.
/// </summary>
public static class GuestSwitches
{
    static async Task<GuestState> AskAsync(Store store, string name, string verb, Dictionary<string, string>? values, int seconds, CancellationToken cancel) =>
        Read(await RawAsync(store, name, verb, values, seconds, cancel));

    static Task<IReadOnlyDictionary<string, string>> RawAsync(Store store, string name, string verb, Dictionary<string, string>? values, int seconds, CancellationToken cancel) =>
        Mailbox.AskAsync(MachineSettings.HostControl(store, name), "companion", new Dictionary<string, string>(values ?? []) { ["verb"] = verb },
            TimeSpan.FromSeconds(seconds), () => store.IsRunning(name), cancel);

    static GuestState Read(IReadOnlyDictionary<string, string> values) =>
        new(values.GetValueOrDefault("passwordless") == "true", values.GetValueOrDefault("awake") == "true", values.GetValueOrDefault("hasPassword") == "true", values.GetValueOrDefault("account"));

    /// <summary>Null: it is off, or still starting.</summary>
    public static async Task<GuestState?> StateAsync(Store store, string name, CancellationToken cancel = default)
    {
        if (!store.IsRunning(name)) return null;
        try { return await AskAsync(store, name, "state", null, 10, cancel); } catch (Failure) { return null; }
    }

    /// <summary>Waits until the helper answers (Windows gets it first, if it isn't there yet).</summary>
    public static async Task<GuestState> ReadyAsync(Store store, Machine machine, Action<string> note, CancellationToken cancel = default)
    {
        var system = SystemName.Of(machine.Guest);
        if (!store.IsRunning(machine.Name)) throw new Failure($"“{machine.Name}” is off. Start it first: sparehost start {machine.Name}");
        if (await StateAsync(store, machine.Name, cancel) is { } now) return now;
        // A Windows that never got the helper gets it now; that takes its keyboard for a minute, so say so first.
        var adding = machine.IsWindows && !File.Exists(Path.Combine(store.Directory(machine.Name), "companion.added"));
        note(adding
            ? "Adding Sparehost Companion to Windows (once). It opens the Run box there and answers Windows' question with Yes: leave its keyboard and mouse alone for a minute…"
            : $"Waiting for {system} to finish starting…");
        if (machine.IsWindows) await RawAsync(store, machine.Name, "add", null, 400, cancel);
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (await StateAsync(store, machine.Name, cancel) is { } state) return state;
            if (!store.IsRunning(machine.Name)) throw new Failure("It was shut down meanwhile. Start it, then try again.");
            await Task.Delay(2000, cancel);
        }
        throw new Failure($"Sparehost's helper inside this {system} doesn't answer. Restart it, then try again.");
    }

    /// <summary>What a change needs from the person: the password it has now, and a new one when it gets one again.</summary>
    public static (bool Current, bool New) Needs(Machine machine, string name, bool on, GuestState state)
    {
        if (machine.IsWindows && name == Switches.Passwordless)
        {
            if (state.Account == "microsoft") throw new Failure("This Windows signs in with a Microsoft account, and its password is Microsoft's. In Windows, choose Settings ▸ Accounts ▸ Your info ▸ Sign in with a local account instead, then try again.");
            if (state.Account == "work") throw new Failure("This Windows signs in with a work or school account, and its password isn't this Windows' to change.");
        }
        return (machine.IsWindows && name == Switches.Passwordless && state.HasPassword, name == Switches.Passwordless && !on);
    }

    /// <summary>Makes the change. Steps: one line each, "✓ ..." done, "! ..." to look at.</summary>
    public static async Task<(GuestState State, IReadOnlyList<string> Steps)> ChangeAsync(Store store, string name, string switchName, bool on, string password = "", string newPassword = "", CancellationToken cancel = default)
    {
        var values = await RawAsync(store, name, switchName, new() { ["on"] = on ? "true" : "false", ["password"] = password, ["newPassword"] = newPassword }, 60, cancel);
        var steps = (values.GetValueOrDefault("steps") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('|', 2) is [var mark, var words] ? (mark == "OK" ? "✓ " : "! ") + words : "! " + line);
        return (Read(values), steps.ToList());
    }
}
