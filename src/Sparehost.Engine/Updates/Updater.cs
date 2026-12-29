using System.Security.Cryptography;

namespace Sparehost.Engine;

public enum UpdateStage
{
    /// <summary>This copy can't update itself (it wasn't installed from its package).</summary>
    Unavailable,
    NotChecked, UpToDate, Checking,
    /// <summary>There is a newer version, and it installs only if the person asks (GetUpdateAsync).</summary>
    Available,
    Downloading,
    /// <summary>Downloaded and checked: it installs when Sparehost quits.</summary>
    Ready,
    Failed,
}

/// <param name="Version">The newer version: Available, Downloading, Ready.</param>
/// <param name="Percent">Downloading only.</param>
/// <param name="Text">One sentence for the person.</param>
public sealed record UpdateState(UpdateStage Stage, string? Version, int Percent, string Text);

/// <summary>What to show once after an update: "Sparehost is updated to 0.1.1", its short list, and the page with everything.</summary>
public sealed record UpdateNews(string Version, IReadOnlyList<string> Notes, Uri Page);

/// <summary>
/// Updates as on the Mac: looks once a day, downloads quietly, installs when Sparehost quits. One per process. What it knows
/// is on disk (the settings file, and checked packages in cache/updates), so the app and the command line see the same.
/// All members may be called from any thread.
/// </summary>
public sealed class Updater : IDisposable
{
    const string FoundKey = "updateFound", NotesKey = "updateNotes", WantedKey = "updateWanted";
    static readonly TimeSpan Day = TimeSpan.FromHours(24), Hour = TimeSpan.FromHours(1);

    readonly Store store;
    readonly AppSettings settings;
    readonly IUpdateInstaller installer;
    readonly Func<UpdateSource> source;
    readonly string running, folder;
    readonly object gate = new();
    readonly CancellationTokenSource end = new();
    Timer? timer;
    DateTimeOffset notBefore;
    // What this process is doing now, or how its last try ended; null: what is on disk says it all.
    UpdateState? now;
    bool busy;

    public Updater(Store store, AppSettings settings) : this(store, settings, new DebInstaller(), () => new UpdateSource(), UpdateVersion.Running) { }

    internal Updater(Store store, AppSettings settings, IUpdateInstaller installer, Func<UpdateSource> source, string running)
    {
        (this.store, this.settings, this.installer, this.source, this.running) = (store, settings, installer, source, running);
        folder = Path.Combine(store.CacheFolder, "updates");
        settings.Changed += Tell;
    }

    // MARK: What the app shows

    /// <summary>The running version, "0.1.0".</summary>
    public string Version => running;
    /// <summary>State, a switch or the time of the last check changed. Raised on any thread.</summary>
    public event Action? Changed;
    void Tell() => Changed?.Invoke();

    /// <summary>"Check for updates automatically".</summary>
    public bool CheckAutomatically { get => settings.CheckUpdates; set => settings.CheckUpdates = value; }
    /// <summary>"Install updates automatically". Means something only while CheckAutomatically is on; turning it on before that throws Failure.</summary>
    public bool InstallAutomatically { get => settings.InstallUpdates; set => settings.InstallUpdates = value; }
    bool Quietly => settings.CheckUpdates && settings.InstallUpdates;
    public DateTimeOffset? LastCheck => settings.LastCheck;

    public UpdateState State
    {
        get
        {
            if (installer.Refusal is { } why) return new(UpdateStage.Unavailable, null, 0, why);
            lock (gate) if (now is not null) return now;
            if (Waiting() is { } ready && Installs(ready))
                return InstallProblem(ready) is { } problem ? new(UpdateStage.Failed, ready, 0, problem) : new(UpdateStage.Ready, ready, 100, $"Version {ready} will be installed when you quit Sparehost.");
            if (Found() is { } found) return new(UpdateStage.Available, found, 0, $"Version {found} is available.");
            if (LastCheck is not { } last) return new(UpdateStage.NotChecked, null, 0, "Not checked yet.");
            return new(UpdateStage.UpToDate, null, 0, $"Sparehost {running} is the newest version. Last checked {When(last.ToLocalTime(), DateTimeOffset.Now)}.");
        }
    }

    /// <summary>State in one line, for Preferences.</summary>
    public string Status => State is { Stage: UpdateStage.Available } state ? $"{state.Text} Check again to get it." : State.Text;
    /// <summary>It is looking or downloading now: Check Now has nothing to add.</summary>
    public bool Checking => State.Stage is UpdateStage.Checking or UpdateStage.Downloading;
    /// <summary>Preferences' one button: looks for a newer version; pressed again when one was found, it gets that one.</summary>
    public Task CheckAsync() => State.Stage == UpdateStage.Available ? GetUpdateAsync() : CheckNowAsync();

