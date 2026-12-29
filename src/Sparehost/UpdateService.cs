using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Org.BouncyCastle.Security;
using Sparehost.Engine;
using Velopack;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.NuGet;
using Velopack.Sources;

namespace Sparehost;

/// <summary>
/// Updates as on the Mac and Ubuntu: looks once a day, downloads quietly, installs when Sparehost quits, and never starts the app
/// again by itself. The two switches and what is known are in the engine's settings, so `sparehost set` and the app agree.
/// Velopack does the work, and SignedSource lets only updates reach it that Sparehost's maker signed for this computer. Releases come from GitHub; SPAREHOST_UPDATE_URL (a folder or an address) is for tests.
/// </summary>
public static class UpdateService
{
    const string Releases = "https://github.com/badsoorat/sparehost-windows";
    const string WantedKey = "updateWanted";   // the same key as in the engine's Updater
    static readonly TimeSpan Day = TimeSpan.FromHours(24), Hour = TimeSpan.FromHours(1);

    static readonly Store store = new();
    static readonly AppSettings settings = new(store);
    static readonly Lazy<UpdateManager> manager = new(() => new UpdateManager(new SignedSource(Source(), VelopackLocator.Current)));
    static readonly CancellationTokenSource end = new();
    static readonly object gate = new();
    static Timer? timer;
    static SynchronizationContext? window;
    static DateTimeOffset notBefore;
    static bool busy;
    // What is being done now, or how the last try ended; null: what is known says it all.
    static string? now;
    static VelopackAsset? package;
    static bool packageRead;
    static Task<string?>? reading;

    static IUpdateSource Source() => Environment.GetEnvironmentVariable("SPAREHOST_UPDATE_URL") switch
    {
        null or "" => new GithubSource(Releases, null, false),
        var test when Directory.Exists(test) => new SimpleFileSource(new DirectoryInfo(test)),
        var test => new SimpleWebSource(test),
    };

    // MARK: What the app shows

    /// <summary>Status, ReadyVersion or a switch changed. Raised on the window's thread once CheckIfDue was called there.</summary>
    public static event Action? Changed;
    static void Tell()
    {
        if (window is { } its) its.Post(_ => Changed?.Invoke(), null);
        else Changed?.Invoke();
    }
    static void Show(string? text) { lock (gate) now = text; Tell(); }

    /// <summary>The running version, "0.1.0".</summary>
    public static string Version => AppVersion.Text;

    /// <summary>The version that is downloaded, checked and installed when Sparehost quits; else null.</summary>
    public static string? ReadyVersion => Package() is { } waiting && Installs(waiting.Version.ToString()) ? waiting.Version.ToString() : null;

    /// <summary>One plain sentence for Settings.</summary>
    public static string Status
    {
        get
        {
            if (!manager.Value.IsInstalled) return "This copy of Sparehost wasn't installed with its Setup file, so it can't update itself.";
            var waiting = ReadyVersion;   // first, as it may find that the update can't be used, and says so in "now"
            lock (gate) if (now is not null || !packageRead) return now ?? "Checking…";
            if (waiting is { } ready) return $"Version {ready} will be installed when you quit Sparehost.";
            if (settings.UpdateFound is { } found) return $"Version {found} is available. Check again to get it.";
            if (settings.LastCheck is not { } last) return "Not checked yet.";
            return $"Sparehost {Version} is the newest version. Last checked {When(last.ToLocalTime(), DateTimeOffset.Now)}.";
        }
    }

    static string When(DateTimeOffset time, DateTimeOffset now) =>
        time.Date == now.Date ? FormattableString.Invariant($"today at {time:HH:mm}")
        : time.Date == now.Date.AddDays(-1) ? FormattableString.Invariant($"yesterday at {time:HH:mm}")
        : FormattableString.Invariant($"{time:d MMM yyyy}");

    static bool Quietly => settings.CheckUpdates && settings.InstallUpdates;
    static bool Installs(string version) => Quietly || settings.Remembered(WantedKey) == version;

    /// <summary>
    /// The newer version's package, if it is on this computer. Its signature and identity are checked again here, as it may
    /// have been downloaded days ago. A version that was taken back since isn't used. The window's thread doesn't wait for the
    /// check: it gets null, and Changed once the answer is there.
    /// </summary>
    static VelopackAsset? Package()
    {
        var read = Read();
        if (SynchronizationContext.Current is null) read.GetAwaiter().GetResult();
        lock (gate) return packageRead && package is { } waiting && waiting.Version.ToString() == settings.UpdateFound ? waiting : null;
    }

