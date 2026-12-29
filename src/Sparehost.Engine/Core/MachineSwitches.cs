namespace Sparehost.Engine;

/// <summary>A machine's switches in settings.json, under the Mac app's keys ("vm.NAME.syncClipboard").</summary>
public sealed class MachineSwitches(Store store) : IMachineSwitches, IDisposable
{
    readonly SettingsFile file = new(store);

    /// <summary>A setting changed, here or in another process. Raised on any thread.</summary>
    public event Action? Changed { add => file.Changed += value; remove => file.Changed -= value; }

    /// <summary>
    /// Passwordless and awake are not kept: only the running machine knows them (Library.GuestSwitchesAsync asks it), so
    /// here they are always off. A switch this kind of machine doesn't have is off too.
    /// </summary>
    public bool IsOn(Machine machine, string name)
    {
        if (SettingsCatalog.Refusal(name, machine.Guest) is not null) return false;
        var setting = SettingsCatalog.Kept(SettingsCatalog.Named(name, SettingScope.Machine), machine.Guest);
        return setting.Kind == SettingKind.Switch && (file.Bool(SettingsFile.MachineKey(machine.Name, setting.Key)) ?? setting.Fallback);
    }

    public void Set(Machine machine, string name, bool on)
    {
        if (SettingsCatalog.Refusal(name, machine.Guest) is { } why) throw new Failure(why);
        var setting = SettingsCatalog.Kept(SettingsCatalog.Named(name, SettingScope.Machine), machine.Guest);
        if (setting.Kind != SettingKind.Switch) throw new Failure($"{name} is changed inside the machine");
        file.Set(SettingsFile.MachineKey(machine.Name, setting.Key), on);
    }

    /// <summary>When it last started or stopped; Home shows the most recent first.</summary>
    public DateTimeOffset? LastUsed(string name) =>
        file.Number(SettingsFile.MachineKey(name, "lastUsed")) is > 0 and var seconds ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null;
    public void MarkUsed(string name) => file.Set(SettingsFile.MachineKey(name, "lastUsed"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);

    /// <summary>Forgets a deleted machine's settings.</summary>
    public void Forget(string name) => file.RemoveMachine(name);

    public void Dispose() => file.Dispose();
}
