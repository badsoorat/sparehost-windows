using System.Text.Json.Nodes;

namespace Sparehost.Engine;

/// <summary>Sparehost's own settings, in the same settings.json, under the Mac app's keys.</summary>
public sealed class AppSettings(Store store) : IDisposable
{
    readonly SettingsFile file = new(store);

    /// <summary>A setting changed, here or in another process (`sparehost set`). Raised on any thread.</summary>
    public event Action? Changed { add => file.Changed += value; remove => file.Changed -= value; }

    public bool CheckUpdates { get => IsOn("check-updates"); set => Set("check-updates", value); }
    /// <summary>Turning it on while CheckUpdates is off throws Failure: Sparehost installs only what it checked for.</summary>
    public bool InstallUpdates { get => IsOn("install-updates"); set => Set("install-updates", value); }
    public bool AskBeforeClosingTab { get => IsOn("ask-before-closing-tab"); set => Set("ask-before-closing-tab", value); }
    public bool ToolbarInFullScreen { get => IsOn("toolbar-in-full-screen"); set => Set("toolbar-in-full-screen", value); }

    /// <summary>By the command line's name.</summary>
    public bool IsOn(string name)
    {
        var setting = SettingsCatalog.Named(name, SettingScope.App);
        return file.Bool(setting.Key) ?? setting.Fallback;
    }

    public void Set(string name, bool on)
    {
        var setting = SettingsCatalog.Named(name, SettingScope.App);
        if (setting.Name == "install-updates" && on && !CheckUpdates)
            throw new Failure("Turn check-updates on first: Sparehost installs updates only when it checks for them.");
        file.Set(setting.Key, on);
    }

    /// <summary>When Sparehost last looked for an update.</summary>
    public DateTimeOffset? LastCheck
    {
        get => file.Text("SULastCheckTime") is { } text && DateTimeOffset.TryParse(text, out var time) ? time : null;
        set => file.Set("SULastCheckTime", value?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
    }

    /// <summary>
    /// For an app that updates itself its own way (Windows): the newer version its last look found, null when there is none, so
    /// `sparehost updates` can say it while the app is closed. A version this one has reached meanwhile counts as none.
    /// </summary>
    public string? UpdateFound
    {
        get => file.Text("updateFound") is { } found && UpdateVersion.IsValid(found) && UpdateVersion.IsNewer(found, UpdateVersion.Running) ? found : null;
        set => file.Set("updateFound", value);
    }

    /// <summary>Anything small the app remembers between runs (a window's size, Home's order), under a key of its own.</summary>
    public string? Remembered(string key) => file.Text(key);
    public void Remember(string key, string? value) => file.Set(key, value is null ? null : JsonValue.Create(value));

    public void Dispose() => file.Dispose();
}
