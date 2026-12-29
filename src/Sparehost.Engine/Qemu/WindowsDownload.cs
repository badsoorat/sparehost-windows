using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// Microsoft's download of a Windows 11 disc. Microsoft makes a link for each person, good for 24 hours, on its own page; the
/// person copies that link from the page (`--iso-url`). Only Microsoft's own servers are used, and the disc is checked against
/// the sums that page lists.
/// </summary>
public static partial class WindowsDownload
{
    internal const string LinkExpired = "Microsoft's link has run out (it works for 24 hours). Get a new one on Microsoft's page, then try again.";
    /// <summary>About what a disc weighs (26H2: 8.5 GB), for the space it needs before the link says so exactly.</summary>
    public const long TypicalBytes = 8_530_000_000;
    /// <summary>Nothing arrived for this long: the connection is dead.</summary>
    static readonly TimeSpan Quiet = TimeSpan.FromSeconds(120);

    /// <summary>Where Microsoft gives the disc for this processor, and lists the sums of all of them.</summary>
    public static Uri Page(bool arm64) => new($"https://www.microsoft.com/software-download/windows11{(arm64 ? "arm64" : "")}");

    /// <summary>Over a secure connection, on one of Microsoft's own servers.</summary>
    internal static bool IsMicrosofts(Uri address) =>
        address.Scheme == "https" && address.Host.ToLowerInvariant() is var host && (host == "microsoft.com" || host.EndsWith(".microsoft.com", StringComparison.Ordinal));

    /// <summary>A link to a Windows disc on Microsoft's own download servers.</summary>
    internal static bool IsDisc(Uri address) => IsMicrosofts(address) && address.AbsolutePath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Microsoft's file names say the processor ("Win11_26H2_English_Arm64.iso", "..._x64.iso"): the other one's disc is refused
    /// before 8 GB are downloaded. Null when the name says nothing; the disc itself is read later.
    /// </summary>
    internal static string? ProblemByName(Uri address, bool arm64)
    {
        var name = Path.GetFileNameWithoutExtension(address.AbsolutePath);
        var other = name.EndsWith(arm64 ? "x64" : "arm64", StringComparison.OrdinalIgnoreCase);
        return other ? new WindowsImage([], arm64 ? "x64" : "arm64", null, null).Problem(arm64) : null;
    }

