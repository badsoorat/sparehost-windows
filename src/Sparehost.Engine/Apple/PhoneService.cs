using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Apple;

/// <summary>
/// The way to a phone's control service. It is always on this computer: a port of 127.0.0.1 or a socket file. There is no way
/// to name another computer here.
/// </summary>
internal sealed partial record PhoneLine
{
    readonly int port;
    readonly string? socket;
    /// <summary>Linux: whose program must be listening at the socket file.</summary>
    readonly uint owner;
    PhoneLine(int port, string? socket, uint owner = 0) => (this.port, this.socket, this.owner) = (port, socket, owner);

    public static PhoneLine Port(int port) => new(port, null);
    public static PhoneLine Socket(string path) => Socket(path, OperatingSystem.IsLinux() ? geteuid() : 0);
    internal static PhoneLine Socket(string path, uint owner) => new(0, path, owner);

    public async Task<Stream> ConnectAsync(CancellationToken cancel)
    {
        var line = socket is null ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await line.ConnectAsync(socket is null ? new IPEndPoint(IPAddress.Loopback, port) : new UnixDomainSocketEndPoint(socket), cancel);
            if (socket is not null && OperatingSystem.IsLinux() && Listener(line) is var user && user != owner && user != 0)
                throw new IOException($"another user of this PC is listening at {socket}, so Sparehost doesn't use it");
            return new NetworkStream(line, ownsSocket: true);
        }
        catch { line.Dispose(); throw; }
    }

    /// <summary>
    /// Whose program listens at the other end. The tool's folder is in /tmp, where another user of a shared PC could have made it
    /// first and then read what is copied. Asked of the connection itself, before a word is sent: the owner of a file can change after a look.
    /// </summary>
    static uint Listener(Socket line)
    {
        const int SolSocket = 1, PeerCredentials = 17;   // struct ucred: process, user, group
        var who = new byte[12];
        return line.GetRawSocketOption(SolSocket, PeerCredentials, who) == who.Length ? BitConverter.ToUInt32(who, 4) : uint.MaxValue;
    }

    [System.Runtime.InteropServices.LibraryImport("libc")] private static partial uint geteuid();

    public override string ToString() => socket ?? $"127.0.0.1:{port}";
}

/// <summary>What the phone's service says about itself.</summary>
internal sealed record PhoneHealth(string Status, string Name, string Version, string? Ios, IReadOnlyList<string>? Capabilities)
{
    public bool IsReady => Status == "ok";
    /// <summary>Null when it is the service this code was written for.</summary>
    public string? Problem => Name != "vphoned" ? $"something else answers where the phone's control service should be (“{Name}”)."
        : Version != "1" ? $"the phone's control service speaks version {Version}; Sparehost knows version 1." : null;
    /// <summary>A service that lists nothing is taken at its word when it is asked.</summary>
    public bool Can(string capability) => Capabilities is null || Capabilities.Contains(capability);
}

/// <summary>The control service inside a phone (vphoned), which both tools put there.</summary>
internal interface IPhoneService
{
    Task<PhoneHealth> HealthAsync(CancellationToken cancel = default);
    /// <summary>One call. Throws Failure with the service's own words when it refuses, and when it can't be reached.</summary>
    Task<JsonElement> CallAsync(string method, JsonObject? parameters = null, CancellationToken cancel = default);
}

/// <summary>
/// The real one. A connection starts with the line "CONNECT 1339", is answered "OK ...", and then takes one HTTP request.
/// </summary>
internal sealed class PhoneService : IPhoneService, IDisposable
{
    readonly HttpClient http;

    public PhoneService(PhoneLine line) : this(line.ConnectAsync) { }

    internal PhoneService(Func<CancellationToken, Task<Stream>> connect) => http = new(new SocketsHttpHandler
    {
        // No proxy: these words never leave this computer. No reuse: the service takes one request a connection.
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (_, cancel) =>
        {
            var stream = await connect(cancel);
            try { await GreetAsync(stream, cancel); return stream; }
            catch { await stream.DisposeAsync(); throw; }
        },
    })
    {
        BaseAddress = new("http://localhost/"), Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16 << 20,
    };

    static async Task GreetAsync(Stream stream, CancellationToken cancel)
    {
        await stream.WriteAsync("CONNECT 1339\n"u8.ToArray(), cancel);
        var answer = new StringBuilder();
        var one = new byte[1];   // byte by byte: what follows the line belongs to HTTP
        while (await stream.ReadAsync(one, cancel) == 1 && one[0] != '\n' && answer.Length < 200) answer.Append((char)one[0]);
        if (answer.ToString().Trim() is var words && words != "OK" && !words.StartsWith("OK ", StringComparison.Ordinal))
            throw new IOException(words.Length == 0 ? "the phone isn't listening yet" : $"the phone's line answered “{words}”");
    }

    async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.ConnectionClose = true;
        if (body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString()));
            request.Content.Headers.ContentType = new("application/json");
        }
        try
        {
            using var response = await http.SendAsync(request, cancel);
            using var answer = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancel));
            return answer.RootElement.Clone();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or SocketException || e is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            throw new Failure($"The phone's control service doesn't answer: {(e is OperationCanceledException ? "it took too long" : e.InnerException?.Message ?? e.Message)}");
        }
    }

    public async Task<PhoneHealth> HealthAsync(CancellationToken cancel = default) => Health(await SendAsync(HttpMethod.Get, "v1/health", null, cancel));

    public async Task<JsonElement> CallAsync(string method, JsonObject? parameters = null, CancellationToken cancel = default) =>
        Result(await SendAsync(HttpMethod.Post, "v1/rpc", new JsonObject { ["method"] = method, ["params"] = parameters ?? [], ["id"] = 1 }, cancel));

    internal static PhoneHealth Health(JsonElement answer)
    {
        string? Word(string key) => answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;
        return new(Word("status") ?? "", Word("name") ?? "", Word("api_version") ?? "", Word("ios"),
            answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("capabilities", out var all) && all.ValueKind == JsonValueKind.Array ? all.EnumerateArray().Select(one => one.ToString()).ToList() : null);
    }

    /// <summary>{"result": ...}, or {"error": {code, message, hint}} as a Failure.</summary>
    internal static JsonElement Result(JsonElement answer)
    {
        if (answer.ValueKind == JsonValueKind.Object)
        {
            if (answer.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                throw new Failure($"The phone refused: {(error.TryGetProperty("message", out var message) ? message.ToString() : error.ToString())}");
            if (answer.TryGetProperty("result", out var result)) return result;
        }
        throw new Failure("The phone's control service gave an answer Sparehost doesn't know.");
    }

    public void Dispose() => http.Dispose();
}
