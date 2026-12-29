namespace Sparehost.Engine;

public enum SettingScope { App, Machine }

public enum SettingKind
{
    /// <summary>On or off, kept in settings.json.</summary>
    Switch,
    /// <summary>Changed inside the running machine by Sparehost's helper there; only the machine knows its value.</summary>
    Guest,
    /// <summary>Whole GB in machine.json, applied the next time the machine starts.</summary>
    Memory, Storage,
    /// <summary>Only a virtual Mac has it.</summary>
    MacOnly,
}

/// <param name="Name">As `sparehost set` spells it.</param>
/// <param name="Title">As the Settings window says it.</param>
/// <param name="Key">Its key in settings.json (a machine's has "vm.NAME." before it); empty when it isn't kept there.</param>
/// <param name="Fallback">Its value until someone sets it.</param>
public sealed record SettingInfo(string Name, SettingScope Scope, string Title, SettingKind Kind, string Key = "", bool Fallback = false);

/// <summary>Every setting by its command-line name, so an agent can read and change them all without Sparehost's windows.</summary>
public static class SettingsCatalog
{
    public static readonly IReadOnlyList<SettingInfo> All =
    [
        new("toolbar-in-full-screen", SettingScope.App, "Keep toolbar in full screen", SettingKind.Switch, "fullScreenBar", true),
        new("ask-before-closing-tab", SettingScope.App, "Ask before closing a tab", SettingKind.Switch, "askBeforeShutDown", true),
        new("check-updates", SettingScope.App, "Check for updates automatically", SettingKind.Switch, "SUEnableAutomaticChecks", true),
        new("install-updates", SettingScope.App, "Install updates automatically", SettingKind.Switch, "SUAutomaticallyUpdate", true),
        new(Switches.Clipboard, SettingScope.Machine, "Sync clipboard", SettingKind.Switch, "syncClipboard"),
        new(Switches.Sound, SettingScope.Machine, "Sound", SettingKind.Switch, "sound", true),
        new(Switches.Microphone, SettingScope.Machine, "Microphone", SettingKind.Switch, "microphone", true),
        new("mute", SettingScope.Machine, "Mute microphone", SettingKind.MacOnly),
        new(Switches.Camera, SettingScope.Machine, "Camera", SettingKind.Switch, "camera"),
        new("share-camera", SettingScope.Machine, "Share camera", SettingKind.MacOnly),
        new(Switches.Passwordless, SettingScope.Machine, "Make it passwordless", SettingKind.Guest),
        new("unlocked", SettingScope.Machine, "Keep it unlocked", SettingKind.MacOnly),
        new(Switches.Awake, SettingScope.Machine, "Keep it awake", SettingKind.Guest),
        new("screen", SettingScope.Machine, "Screen", SettingKind.MacOnly),
        new("memory", SettingScope.Machine, "Memory", SettingKind.Memory),
        new("storage", SettingScope.Machine, "Storage", SettingKind.Storage),
    ];

    static readonly string[] OnDesktop = ["awake", "clipboard", "memory", "microphone", "passwordless", "sound", "storage"];
    static readonly string[] OnAndroid = ["camera", "clipboard", "memory", "microphone", "sound", "storage"];

    /// <summary>
    /// The setting as this kind of machine keeps it. Every machine's Microphone is off until someone turns it on, so
    /// nothing starts listening by itself; a phone's Camera has a key of its own, as in the Mac app.
    /// </summary>
    public static SettingInfo Kept(SettingInfo setting, GuestOS os) => (setting.Name, os) switch
    {
        (Switches.Microphone, _) => setting with { Fallback = false },
        (Switches.Camera, GuestOS.Android) => setting with { Key = "androidCamera" },
        _ => setting,
    };

    /// <summary>The settings a machine has, as it keeps them, in the order they are shown.</summary>
    public static IReadOnlyList<SettingInfo> Of(GuestOS os) =>
        All.Where(setting => setting.Scope == SettingScope.Machine && Refusal(setting.Name, os) is null).Select(setting => Kept(setting, os)).ToList();