    /// <summary>What is new in the newer version: its short list. Empty when there is none.</summary>
    public IReadOnlyList<string> Notes => settings.Remembered(NotesKey)?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>At the first start of the version that was just installed, once; else null. Ask before Start.</summary>
    public UpdateNews? TakeNews()
    {
        if (settings.Remembered(FoundKey) != running) return null;
        var news = new UpdateNews(running, Notes, new Uri($"https://github.com/badsoorat/sparehost-ubuntu/releases/tag/v{running}"));
        settings.Remember(FoundKey, null);
        return news;
    }

    internal static string When(DateTimeOffset time, DateTimeOffset now) =>
        time.Date == now.Date ? FormattableString.Invariant($"today at {time:HH:mm}")
        : time.Date == now.Date.AddDays(-1) ? FormattableString.Invariant($"yesterday at {time:HH:mm}")
        : FormattableString.Invariant($"{time:d MMM yyyy}");

    /// <summary>The newer version the last check found.</summary>
    string? Found() => settings.Remembered(FoundKey) is { } found && UpdateVersion.IsValid(found) && UpdateVersion.IsNewer(found, running) ? found : null;
    bool Installs(string version) => Quietly || settings.Remembered(WantedKey) == version;

    // MARK: Files

    // A package gets this name only after its sum and signature were checked.
    string PackageOf(string version) => Path.Combine(folder, installer.FileName(version));
    string SignatureOf(string version) => PackageOf(version) + ".sig";
    string LogOf(string version) => Path.Combine(folder, $"install-{version}.log");

    /// <summary>The version whose package is here, checked.</summary>
    string? Waiting() => Found() is { } found && File.Exists(PackageOf(found)) && File.Exists(SignatureOf(found)) ? found : null;

    /// <summary>What the last try to install it said, if it failed.</summary>
    string? InstallProblem(string version)
    {
        string[] lines;
        try { lines = File.ReadAllLines(LogOf(version)); }
        catch (IOException) { return null; }
        if (lines.Length == 0 || lines[^1] is "exit 0" or "exit 75" || !lines[^1].StartsWith("exit ", StringComparison.Ordinal)) return null;
        if (lines[^1] is "exit 126" or "exit 127") return $"Version {version} couldn't be installed: only the person at this computer's own screen can do that.";
        const string mark = "install-update: ";
        var said = lines.LastOrDefault(line => line.StartsWith(mark, StringComparison.Ordinal))?[mark.Length..].TrimEnd('.') ?? "the installer stopped";
        return $"Version {version} couldn't be installed: {said}.";
    }

