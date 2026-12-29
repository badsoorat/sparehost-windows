using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// Downloads one large file from a vendor's own server into the cache, as FILE.part, then gives it its name once it was
/// checked, so a file with that name has always been checked.
///   stopped (cancelled): the .part file is deleted at once;
///   failed on its own (the network dropped): the .part file stays, and the next try continues from there (HTTP Range).
/// </summary>
public sealed class Download(string label, string item, Func<Uri, bool> allows)
{
    /// <summary>Nothing arrived for this long: the connection is dead.</summary>
    static readonly TimeSpan Quiet = TimeSpan.FromSeconds(120);

    static HttpClient Client() => new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Follows the server's redirects only while they stay where <c>allows</c> says.</summary>
    async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri address, long from, CancellationToken cancel)
    {
        for (var hop = 0; hop < 6; hop++)
        {
            if (!allows(address)) throw new Failure($"The {label} download's server sent the download to another site, so Sparehost stopped it.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("Sparehost");
            if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).WaitAsync(Quiet, cancel);
            if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                || response.Headers.Location is not { } next) return response;
            address = new Uri(address, next);
            response.Dispose();
        }
        throw new Failure($"The {label} download's server kept sending Sparehost elsewhere. Try again later.");
    }

    /// <summary>A small text file, or null when the server doesn't give it.</summary>
    public async Task<string?> TextAsync(Uri address, CancellationToken cancel)
    {
        try
        {
            using var client = Client();
            using var response = await GetAsync(client, address, 0, cancel);
            return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadAsStringAsync(cancel).WaitAsync(TimeSpan.FromSeconds(30), cancel) : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException) { return null; }
    }

    /// <summary>
    /// The file, whole and with this SHA-256 sum. <paramref name="progress"/> gets the bytes so far and in all, at every new percent.
    /// </summary>
    public async Task RunAsync(Uri address, string destination, string checksum, string badChecksum, Action<string> say, Action<long, long> progress, CancellationToken cancel)
    {
        var partial = destination + ".part";
        try
        {
            await FetchAsync(address, partial, say, progress, cancel);
            say(Say.Checking($"{label} disk"));
            if (await Sha256Async(partial, cancel) != checksum) { Files.Delete(partial); throw new Failure(badChecksum); }
            Files.Put(partial, destination);
        }
        catch (OperationCanceledException)
        {
            Files.Delete(partial);
            say($"Download stopped. Deleted the partly downloaded {item}.");
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or HttpIOException or TimeoutException or IOException { InnerException: SocketException }) { throw new Failure($"The {label} download stopped: {(e is TimeoutException ? "nothing arrived for two minutes" : e.Message.TrimEnd('.'))}. Try again to continue it."); }
        catch (UnauthorizedAccessException) { throw new Failure($"Sparehost couldn't write the {label} download to {Path.GetDirectoryName(destination)}"); }
    }

    async Task FetchAsync(Uri address, string partial, Action<string> say, Action<long, long> progress, CancellationToken cancel)
    {
        var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have > 0) say($"Resuming the {label} download…");
        using var client = Client();
        using var response = await GetAsync(client, address, have, cancel);
        long total;
        switch (response.StatusCode)
        {
            case HttpStatusCode.PartialContent:
                // "bytes 1000-1999/2000": continuing exactly where the partial file ends.
                if (response.Content.Headers.ContentRange is not { From: { } start, Length: { } length } || start != have)
                    throw new Failure($"The {label} download's server didn't continue the download where it stopped. Try again to start it over.");
                total = length;
                break;
            case HttpStatusCode.OK:
                have = 0;   // a fresh download, or a server that starts over
                total = response.Content.Headers.ContentLength ?? 0;
                break;
            case HttpStatusCode.RequestedRangeNotSatisfiable:
                // All of it was here already, only not yet checked; or it is not this file.
                if (response.Content.Headers.ContentRange?.Length == have) return;
                Files.Delete(partial);
                throw new Failure($"The partly downloaded {item} didn't match its server's file, so it was deleted. Try again.");
            default: throw new Failure($"The {label} download's server answered {(int)response.StatusCode}. Try again later.");
        }
        var options = Private.NewFile;
        options.Mode = have > 0 ? FileMode.Append : FileMode.Create;
        await using var file = File.Open(partial, options);
        await using var body = await response.Content.ReadAsStreamAsync(cancel);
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
            if (total > 0 && have * 100 / total != shown) { shown = have * 100 / total; progress(have, total); }
        }
        if (total > 0 && have != total) throw new Failure($"The {label} download ended early. Try again to continue it.");
    }

    public static async Task<string> Sha256Async(string file, CancellationToken cancel)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }
}
