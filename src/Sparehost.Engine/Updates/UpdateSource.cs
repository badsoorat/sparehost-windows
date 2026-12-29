using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Sparehost.Engine;

/// <summary>
/// Where updates come from: the feed's address, and reading from it. Always HTTPS, also after a redirect. Only a test feed on
/// this computer (SPAREHOST_FEED_URL with a file: address or 127.0.0.1) may be plain, and only then may its package be.
/// </summary>
internal sealed class UpdateSource
{
    public const string Usual = "https://github.com/badsoorat/sparehost-ubuntu/releases/latest/download/update.json";
    /// <summary>Nothing arrived for this long: the connection is dead.</summary>
    static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);
    const int MostFeedBytes = 1 << 20;

    readonly bool here;
    public Uri Feed { get; }

    public UpdateSource(string? feed = null)
    {
        feed ??= Environment.GetEnvironmentVariable("SPAREHOST_FEED_URL") is { Length: > 0 } other ? other : Usual;
        if (!Uri.TryCreate(feed, UriKind.Absolute, out var address)) throw new Failure("SPAREHOST_FEED_URL isn't an address.");
        Feed = address;
        here = IsHere(address);
        if (!Allows(address)) throw new Failure("Sparehost reads its updates over HTTPS only.");
    }

    static bool IsHere(Uri address) => address.IsFile && !address.IsUnc || address.Scheme == Uri.UriSchemeHttp && address.IsLoopback;
    internal bool Allows(Uri address) => address.Scheme == Uri.UriSchemeHttps || here && IsHere(address);

    public async Task<UpdateFeed> ReadAsync(CancellationToken cancel)
    {
        try
        {
            using var client = Client();
            await using var body = await OpenAsync(client, Feed, 0, cancel);
            var text = new MemoryStream();
            await CopyAsync(body.Stream, text, MostFeedBytes, null, cancel);
            return UpdateFeed.Parse(Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length));
        }
        catch (Exception e) when (Dropped(e)) { throw new Failure("Sparehost couldn't reach its releases on GitHub. Check the internet connection and try again."); }
    }

    /// <summary>
    /// The package, into <paramref name="partial"/>. What an earlier try left there is continued. Nothing here says the file is
    /// right: the caller checks its sum and its signature.
    /// </summary>
    public async Task DownloadAsync(UpdatePackage package, string partial, Action<long> progress, CancellationToken cancel)
    {
        var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have == package.Size) return;
        if (have > package.Size) have = 0;
        try
        {
            using var client = Client();
            await using var body = await OpenAsync(client, package.Address, have, cancel);
            if (body.From != have) have = 0;   // the server starts over
            var options = new FileStreamOptions { Mode = have > 0 ? FileMode.Append : FileMode.Create, Access = FileAccess.Write, Share = FileShare.Read };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var file = new FileStream(partial, options);
            await CopyAsync(body.Stream, file, package.Size - have, done => progress(have + done), cancel);
            if (file.Length != package.Size) throw new Failure("The update's download ended early. Try again to continue it.");
        }
        catch (Exception e) when (Dropped(e)) { throw new Failure("The update's download stopped. Try again to continue it."); }
    }

    static bool Dropped(Exception e) => e is HttpRequestException or HttpIOException or TimeoutException or FileNotFoundException or DirectoryNotFoundException
        or IOException { InnerException: System.Net.Sockets.SocketException };

    static HttpClient Client() => new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };

    sealed record Body(Stream Stream, long From, IDisposable? Answer) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { await Stream.DisposeAsync(); Answer?.Dispose(); }
    }

    async Task<Body> OpenAsync(HttpClient client, Uri address, long from, CancellationToken cancel)
    {
        // GitHub sends every download on to another server of its own.
        for (var hop = 0; hop < 6; hop++)
        {
            if (!Allows(address)) throw new Failure("The update's server sent Sparehost to an address that isn't safe, so it stopped.");
            if (address.IsFile)
            {
                var file = File.OpenRead(address.LocalPath);
                file.Position = Math.Min(from, file.Length);
                return new Body(file, file.Position, null);
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("Sparehost");
            if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
            var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).WaitAsync(Quiet, cancel);
            if ((int)answer.StatusCode is 301 or 302 or 303 or 307 or 308 && answer.Headers.Location is { } next)
            {
                address = new Uri(address, next);
                answer.Dispose();
                continue;
            }
            var start = answer.StatusCode switch
            {
                HttpStatusCode.OK => 0,
                HttpStatusCode.PartialContent when answer.Content.Headers.ContentRange?.From == from => from,
                _ => -1,
            };
            if (start >= 0) return new Body(await answer.Content.ReadAsStreamAsync(cancel), start, answer);
            var code = (int)answer.StatusCode;
            answer.Dispose();
            throw new Failure($"The server with Sparehost's updates answered {code}. Try again later.");
        }
        throw new Failure("The server with Sparehost's updates kept sending Sparehost elsewhere. Try again later.");
    }

    /// <summary>Never writes more than <paramref name="most"/> bytes, whatever the server sends.</summary>
    static async Task CopyAsync(Stream from, Stream to, long most, Action<long>? progress, CancellationToken cancel)
    {
        var buffer = new byte[1 << 17];
        long done = 0;
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        while (true)
        {
            quiet.CancelAfter(Quiet);
            int count;
            try { count = await from.ReadAsync(buffer, quiet.Token); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(); }
            if (count == 0) return;
            if (done + count > most) throw new Failure("The server with Sparehost's updates sent more than it should, so Sparehost stopped.");
            await to.WriteAsync(buffer.AsMemory(0, count), cancel);
            done += count;
            progress?.Invoke(done);
        }
    }
}