    void Tidy(string? keep)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder))
            if (Path.GetFileName(file) is var name && name != "lock" && (keep is null || !file.StartsWith(PackageOf(keep), StringComparison.Ordinal) && file != LogOf(keep)))
                File.Delete(file);
    }

    // MARK: Looking

    /// <summary>
    /// For the app, once it is up: looks now if the last look was more than a day ago, and then every 24 hours. Quiet about a
    /// network that isn't there; it tries again an hour later.
    /// </summary>
    public void Start()
    {
        if (installer.Refusal is not null) return;
        lock (gate) timer ??= new Timer(_ => _ = LookIfDueAsync(DateTimeOffset.UtcNow), null, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
    }

    internal async Task LookIfDueAsync(DateTimeOffset time)
    {
        lock (gate) if (busy || time < notBefore) return;
        // A last check in the future means the computer's clock was wrong then.
        if (!settings.CheckUpdates || LastCheck is { } last && last <= time && time - last < Day) return;
        lock (gate) notBefore = time + Hour;
        try { await LookAsync(Quietly, asked: false, end.Token); }
        catch (Exception e) when (e is Failure or OperationCanceledException or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// "Check Now". When updates install by themselves this downloads a newer version too, and returns when it is ready. Throws
    /// Failure with the words for the person (State says them as well).
    /// </summary>
    public Task CheckNowAsync(CancellationToken cancel = default) => LookAsync(Quietly, asked: true, cancel);

    /// <summary>For Available: downloads that version, to be installed when Sparehost quits, also while the switch is off.</summary>
    public async Task GetUpdateAsync(CancellationToken cancel = default) => await LookAsync(download: true, asked: true, cancel);

    async Task LookAsync(bool download, bool asked, CancellationToken cancel)
    {
        if (installer.Refusal is { } why) throw new Failure(why);
        lock (gate) { if (busy) return; busy = true; }
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel, end.Token);
        UpdateState? after = null;
        var reached = false;
        try
        {
            Show(new(UpdateStage.Checking, null, 0, "Checking…"));
            store.Prepare();
            Store.Private(folder);
            using var turn = FileLock.Attempt(Path.Combine(folder, "lock")) ?? throw new Failure("Sparehost is checking for updates already.");
            var from = source();
            var feed = await from.ReadAsync(both.Token);
            reached = true;
            settings.LastCheck = DateTimeOffset.UtcNow;
            // A version that was taken back isn't offered any longer, nor installed.
            var newer = UpdateVersion.IsNewer(feed.Version, running) ? feed.Version : null;
            settings.Remember(NotesKey, newer is null || feed.Notes.Count == 0 ? null : string.Join('\n', feed.Notes.Select(note => note.ReplaceLineEndings(" "))));
            settings.Remember(FoundKey, newer);
            Tidy(keep: newer);
            if (asked && newer is not null) File.Delete(LogOf(newer));   // the person wants another try
            if (newer is null || !download) return;
            if (!feed.Packages.TryGetValue(installer.Architecture, out var package)) throw new Failure($"Version {newer} isn't out for this kind of computer yet.");
            await FetchAsync(from, newer, package, both.Token);
            if (!Quietly) settings.Remember(WantedKey, newer);
            settings.Remember(FoundKey, newer);   // said again: another Sparehost that hears of it finds the package there now
        }
        catch (Exception e) when (e is Failure or IOException or UnauthorizedAccessException)
        {
            if (asked || reached) after = new(UpdateStage.Failed, null, 0, e.Message);
            throw e as Failure ?? new Failure($"The update couldn't be saved: {e.Message}");
        }
        finally { lock (gate) busy = false; Show(after); }
    }

    async Task FetchAsync(UpdateSource from, string version, UpdatePackage package, CancellationToken cancel)
    {
        var (file, signature) = (PackageOf(version), SignatureOf(version));
        if (File.Exists(file) && await IsAsync(package, file, cancel) && File.Exists(signature) && (await File.ReadAllBytesAsync(signature, cancel)).AsSpan().SequenceEqual(package.Signature)) return;
        File.Delete(file);
        var partial = file + ".part";
        var shown = -1;
        void Progress(long done)
        {
            var percent = (int)(done * 100 / package.Size);
            if (percent == shown) return;
            shown = percent;
            Show(new(UpdateStage.Downloading, version, percent, $"Downloading version {version}: {percent}%"));
        }
        Progress(0);
        await from.DownloadAsync(package, partial, Progress, cancel);
        try
        {
            if (!await IsAsync(package, partial, cancel)) throw new Failure("The downloaded update is damaged, so it was deleted. Try again.");
            await File.WriteAllBytesAsync(signature, package.Signature, cancel);
            await installer.CheckAsync(partial, signature, version, cancel);
        }
        catch (Failure) { File.Delete(partial); File.Delete(signature); throw; }
        File.Move(partial, file, overwrite: true);
    }

    static async Task<bool> IsAsync(UpdatePackage package, string file, CancellationToken cancel)
    {
        if (new FileInfo(file).Length != package.Size) return false;
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel)) == package.Sha256;
    }

    void Show(UpdateState? state) { lock (gate) now = state; Tell(); }

    // MARK: Installing

    /// <summary>
    /// The app calls this last of all, when its machines are off and it is about to end. Null: the update is being installed by a
    /// process that lives on. Else why nothing is installed now; a package that waits is installed at a later quit. It stops
    /// whatever this updater was doing. It works after Dispose too, so it can come when everything else is closed.
    /// </summary>
    public string? InstallAtQuit()
    {
        if (installer.Refusal is { } why) return why;
        end.Cancel();
        if (Waiting() is not { } ready || !Installs(ready)) return "No update is waiting.";
        // Those processes run the old program from the files an update replaces.
        if (store.All().FirstOrDefault(machine => store.IsRunning(machine.Name)) is { } on) return $"“{on.Name}” is on. The update installs the next time Sparehost quits.";
        if (Directory.EnumerateFiles(store.Root, "setup-*.lock").Any(FileLock.IsHeld)) return "A virtual machine is being set up. The update installs the next time Sparehost quits.";
        try { installer.Start(PackageOf(ready), SignatureOf(ready), LogOf(ready)); return null; }
        catch (Failure e) { return e.Message; }
    }

    /// <summary>Stops a download; it goes on where it stopped the next time.</summary>
    public void Dispose()
    {
        settings.Changed -= Tell;
        lock (gate) { timer?.Dispose(); timer = null; }
        end.Cancel();
    }
}
