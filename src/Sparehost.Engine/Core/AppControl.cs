namespace Sparehost.Engine;

/// <summary>
/// One app at a time, and the command line's way in: app.lock is held while the app runs, and app-control/ is its mailbox. With
/// the app open, `sparehost start NAME` starts the machine there, in a tab; a second copy of the app asks the first to show itself.
/// </summary>
public sealed class AppControl : IAsyncDisposable
{
    readonly FileLock running;
    readonly MailboxServer server;

    static string LockOf(Store store) => Path.Combine(store.Root, "app.lock");
    static string FolderOf(Store store) => Path.Combine(store.Root, "app-control");

    AppControl(FileLock running, Store store, ILibrary library, Action<string?> show, Func<bool, Task<AppUpdates>>? updates)
    {
        this.running = running;
        server = new MailboxServer(FolderOf(store), async request =>
        {
            switch (request.Action)
            {
                case "activate":
                    show(null);
                    return new Dictionary<string, string> { ["state"] = "active" };
                case "open":
                    var name = request.Arguments.GetValueOrDefault("name") ?? throw new Failure("No virtual machine named");
                    if (!store.Exists(name) || !store.Load(name).Installed) throw new Failure($"VM '{name}' does not exist or isn't set up");
                    if (request.Arguments.GetValueOrDefault("show") == "true") show(name);
                    if (request.Arguments.GetValueOrDefault("start") == "true" && library.Running(name) is null && !store.IsRunning(name)) await library.StartAsync(name);
                    var state = library.Running(name)?.State ?? (store.IsRunning(name) ? RunState.Running : RunState.Stopped);
                    return new Dictionary<string, string> { ["name"] = name, ["state"] = MachineHost.Word(state), ["pid"] = Environment.ProcessId.ToString() };
                case "updates" when updates is not null:
                    var known = await updates(request.Arguments.GetValueOrDefault("check") == "true");
                    var said = new Dictionary<string, string> { ["state"] = UpdateWords.Of(known.Stage), ["note"] = known.Text };
                    if (known.Version is { } newer) said["new-version"] = newer;
                    return said;
                default: throw new Failure("Unknown app action");
            }
        });
    }

    /// <summary>
    /// Makes this process the app; null when another one is (ask it to come forward with <see cref="ActivateAsync"/>, and end).
    /// <paramref name="show"/> brings a machine's tab to the front, or with null the app itself; it is called on any thread.
    /// <paramref name="updates"/>: for an app that updates itself its own way (Windows). It answers `sparehost updates`; with
    /// true (`--check`) it looks for a newer version first, and downloads it if updates install by themselves. A Failure it
    /// throws is said to the person.
    /// </summary>
    public static AppControl? Claim(Store store, ILibrary library, Action<string?> show, Func<bool, Task<AppUpdates>>? updates = null)
    {
        store.Prepare();
        return FileLock.Attempt(LockOf(store)) is { } running ? new AppControl(running, store, library, show, updates) : null;
    }

    public static bool IsRunning(Store store) => FileLock.IsHeld(LockOf(store));
    public static Task ActivateAsync(Store store) => Mailbox.AskAsync(FolderOf(store), "activate", null, TimeSpan.FromSeconds(5));
    internal static Task<IReadOnlyDictionary<string, string>> OpenAsync(Store store, string name, bool start, bool show, CancellationToken cancel) =>
        Mailbox.AskAsync(FolderOf(store), "open", new Dictionary<string, string> { ["name"] = name, ["start"] = start ? "true" : "false", ["show"] = show ? "true" : "false" },
            TimeSpan.FromMinutes(5), () => IsRunning(store), cancel);

    internal static Task<IReadOnlyDictionary<string, string>> UpdatesAsync(Store store, bool check) =>
        Mailbox.AskAsync(FolderOf(store), "updates", new Dictionary<string, string> { ["check"] = check ? "true" : "false" },
            check ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(10), () => IsRunning(store));

    public async ValueTask DisposeAsync() { await server.DisposeAsync(); running.Dispose(); }
}

/// <summary>What an app that updates itself its own way knows about updates.</summary>
/// <param name="Text">One sentence for the person, as Preferences shows it.</param>
/// <param name="Version">The newer version, when there is one.</param>
public sealed record AppUpdates(UpdateStage Stage, string Text, string? Version = null);

internal static class UpdateWords
{
    /// <summary>"up-to-date", "ready", ...: what `sparehost updates` calls it.</summary>
    public static string Of(UpdateStage stage) => stage switch
    {
        UpdateStage.Unavailable => "unavailable", UpdateStage.NotChecked => "not-checked", UpdateStage.UpToDate => "up-to-date", UpdateStage.Checking => "checking",
        UpdateStage.Available => "available", UpdateStage.Downloading => "downloading", UpdateStage.Ready => "ready", _ => "failed",
    };
}
