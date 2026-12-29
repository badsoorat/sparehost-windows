using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Sparehost.Engine.Android;

/// <summary>
/// Google's Android files on this computer: the emulator and the Androids. They are in the folder Android Studio uses
/// (~/Android/Sdk, on Windows %LOCALAPPDATA%\Android\Sdk), so what is there already isn't downloaded again and an agreement given there counts. Everything comes from
/// Google's own server to this computer; none of it is part of Sparehost.
/// </summary>
public static partial class AndroidSdk
{
    /// <summary>SPAREHOST_ANDROID_SDK if set (tests use it), else Android Studio's own folder.</summary>
    public static string Root => Environment.GetEnvironmentVariable("SPAREHOST_ANDROID_SDK") is { Length: > 0 } test ? Path.GetFullPath(test)
        : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Android", "Sdk");

    /// <summary>
    /// A folder with an Android Emulator somebody got for themselves (SPAREHOST_ANDROID_EMULATOR), used in place of Google's
    /// download: the only way on an Arm computer, for which Google offers none.
    /// </summary>
    public static string? OwnEmulator => Environment.GetEnvironmentVariable("SPAREHOST_ANDROID_EMULATOR") is { Length: > 0 } folder ? Path.GetFullPath(folder) : null;
    public static string EmulatorFolder => OwnEmulator ?? Path.Combine(Root, "emulator");
    public static string EmulatorProgram => Path.Combine(EmulatorFolder, OperatingSystem.IsWindows() ? "emulator.exe" : "emulator");

    public static string Folder(AndroidPackage package) => Path.Combine(Root, package.Folder);
    /// <summary>Every package of Google's carries this file; Sparehost moves a package into place only once it is whole.</summary>
    public static bool IsHere(AndroidPackage package) => File.Exists(Path.Combine(Folder(package), "source.properties"));

    // MARK: Google's lists

