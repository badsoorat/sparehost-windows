using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Windows.UI;

namespace Sparehost;

/// <summary>
/// Words, icons and colours that more than one screen shows. The words are the Ubuntu app's; buttons and titles have one capital,
/// as Windows writes them.
/// </summary>
public static class Words
{
    public static string Title(Machine machine) => machine.Title;

    /// <summary>What a machine is called until it gets a name of its own.</summary>
    public static string Usual(GuestOS os, string? device = null) => os switch
    {
        GuestOS.Ubuntu => "Ubuntu",
        GuestOS.Windows => "Windows 11",
        GuestOS.Android => device?.Contains("Tablet", StringComparison.OrdinalIgnoreCase) == true ? "Android tablet" : "Android phone",
        GuestOS.IOS => device?.StartsWith("iPad", StringComparison.Ordinal) == true ? "iPad" : "iPhone",
        _ => "macOS",
    };

    /// <summary>What this machine is called without a name of its own.</summary>
    public static string Unnamed(Machine machine)
    {
        var plain = machine.Clone();
        plain.DisplayName = null;
        return Title(plain);
    }

    /// <summary>"Ubuntu 26.04 LTS", "Android 14", "Windows 11"; the system alone before its version is known.</summary>
    public static string Version(Machine machine) => machine.VersionTitle ?? System(machine.Guest);

    public static string System(GuestOS os) => os switch
    {
        GuestOS.MacOS => "macOS", GuestOS.Windows => "Windows 11", GuestOS.IOS => "iOS", GuestOS.Android => "Android", _ => "Ubuntu",
    };

    /// <summary>What the person picks in New virtual machine: an iPhone, not its iOS.</summary>
    public static string Kind(GuestOS os) => os == GuestOS.IOS ? "iPhone" : System(os);

    /// <summary>macOS and iPhone run in the window of someone else's tool: there is no screen here to show or press.</summary>
    public static bool HasOwnWindow(GuestOS os) => os is GuestOS.MacOS or GuestOS.IOS;

    /// <summary>The name of that tool.</summary>
    public static string Tool(GuestOS os) => os == GuestOS.MacOS ? MacOffer.Tool : IPhoneKind.ToolName(HostInfo.Current);

    /// <summary>The system as a sentence names it: "Windows", not "Windows 11".</summary>
    public static string Short(GuestOS os) => os == GuestOS.Windows ? "Windows" : System(os);

    public static string State(LibraryEntry entry) => entry.State switch
    {
        EntryState.Running => "Running",
        EntryState.Starting => "Starting…",
        EntryState.Stopping => "Shutting down…",
        EntryState.RunningElsewhere => "Running from the command line",
        EntryState.SettingUp => "Setting up",
        _ => entry.Machine.Installed ? "Off" : "Not set up yet",
    };

    /// <summary>Generic pictures from Windows' own icon font, never a maker's logo: those are trademarks.</summary>
    public static string Icon(GuestOS os) => os switch
    {
        GuestOS.Ubuntu => "\uE943",    // code, in brackets
        GuestOS.Windows => "\uE7F4",   // a monitor
        GuestOS.Android or GuestOS.IOS => "\uE8EA",   // a phone
        _ => "\uE7F8",                 // a laptop
    };

    /// <summary>The colours of a machine's card while there is no picture of its screen, and of its tab's small square.</summary>
    public static Color[] Colors(GuestOS os) => os switch
    {
        GuestOS.Ubuntu => [Rgb(0x2C001E), Rgb(0x77216F), Rgb(0xE95420)],
        GuestOS.Windows => [Rgb(0x0B2C6B), Rgb(0x2A6FDB), Rgb(0x8FD0FF)],
        GuestOS.Android => [Rgb(0x0E3B2E), Rgb(0x1F7A4F), Rgb(0x8BD4A6)],
        _ => [Rgb(0x2B2B30), Rgb(0x5A5A66), Rgb(0xA0A0AE)],
    };

    static Color Rgb(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    public static string Gb(long bytes)
    {
        var value = Math.Max(bytes, 0) / 1e9;
        return value is > 0 and < 10 ? FormattableString.Invariant($"{value:0.#} GB") : $"{Math.Round(value)} GB";
    }

    /// <summary>What the engine's catalog says a kind of machine has; none for one that has no settings here.</summary>
    static IEnumerable<SettingInfo> Settings(GuestOS os) => SettingsCatalog.Of(os);

    /// <summary>The switches a kind of machine has on its toolbar, in order.</summary>
    public static IReadOnlyList<string> Switches(GuestOS os) => [.. Settings(os).Where(setting => setting.Kind == SettingKind.Switch).Select(setting => setting.Name)];

    /// <summary>The ones changed inside the system, so only while it runs.</summary>
    public static IReadOnlyList<string> InsideSwitches(GuestOS os) => [.. Settings(os).Where(setting => setting.Kind == SettingKind.Guest).Select(setting => setting.Name)];

    public static (string Title, string Icon) Switch(string name) => name switch
    {
        Engine.Switches.Clipboard => ("Sync clipboard", "\uE77F"),
        Engine.Switches.Sound => ("Sound", "\uE767"),
        Engine.Switches.Microphone => ("Microphone", "\uE720"),
        Engine.Switches.Camera => ("Camera", "\uE722"),
        Engine.Switches.Passwordless => ("Sign in without a password", "\uE8D7"),
        Engine.Switches.Awake => ("Keep awake", "\uE706"),
        _ => (SettingsCatalog.Named(name, SettingScope.Machine).Title, "\uE713"),
    };

    /// <summary>What a switch says under its title in Settings.</summary>
    public static string Explain(string name, GuestOS os) => (name, os) switch
    {
        (Engine.Switches.Clipboard, GuestOS.Android or GuestOS.IOS) => "Copy text on this computer or the phone, paste it on the other. Pictures and files don't cross.",
        (Engine.Switches.Clipboard, GuestOS.Windows) => "Copy on this computer or in the virtual machine, paste in the other",
        (Engine.Switches.Clipboard, _) => "Copy on this computer or in Ubuntu, paste in the other. Text and pictures.",
        (Engine.Switches.Sound, _) => "Plays through this computer's speakers",
        (Engine.Switches.Microphone, GuestOS.Android) => "Apps on the phone hear this computer's microphone",
        (Engine.Switches.Microphone, GuestOS.Windows) => "Apps in the virtual machine hear this computer's microphone",
        (Engine.Switches.Microphone, GuestOS.MacOS) => "Apps in macOS hear this computer's microphone",
        (Engine.Switches.Microphone, _) => "Hears this computer's microphone, for meetings and dictation",
        (Engine.Switches.Camera, GuestOS.MacOS) => "Apps in macOS see this computer's camera",
        (Engine.Switches.Camera, _) => "Apps on the phone see this computer's camera",
        _ => SettingsCatalog.Detail(name, os)?.TrimEnd('.') ?? "",
    };
}