    /// <summary>Its name in the cache: "Windows-Win11_26H2_English_Arm64.iso".</summary>
    internal static string CacheName(Uri address)
    {
        var name = Path.GetFileNameWithoutExtension(address.AbsolutePath);
        var safe = string.Concat(name.Take(80).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_'));
        return $"Windows-{(safe.Length == 0 ? "Windows11" : safe)}.iso";
    }

    /// <summary>The SHA-256 sums a text lists: 64 hex digits, each once, in lower case.</summary>
    internal static IReadOnlyList<string> Checksums(string text) => [.. Sum().Matches(text).Select(match => match.Value.ToLowerInvariant()).Distinct()];
    [GeneratedRegex("(?<![0-9A-Za-z])[0-9A-Fa-f]{64}(?![0-9A-Za-z])")] private static partial Regex Sum();

    /// <summary>The disc in the cache: there already, or downloaded (or continued) and checked. It comes with its lock, so no other setup deletes it meanwhile.</summary>
    internal static async Task<(string File, IDisposable Turn)> GetAsync(string link, HostServices host, Action<string> say, CancellationToken cancel)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var address) || !IsDisc(address)) throw new Failure("Sparehost only downloads Windows from Microsoft's own servers.");
        var arm64 = host.Info.IsArm64;
        if (ProblemByName(address, arm64) is { } wrong) throw new Failure(wrong);
        var cache = host.Store.CacheFolder;
        Private.Folder(cache);
        var file = Path.Combine(cache, CacheName(address));
        FileLock? turn;
        var waiting = false;
        while ((turn = FileLock.Attempt(file + ".lock")) == null)
        {
            if (!waiting) say("Waiting for the other setup's download of Windows…");
            waiting = true;
            await Task.Delay(2000, cancel);
        }
        try
        {
            if (File.Exists(file))
            {
                try { WindowsImage.ReadDisc(file, arm64); say("Using the cached Windows disc."); return (file, turn); }
                catch (Failure) { Files.Delete(file); }
            }
            // What is already here needs no more room.
            var have = File.Exists(file + ".part") ? new FileInfo(file + ".part").Length : 0;
            if (ResourcePlan.DiskRefusal(GuestOS.Windows, host.Info, DiskSpace.Free(cache), Math.Max(0, TypicalBytes - have)) is { } refusal) throw new Failure(refusal);
            say("Downloading Windows from Microsoft…");
            var page = await new Download("Windows", "Windows disc", IsMicrosofts).TextAsync(Page(arm64), cancel);
            await RunAsync(address, file, page == null ? [] : Checksums(page), IsMicrosofts, say, cancel);
            // One that can't be used here isn't kept: it is 8 GB.
            try { WindowsImage.ReadDisc(file, arm64); } catch (Failure) { Files.Delete(file); throw; }
            return (file, turn);
        }
        catch { turn.Dispose(); throw; }
    }

    /// <summary>
    /// The file, whole and with one of these sums. As Download does it: stopped, the part that came is deleted; when the network
    /// dropped it stays, and the next try continues from there. (Download itself wants one sum, known before.)
    /// </summary>
    internal static async Task RunAsync(Uri address, string destination, IReadOnlyList<string> sums, Func<Uri, bool> allows, Action<string> say, CancellationToken cancel)
    {
        var partial = destination + ".part";
        try
        {
            await FetchAsync(address, partial, allows, say, cancel);
            // The page may list no sums one day; the disc is still read before use, and it came from Microsoft over a secure connection.
            if (sums.Count == 0) say("Microsoft's page listed no checksums; the disc's own contents are checked instead.");
            else
            {
                say(Say.Checking("Windows disc"));
                if (!sums.Contains(await Download.Sha256Async(partial, cancel))) { Files.Delete(partial); throw new Failure("The download didn't match any checksum on Microsoft's page, so it was deleted. Try again."); }
            }
            Files.Put(partial, destination);
        }
        catch (OperationCanceledException)
        {
            Files.Delete(partial);
            say("Download stopped. Deleted the partly downloaded Windows disc.");
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or HttpIOException or TimeoutException)
        {
            throw new Failure($"The Windows download stopped: {(e is TimeoutException ? "nothing arrived for two minutes" : e.Message.TrimEnd('.'))}. Try again to continue it.");
        }
    }

    static async Task FetchAsync(Uri address, string partial, Func<Uri, bool> allows, Action<string> say, CancellationToken cancel)
    {
        var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have > 0) say("Resuming the Windows download…");
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };
        using var answer = await GetAsync(client, address, have, allows, cancel);
        long total;
        switch ((int)answer.StatusCode)
        {
            case 206 when answer.Content.Headers.ContentRange is { From: { } start, Length: { } length } && start == have: total = length; break;
            case 200: have = 0; total = answer.Content.Headers.ContentLength ?? 0; break;
            case 416 when answer.Content.Headers.ContentRange?.Length == have: return;   // all of it was here already, only not yet checked
            case 206 or 416:
                Files.Delete(partial);
                throw new Failure("The partly downloaded Windows disc didn't match its server's file, so it was deleted. Try again.");
            case >= 400 and < 500: throw new Failure(LinkExpired);
            case var status: throw new Failure($"The Windows download's server answered {status}. Try again later.");
        }
        var options = Private.NewFile;
        options.Mode = have > 0 ? FileMode.Append : FileMode.Create;
        await using var file = File.Open(partial, options);
        await using var body = await answer.Content.ReadAsStreamAsync(cancel);
        var buffer = new byte[1 << 18];
        var shown = -1L;
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        while (true)
        {
            int count;
            quiet.CancelAfter(Quiet);
            try { count = await body.ReadAsync(buffer, quiet.Token); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(); }
            if (count == 0) break;
            await file.WriteAsync(buffer.AsMemory(0, count), cancel);
            have += count;
            if (total > 0 && have * 100 / total != shown) { shown = have * 100 / total; say(Say.Downloading("Windows", have, total)); }
        }
        if (total > 0 && have != total) throw new Failure("The Windows download ended early. Try again to continue it.");
    }

    /// <summary>Follows the server's redirects only while they stay with Microsoft.</summary>
    static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri address, long from, Func<Uri, bool> allows, CancellationToken cancel)
    {
        for (var hop = 0; hop < 6; hop++)
        {
            if (!allows(address)) throw new Failure("The Windows download's server sent the download to another site, so Sparehost stopped it.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("Sparehost");
            if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
            var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).WaitAsync(Quiet, cancel);
            if ((int)answer.StatusCode is not (301 or 302 or 303 or 307 or 308) || answer.Headers.Location is not { } next) return answer;
            address = new Uri(address, next);
            answer.Dispose();
        }
        throw new Failure("The Windows download's server kept sending Sparehost elsewhere. Try again later.");
    }
}