    /// <summary>Compressed on the way only for the lists: a zip file asked for from its middle must come as it is.</summary>
    static HttpClient Client(DecompressionMethods compressed = DecompressionMethods.None) => new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = compressed, ConnectTimeout = TimeSpan.FromSeconds(30) })
    {
        Timeout = Timeout.InfiniteTimeSpan, DefaultRequestHeaders = { { "User-Agent", "Sparehost" } },
    };

    public static async Task<AndroidPackages> PackagesAsync(bool arm64, CancellationToken cancel = default)
    {
        using var client = Client(DecompressionMethods.All);
        async Task<AndroidPackages> ListAsync(string name)
        {
            var address = new Uri(AndroidEmulator.Repository, name);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            try { return AndroidEmulator.Parse(await client.GetStringAsync(address, limit.Token), new Uri(address, "."), arm64, OperatingSystem.IsWindows()); }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
            {
                throw new Failure("Google's list of Android versions couldn't be read. Check the internet connection and try again.");
            }
        }
        var tools = ListAsync(AndroidEmulator.ToolsList);
        var images = ListAsync(AndroidEmulator.ImagesList);
        await Task.WhenAll(tools, images);
        return (await tools).With(await images);
    }

    /// <summary>Everything of Google's this Android needs, here or not, in the order it is downloaded. adb comes from Ubuntu; on Windows it is a package of Google's too.</summary>
    public static IReadOnlyList<AndroidPackage> Needed(AndroidVersion version, AndroidPackages packages, bool windows) =>
    [
        .. OwnEmulator is not null ? Array.Empty<AndroidPackage>() : [packages.Find("emulator") ?? throw new Failure(AndroidKind.NoEmulator(windows))],
        .. windows ? [packages.Find("platform-tools") ?? throw new Failure("Google's list has no Android tools for this computer right now. Try again later.")] : Array.Empty<AndroidPackage>(),
        version.Package,
    ];
    public static IReadOnlyList<AndroidPackage> Missing(AndroidVersion version, AndroidPackages packages, bool windows) => Needed(version, packages, windows).Where(package => !IsHere(package)).ToList();

    // MARK: Google's terms

    static string LicenseFile(string id) => Path.Combine(Root, "licenses", id);

    public static bool Agreed(AndroidPackages packages, string id) =>
        packages.Licenses.TryGetValue(id, out var text) && AndroidEmulator.Agreed(text, AndroidFolder.Text(LicenseFile(id)) ?? "");

    /// <summary>The names of the terms still to agree to, in the order the packages come.</summary>
    public static IReadOnlyList<string> Terms(IEnumerable<AndroidPackage> needed, AndroidPackages packages) =>
        needed.Select(package => package.License).Distinct().Where(id => !Agreed(packages, id)).ToList();

    /// <summary>
    /// The person clicked Agree under these texts. Only the New dialog calls this: a program can't agree for them, so the
    /// command line has no way to.
    /// </summary>
    public static void Agree(IEnumerable<string> ids, AndroidPackages packages)
    {
        Directory.CreateDirectory(Path.Combine(Root, "licenses"));
        foreach (var id in ids)
        {
            // The name comes from Google's list and becomes a file's name.
            if (!LicensePattern().IsMatch(id) || !packages.Licenses.TryGetValue(id, out var text) || Agreed(packages, id)) continue;
            var file = LicenseFile(id);
            File.WriteAllText(file + ".part", (AndroidFolder.Text(file) ?? "") + "\n" + AndroidEmulator.LicenseMark(text));
            Files.Put(file + ".part", file);
        }
    }

    [GeneratedRegex("^[a-z0-9-]+$")] private static partial Regex LicensePattern();

    // MARK: Downloading

    /// <summary>
    /// Downloads and unpacks Google's packages, one bar for all of them. Each file is checked against its size and checksum in
    /// Google's list before it is unpacked, and a package goes to its place only whole.
    /// </summary>
    public static async Task InstallAsync(IReadOnlyList<AndroidPackage> packages, Action<string> say, CancellationToken cancel)
    {
        var work = Path.Combine(Root, ".sparehost");
        Store.Private(work);
        // One at a time: another setup may be getting the same files.
        var gate = FileLock.Attempt(Path.Combine(work, "lock"));
        if (gate is null) say("Waiting for the other setup's download of Android…");
        while (gate is null) { await Task.Delay(1000, cancel); gate = FileLock.Attempt(Path.Combine(work, "lock")); }
        using var held = gate;

        var left = packages.Where(package => !IsHere(package)).ToList();
        long total = left.Sum(package => package.File.Bytes), before = 0;
        var shown = -1L;
        using var client = Client();
        foreach (var package in left)
        {
            var zip = Path.Combine(work, package.File.Sha1 + ".zip");
            var start = before;
            await DownloadAsync(client, package.File, zip, done =>
            {
                var percent = (start + done) * 100 / Math.Max(1, total);
                if (percent == shown) return;
                shown = percent;
                say(Say.Downloading("Android", start + done, total));
            }, cancel);
            before += package.File.Bytes;
            say(Say.Installing("Android"));
            try { await UnpackAsync(zip, package, work, cancel); }
            finally { Files.Delete(zip); }
        }
    }

    /// <summary>One file into <paramref name="zip"/>, going on where an earlier try stopped. A stopped download is deleted, a broken one kept.</summary>
    internal static async Task DownloadAsync(HttpClient client, GoogleFile file, string zip, Action<long> progress, CancellationToken cancel)
    {
        if (!AndroidEmulator.IsGoogles(file.Address)) throw new Failure("Google's list names another site, so Sparehost stopped.");
        if (File.Exists(zip) && await IsWholeAsync(zip, file, cancel)) return;
        var partial = zip + ".part";
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try { await FetchAsync(client, file, partial, progress, cancel); break; }
                // A connection that breaks is picked up again; only one that stays broken is the person's to see.
                catch (Exception e) when (attempt < 5 && !cancel.IsCancellationRequested && e is HttpRequestException or HttpIOException or TimeoutException) { await Task.Delay(attempt * 2000, cancel); }
                catch (Exception e) when (e is HttpRequestException or HttpIOException or TimeoutException)
                {
                    throw new Failure("The Android download stopped: the connection to Google broke. Try again to continue it.");
                }
                catch (InvalidDataException) { throw new Failure("Google's server sent something Sparehost can't read. Try again later."); }
                catch (IOException e) { throw new Failure($"The Android download couldn't be written to the disk: {e.Message}"); }
            }
            if (!await IsWholeAsync(partial, file, cancel))
            {
                Files.Delete(partial);
                throw new Failure("A file from Google wasn't what its list says, so Sparehost deleted it. Try again.");
            }
            Files.Put(partial, zip);
        }
        catch (OperationCanceledException) { Files.Delete(partial); throw; }
    }

    static async Task FetchAsync(HttpClient client, GoogleFile file, string partial, Action<long> progress, CancellationToken cancel)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        void StillThere() => quiet.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            StillThere();
            await using var to = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            if (to.Length > file.Bytes) to.SetLength(0);
            if (to.Length == file.Bytes) return;
            using var request = new HttpRequestMessage(HttpMethod.Get, file.Address);
            if (to.Length > 0) request.Headers.Range = new RangeHeaderValue(to.Length, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
            if (response.StatusCode == HttpStatusCode.OK) to.SetLength(0);
            else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != to.Length)
                throw new Failure($"Google's server answered {(int)response.StatusCode}. Try again later.");
            to.Position = to.Length;
            await using var body = await response.Content.ReadAsStreamAsync(quiet.Token);
            var buffer = new byte[1 << 18];
            while (true)
            {
                StillThere();
                var count = await body.ReadAsync(buffer, quiet.Token);
                if (count == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, count), cancel);
                if (to.Position > file.Bytes) return;   // more than the list says: the check refuses it
                progress(to.Position);
            }
            if (to.Position < file.Bytes) throw new TimeoutException();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(); }
    }

    /// <summary>Google's lists give SHA-1 sums, over https; there is no newer kind in them.</summary>
    static async Task<bool> IsWholeAsync(string path, GoogleFile file, CancellationToken cancel)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return stream.Length == file.Bytes && Convert.ToHexStringLower(await SHA1.HashDataAsync(stream, cancel)) == file.Sha1;
    }

    internal static async Task UnpackAsync(string zip, AndroidPackage package, string work, CancellationToken cancel)
    {
        var fresh = Path.Combine(work, $"unpack-{Guid.NewGuid():N}");
        try
        {
            // Keeps each file's "may be run" mark, and refuses names that would land outside the folder.
            try { await ZipFile.ExtractToDirectoryAsync(zip, fresh, cancel); }
            catch (Exception e) when (e is IOException or InvalidDataException) { throw new Failure("Unpacking Android failed. Check the free disk space and try again."); }
            string whole = Path.Combine(fresh, package.Top), place = Folder(package);
            if (!File.Exists(Path.Combine(whole, "source.properties"))) throw new Failure("Google's file didn't hold what it should. Try again later.");
            Directory.CreateDirectory(Path.GetDirectoryName(place)!);
            // Something unfinished is there, not a package of Google's: kept beside it, never deleted.
            if (Directory.Exists(place)) Directory.Move(place, $"{place}-old-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            await MoveAsync(whole, place, cancel);
        }
        finally { if (Directory.Exists(fresh)) Files.DeleteFolder(fresh); }
    }

    /// <summary>Windows can't move a folder while its virus scan reads a program in it, which it does right after unpacking.</summary>
    static async Task MoveAsync(string from, string to, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Move(from, to); return; }
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 60 && (e is IOException or UnauthorizedAccessException)) { }
            await Task.Delay(500, cancel);
        }
    }

    // MARK: Programs

    /// <summary>What Google's programs find their files by.</summary>
    internal static Dictionary<string, string> Surroundings() => new() { ["ANDROID_HOME"] = Root, ["ANDROID_SDK_ROOT"] = Root };

    /// <summary>Runs a program to its end, with what it printed. After <paramref name="seconds"/> it is ended (adb can wait for ever); its status is then -1.</summary>
    internal static async Task<(int Status, string Text)> RunAsync(string program, IEnumerable<string> arguments, double seconds, CancellationToken cancel = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var start = new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var (key, value) in Surroundings()) start.Environment[key] = value;
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
            process.StandardInput.Close();
            var words = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            await errors;
            return (process.ExitCode, (await words).Trim());
        }
        catch (Win32Exception) { return (-1, ""); }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            cancel.ThrowIfCancellationRequested();
            return (-1, "");
        }
    }
}

/// <summary>adb, talking to one phone.</summary>
public sealed class AdbLine(string program, string serial)
{
    public string Program => program;
    public string Serial => serial;
    public Task<(int Status, string Text)> ShellAsync(string command, double seconds = 30, CancellationToken cancel = default) =>
        AndroidSdk.RunAsync(program, ["-s", serial, "shell", command], seconds, cancel);
}