    /// <summary>Why this kind of machine doesn't have that setting; null when it does.</summary>
    public static string? Refusal(string name, GuestOS os) => os switch
    {
        GuestOS.Ubuntu => OnDesktop.Contains(name) ? null : $"An Ubuntu machine in Sparehost has: {string.Join(", ", OnDesktop)}.",
        GuestOS.Windows => OnDesktop.Contains(name) ? null
            : name == Switches.Camera ? $"A Windows machine in Sparehost has: {string.Join(", ", OnDesktop)}."
            : $"{name} is only for a virtual Mac. A Windows machine has: {string.Join(", ", OnDesktop)}.",
        GuestOS.Android => OnAndroid.Contains(name) ? null : $"An Android phone in Sparehost has: {string.Join(", ", OnAndroid)}.",
        _ => Apple.AppleFeatures.Refusal(name, os),
    };

    /// <summary>What a switch does, in one line, for the Settings window.</summary>
    public static string? Detail(string name, GuestOS os) => (name, os) switch
    {
        (Switches.Passwordless, GuestOS.Ubuntu) => "Removes its password: it logs in by itself, and admin commands don't ask.",
        (Switches.Passwordless, GuestOS.Windows) => "Removes its password: it signs in by itself when it starts.",
        (Switches.Awake, GuestOS.Ubuntu) => "Its screen stays on, and it never locks or sleeps.",
        (Switches.Awake, GuestOS.Windows) => "Its display stays on, and it never sleeps.",
        (Switches.Clipboard, GuestOS.IOS) => "Copy text on this computer or the phone, paste it on the other. Pictures and files don't cross.",
        _ => null,
    };

    public static SettingInfo Named(string name, SettingScope scope)
    {
        if (All.FirstOrDefault(setting => setting.Scope == scope && setting.Name == name.ToLowerInvariant()) is { } found) return found;
        var names = string.Join(", ", All.Where(setting => setting.Scope == scope && setting.Kind != SettingKind.MacOnly).Select(setting => setting.Name));
        throw new Failure(scope == SettingScope.App ? $"Unknown Sparehost setting '{name}'. Settings: {names}" : $"Unknown setting '{name}'. Settings: {names}");
    }

    /// <summary>on/off (also true/false, yes/no, 1/0) for a switch, a number for memory and storage. Returns the word that is kept.</summary>
    public static string Value(string raw, SettingInfo setting)
    {
        var word = raw.ToLowerInvariant();
        if (setting.Kind is SettingKind.Memory or SettingKind.Storage)
        {
            if (int.TryParse(word.Replace("gb", "").Trim(), System.Globalization.NumberStyles.None, null, out var size) && size is >= 1 and <= 1024) return size.ToString();
            throw new Failure($"{setting.Name} takes a whole number of GB, such as 8");
        }
        if (setting.Name == "screen") return word;   // refused for every machine here, in words that say more than "on or off"
        return word switch
        {
            "on" or "true" or "yes" or "1" => "on",
            "off" or "false" or "no" or "0" => "off",
            _ => throw new Failure($"{setting.Name} takes on or off"),
        };
    }

    /// <summary>`sparehost set SETTING VALUE` (Sparehost's own) or `sparehost set NAME SETTING VALUE` (a machine's).</summary>
    public static (string? Machine, SettingInfo Setting, string Value) ParseSet(IReadOnlyList<string> words)
    {
        switch (words.Count)
        {
            case 2:
                var own = Named(words[0], SettingScope.App);
                return (null, own, Value(words[1], own));
            case 3:
                Store.ValidateName(words[0]);
                var setting = Named(words[1], SettingScope.Machine);
                return (words[0], setting, Value(words[2], setting));
            default:
                throw new Failure("Usage: sparehost set NAME SETTING on|off (a virtual machine's) or sparehost set SETTING on|off (Sparehost's). sparehost settings lists them.");
        }
    }
}
