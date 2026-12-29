namespace Sparehost.Engine.Apple;

public enum FeatureState
{
    /// <summary>The code is there. It was never run against the real tool.</summary>
    Built,
    /// <summary>The tool does it by itself and has no switch for it.</summary>
    AlwaysOn,
    /// <summary>Only a part, or not on every PC.</summary>
    Part,
    None,
}

/// <param name="Name">"Clipboard", "Sound", ...</param>
/// <param name="Words">One short line for a person.</param>
public sealed record AppleFeature(string Name, FeatureState State, string Words);

/// <summary>What a macOS or an iPhone machine has and hasn't, for the machine's page, and why a setting is refused.</summary>
public static class AppleFeatures
{
    const string Reims = "reims-ctl";
    static string Phones => OperatingSystem.IsWindows() ? "vphone-windows" : "vphone-linux";

    static readonly string[] OnMac = ["camera", "memory", "microphone", "sound", "storage"], OnIPhone = ["clipboard", "memory"];

    public static IReadOnlyList<AppleFeature> Of(GuestOS os, HostInfo host) => os switch
    {
        GuestOS.MacOS =>
        [
            new("Clipboard", FeatureState.None, $"{Reims} has no clipboard sharing."),
            new("Sound", FeatureState.Built, "On or off. Applies the next time it starts."),
            new("Microphone", FeatureState.Built, "Off until you turn it on. Applies the next time it starts."),
            new("Camera", FeatureState.Built, "Off until you turn it on. Applies at once."),
            new("Setup", FeatureState.Part, "The download and the machine are made by themselves. Apple's installer needs you."),
            new("Memory", FeatureState.Built, "Applies the next time it starts."),
            new("Processors", FeatureState.Built, "Applies the next time it starts."),
            new("Storage", FeatureState.Built, "Can be raised later. macOS then needs three commands typed inside it."),
        ],
        GuestOS.IOS =>
        [
            new("Clipboard", FeatureState.Built, "Text only, both ways. Off until you turn it on."),
            new("Sound", FeatureState.AlwaysOn, $"Always on: {IPhoneKind.ToolName(host)} has no switch for it."),
            new("Microphone", FeatureState.None, $"The sound device {IPhoneKind.ToolName(host)} gives a phone has no input."),
            new("Camera", FeatureState.None, $"{IPhoneKind.ToolName(host)} has no camera."),
            host.IsWindows ? new("Setup", FeatureState.Built, "Sparehost has vphone-windows make a new phone, or links one you made.")
                : new("Setup", FeatureState.None, "vphone-linux asks for an administrator's password in a terminal, so you make the phone there and link it here."),
            new("Memory", FeatureState.Built, "At least 8 GB. Applies the next time it starts."),
            new("Processors", FeatureState.Built, "Applies the next time it starts."),
            new("Storage", FeatureState.None, host.IsWindows ? "vphone-windows makes every phone with 64 GB." : "Chosen in vphone-linux when the phone is made."),
        ],
        _ => [],
    };

    /// <summary>Why a macOS or an iPhone machine doesn't have that setting; null when it does. In the words of `sparehost set`.</summary>
    public static string? Refusal(string setting, GuestOS os)
    {
        if (os == GuestOS.IOS)
            return OnIPhone.Contains(setting) ? null : setting switch
            {
                Switches.Sound => $"An iPhone's sound is always on: {Phones} has no switch for it.",
                Switches.Microphone => $"An iPhone here has no microphone: the sound device {Phones} gives it has no input.",
                Switches.Camera => $"An iPhone here has no camera: {Phones} has none.",
                "storage" => OperatingSystem.IsWindows() ? "An iPhone's storage can't be changed: vphone-windows makes every phone with 64 GB." : "An iPhone's storage can't be changed here: it is chosen in vphone-linux when the phone is made.",
                _ => $"An iPhone in Sparehost has: {string.Join(", ", OnIPhone)}.",
            };
        return OnMac.Contains(setting) ? null
            : setting == Switches.Clipboard ? $"A macOS machine has no shared clipboard: {Reims} has no clipboard sharing."
            : $"A macOS machine in Sparehost has: {string.Join(", ", OnMac)}.";
    }
}