    /// <summary>
    /// Finds and checks the package, once. Reading its 80 MB takes a moment, so it is never done on the window's thread: the
    /// keyboard hook runs there, and typing would stall on the whole computer. The answer is what was wrong with it, or null.
    /// </summary>
    static Task<string?> Read()
    {
        lock (gate) return reading ??= Task.Run(() =>
        {
            VelopackAsset? found = null;
            string? wrong = null;
            try
            {
                found = manager.Value.IsInstalled ? manager.Value.UpdatePendingRestart : null;
                if (found is not null && !StillGood(found, out wrong)) found = null;
            }
            catch (Exception e) { (found, wrong) = (null, $"The update didn't work: {e.Message}"); }
            lock (gate) { (package, packageRead) = (found, true); if (wrong is not null) now = wrong; }
            Tell();
            return wrong;
        });
    }

    /// <summary>The same once more: a package was downloaded, or is about to be installed.</summary>
    static async Task<string?> ReadAgainAsync()
    {
        await Read().ConfigureAwait(false);
        lock (gate) (reading, packageRead) = (null, false);
        return await Read().ConfigureAwait(false);
    }

    static bool StillGood(VelopackAsset package, out string? wrong)
    {
        wrong = null;
        var file = Path.Combine(VelopackLocator.Current.PackagesDir!, package.FileName);
        try
        {
            // It was signed when it was downloaded. If it isn't any more, it was changed since.
            wrong = UpdateCheck.IsSigned(file, file + ".sig") ? UpdateCheck.WhatIsWrong(file, package.Version, VelopackLocator.Current) : UpdateCheck.Changed;
            if (wrong is null) return true;
            File.Delete(file);
            File.Delete(file + ".sig");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // in use: not now, but maybe next time
        return false;
    }

    // MARK: Looking

    /// <summary>
    /// For the app, once its window is up: looks now if the last look was more than a day ago, and then every 24 hours. Quiet
    /// about a network that isn't there; it tries again an hour later.
    /// </summary>
    public static void CheckIfDue()
    {
        lock (gate)
        {
            window ??= SynchronizationContext.Current;
            if (timer is not null || !manager.Value.IsInstalled) return;
            timer = new Timer(_ => _ = LookIfDueAsync(DateTimeOffset.UtcNow), null, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
        }
        settings.Changed += Tell;
    }

    static async Task LookIfDueAsync(DateTimeOffset time)
    {
        try
        {
            lock (gate) if (busy || time < notBefore) return;
            // A last check in the future means the computer's clock was wrong then.
            if (!settings.CheckUpdates || settings.LastCheck is { } last && last <= time && time - last < Day) return;
            lock (gate) notBefore = time + Hour;
            await LookAsync(Quietly, asked: false);
        }
        catch (Exception e) when (e is Failure or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Settings' button. When updates install by themselves this downloads a newer version too. When they don't, the first press
    /// only looks, and a second one gets the version it found. It never throws: Status says how it went.
    /// </summary>
    public static Task CheckNowAsync() => LookAsync(Quietly || settings.UpdateFound is not null, asked: true);

    static async Task LookAsync(bool download, bool asked)
    {
        if (!manager.Value.IsInstalled) return;
        lock (gate) { if (busy) return; busy = true; }
        await Task.Run(() => LookNowAsync(download, asked)).ConfigureAwait(false);   // off the window's thread, as in Read
    }

    static async Task LookNowAsync(bool download, bool asked)
    {
        string? after = null;
        var reached = false;
        try
        {
            Show("Checking…");
            await Read().ConfigureAwait(false);   // not while the files it looks at are being replaced
            var update = await manager.Value.CheckForUpdatesAsync().ConfigureAwait(false);
            reached = true;
            settings.LastCheck = DateTimeOffset.UtcNow;
            var newer = update?.TargetFullRelease.Version.ToString();
            settings.UpdateFound = newer;
            if (update is null || !download) return;
            var shown = -1;
            void Progress(int percent)
            {
                if (percent == shown) return;
                shown = percent;
                Show($"Downloading version {newer}: {percent}%");
            }
            Progress(0);
            // SignedSource checks everything about the file, and Velopack its size and checksum once more. Only then it gets its name.
            await manager.Value.DownloadUpdatesAsync(update, Progress, end.Token).ConfigureAwait(false);
            if (!Quietly) settings.Remember(WantedKey, newer);
            after = await ReadAgainAsync().ConfigureAwait(false);   // it is on this computer now
        }
        catch (OperationCanceledException) when (end.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (!asked && !reached) return;
            after = e switch
            {
                ChecksumFailedException => UpdateCheck.Damaged,
                AcquireLockFailedException => "Sparehost is checking for updates already.",
                Failure => e.Message,
                HttpRequestException or TaskCanceledException => "Sparehost couldn't reach its releases on GitHub. Check the internet connection and try again.",
                _ => $"The update didn't work: {e.Message}",
            };
        }
        finally { lock (gate) busy = false; Show(after); }
    }

    // MARK: Installing

    /// <summary>
    /// Whether a machine is on or being made, or another Sparehost program runs from this folder (it may use another data
    /// folder). It goes by the locks that are held, not by the machines that can be listed: one with a damaged machine.json may
    /// be on too. It throws when it can't tell, and then nothing is installed.
    /// </summary>
    static bool IsAnythingOn()
    {
        var locks = Directory.EnumerateDirectories(store.MachinesFolder)
            .SelectMany(folder => Directory.EnumerateFiles(folder, Path.GetFileName(store.RuntimeLock("any"))))
            .Concat(Directory.EnumerateFiles(store.Root, "setup-*.lock"));
        foreach (var path in locks)
        {
            // Not IsHeld, which takes a lock that it may not open for a free one.
            using var free = FileLock.Attempt(path);
            if (free is null) return true;
        }
        var ours = Path.GetFullPath(VelopackLocator.Current.RootAppDir!).TrimEnd('\\') + '\\';
        foreach (var name in new[] { "Sparehost", "sparehost.com", "sparehost-cli" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                    if (process.Id != Environment.ProcessId && Path.GetFullPath(process.MainModule!.FileName).StartsWith(ours, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// The app calls this last of all, when its machines are off and it is about to end. If an update waits, Velopack's own
    /// program installs it once this process has ended (it waits a minute at most), and starts nothing afterwards.
    /// </summary>
    public static void ApplyAtQuit()
    {
        try
        {
            end.Cancel();
            // The signature is checked once more right before installing. The window and its keyboard hook are gone, so waiting is fine.
            if (manager.Value.IsInstalled) Task.Run(ReadAgainAsync).GetAwaiter().GetResult();
            if (ReadyVersion is null || Package() is not { } ready) return;
            // Installing ends every program that runs from Sparehost's folder: a machine started in a terminal, or one being made.
            if (IsAnythingOn()) return;
            manager.Value.WaitExitThenApplyUpdates(ready, silent: true, restart: false);
        }
        catch (Exception) { }   // the package stays, and is installed at a later quit
    }
}

/// <summary>
/// Lets an update through only if Sparehost's maker signed it (beside "PACKAGE.nupkg" the release has "PACKAGE.nupkg.sig") and
/// it is what the list says it is. The checks have to be here, inside the download. As soon as a package has its name, and
/// before DownloadUpdatesAsync returns, Velopack takes a new Update.exe out of it, so checking afterwards would be too late.
/// </summary>
sealed class SignedSource(IUpdateSource from, IVelopackLocator installed) : IUpdateSource
{
    public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        var feed = await from.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease).ConfigureAwait(false);
        // Whole packages only. One that Velopack puts together from smaller parts has no signature of its own.
        feed.Assets = feed.Assets.Where(asset => asset.Type == VelopackAssetType.Full).ToArray();
        return feed;
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset asset, string localFile, Action<int> progress, CancellationToken cancel = default)
    {
        if (asset.Size > UpdateCheck.Largest) throw new Failure(UpdateCheck.TooLarge);
        // localFile is "PACKAGE.nupkg.partial"; the signature stays beside the package under its final name.
        var signature = Path.ChangeExtension(localFile, ".sig");
        foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(localFile)!, "*.sig")) File.Delete(old);
        try
        {
            // Damage is looked for first: a damaged file has no fitting signature either, but trying again helps then.
            await FetchAsync(logger, asset, localFile, asset.Size, progress, cancel).ConfigureAwait(false);
            if (!await UpdateCheck.IsWholeAsync(localFile, asset, cancel).ConfigureAwait(false)) throw new Failure(UpdateCheck.Damaged);
            try { await FetchAsync(logger, asset with { FileName = asset.FileName + ".sig" }, signature, UpdateCheck.LargestSignature, _ => { }, cancel).ConfigureAwait(false); }
            // No answer from the network says nothing about the update. Anything else means that the release has no signature for it.
            catch (Exception e) when (e is not (OperationCanceledException or HttpRequestException { StatusCode: not HttpStatusCode.NotFound })) { File.Delete(signature); }
            if (!UpdateCheck.IsSigned(localFile, signature)) throw new Failure(UpdateCheck.NotSigned);
            if (UpdateCheck.WhatIsWrong(localFile, asset.Version, installed) is { } wrong) throw new Failure(wrong);
        }
        catch (Failure)
        {
            File.Delete(localFile);
            File.Delete(signature);
            throw;
        }
    }

    /// <summary>Velopack writes down whatever a server sends, without end. This stops it once the file is larger than it may be.</summary>
    async Task FetchAsync(IVelopackLogger logger, VelopackAsset asset, string file, long most, Action<int> progress, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        bool IsOver() => new FileInfo(file) is { Exists: true } its && its.Length > most;
        await using (new Timer(_ => { if (IsOver()) stop.Cancel(); }, null, 200, 200).ConfigureAwait(false))
        {
            try { await from.DownloadReleaseEntry(logger, asset, file, progress, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancel.IsCancellationRequested) { throw new Failure(UpdateCheck.Damaged); }
        }
        if (IsOver()) throw new Failure(UpdateCheck.Damaged);
    }
}

/// <summary>What must be true of an update's file, and the sentence for each thing that isn't.</summary>
static class UpdateCheck
{
    public const string Damaged = "The downloaded update is damaged, so it was deleted. Try again.";
    public const string Changed = "The downloaded update was changed on this computer, so it was deleted. Check again to get it.";
    public const string NotSigned = "The downloaded update isn't signed by Sparehost's maker, so it was deleted.";
    public const string TooLarge = "The update is far larger than Sparehost can be, so it wasn't downloaded.";
    const string OtherComputer = "The downloaded update is for another kind of computer, so it was deleted.";
    const string NotNewer = "The downloaded update isn't newer than this Sparehost, so it was deleted.";

    public const long Largest = 500_000_000;   // an update is about 80 MB, and checking its signature takes that much memory
    public const long LargestSignature = 1000;

    /// <summary>The size and checksum in the list. A list without this checksum is left to Velopack, which has an older one too.</summary>
    public static async Task<bool> IsWholeAsync(string file, VelopackAsset asset, CancellationToken cancel)
    {
        await using var stream = File.OpenRead(file);
        return stream.Length == asset.Size && (string.IsNullOrEmpty(asset.SHA256)
            || Convert.ToHexString(await SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false)).Equals(asset.SHA256, StringComparison.OrdinalIgnoreCase));
    }

    static readonly Lazy<Ed25519PublicKeyParameters> key = new(() =>
    {
        using var text = new StreamReader(typeof(UpdateCheck).Assembly.GetManifestResourceStream("update-key.pem")!);
        var pem = text.ReadToEnd();
        return (Ed25519PublicKeyParameters)PublicKeyFactory.CreateKey(Convert.FromBase64String(pem[PemEncoding.Find(pem).Base64Data]));
    });

    /// <summary>
    /// The same Ed25519 signature as on the Mac and Ubuntu: Sparkle's sign_update makes it over the whole file, and the public key
    /// is packaging/update-key.pem. .NET has no Ed25519 of its own, so Bouncy Castle checks it.
    /// </summary>
    public static bool IsSigned(string package, string signatureFile)
    {
        try
        {
            if (new FileInfo(package).Length > Largest || new FileInfo(signatureFile).Length > LargestSignature) return false;
            var signature = Convert.FromBase64String(File.ReadAllText(signatureFile));
            var bytes = File.ReadAllBytes(package);
            return signature.Length == Ed25519.SignatureSize && key.Value.Verify(Ed25519.Algorithm.Ed25519, null, bytes, 0, bytes.Length, signature, 0);
        }
        catch (Exception e) when (e is FileNotFoundException or FormatException) { return false; }
    }

    /// <summary>
    /// What a signed file says about itself; null if it is Sparehost, in this version, newer than the installed one and for this
    /// kind of computer. The signature alone doesn't say so: everything Sparehost ever released is signed with the same key, and
    /// the list, which isn't signed, could give any of it a new name.
    /// </summary>
    public static string? WhatIsWrong(string package, SemanticVersion version, IVelopackLocator installed)
    {
        ZipPackage its;
        try { its = new ZipPackage(package); }
        catch (Exception e) when (e is not (IOException or UnauthorizedAccessException)) { return Other(version); }   // no package at all
        if (its.Id != installed.AppId || its.Version != version) return Other(version);
        if (installed.CurrentlyInstalledVersion is not { } running || version <= running) return NotNewer;
        // The channel is the kind of computer the package was built for (scripts/build-setup.ps1).
        return its.Channel is { } channel && channel == installed.Channel ? null : OtherComputer;
    }
    static string Other(SemanticVersion version) => $"The downloaded update isn't version {version} of Sparehost, so it was deleted.";
}
