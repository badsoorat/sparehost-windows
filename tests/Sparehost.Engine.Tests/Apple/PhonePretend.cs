using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Sparehost.Engine;
using Sparehost.Engine.Apple;

namespace Sparehost.Engine.Tests.Apple;

/// <summary>A PC that is only told about: its files, its variables, its processes.</summary>
sealed class PretendPc : IAppleHost
{
    public Dictionary<string, string> Texts { get; } = [];
    public Dictionary<string, string> Variables { get; } = [];
    public Dictionary<string, string> Registry { get; } = [];
    public Dictionary<string, string> OnPath { get; } = [];
    public Dictionary<string, string> Links { get; } = [];
    public Dictionary<int, string> Processes { get; } = [];
    public Dictionary<string, string> Release { get; } = [];
    public long Free { get; set; } = 500_000_000_000;

    static string Above(string path) => path[..Math.Max(0, path.LastIndexOfAny(['/', '\\']))];
    public string? Environment(string name) => Variables.GetValueOrDefault(name);
    public string HomeDirectory => "/home/you";
    public bool FileExists(string path) { lock (Texts) return Texts.ContainsKey(path) || File.Exists(path); }
    public bool DirectoryExists(string path) { lock (Texts) return Texts.Keys.Any(file => Above(file) == path); }
    public string? ReadText(string path) { lock (Texts) return Texts.GetValueOrDefault(path); }
    public void Write(string path, string text) { lock (Texts) Texts[path] = text; }
    public IReadOnlyList<string> Files(string path) { lock (Texts) return Texts.Keys.Where(file => Above(file) == path).Order().ToList(); }
    public IReadOnlyList<string> Directories(string path) { lock (Texts) return Texts.Keys.Select(Above).Where(folder => Above(folder) == path).Distinct().Order().ToList(); }
    public string ResolveLink(string path) => Links.GetValueOrDefault(path, path);
    public string? FindOnPath(string program) => OnPath.GetValueOrDefault(program);
    public string? RegistryValue(string key, string name) => Registry.GetValueOrDefault($"{key} {name}");
    public long FreeBytes(string path) => Free;
    public bool ProcessAlive(int pid, string nameContains) { lock (Processes) return Processes.TryGetValue(pid, out var name) && name.Contains(nameContains); }
    public void Kill(int pid) { lock (Processes) Processes.Remove(pid); }
    public string? KernelRelease => "7.0.0-14-generic";
    public string? OsRelease(string key) => Release.GetValueOrDefault(key);
}

/// <summary>
/// Either phone tool, in memory, with one phone. It answers in the words of the notes on the tools; every call is written down.
/// </summary>
sealed class PretendTool(PretendPc pc, bool windows) : IToolRunner
{
    public const int Emulator = 4711;
    public const string LinuxPhone = "/home/you/vphone-setup-work/devices/work", WindowsPhone = @"D:\Phones\work", WindowsInstall = @"C:\Users\you\vphone";
    const string Running = @"C:\Users\you\AppData\Roaming\vphone-windows\running\4711.json";
    readonly object gate = new();
    readonly List<ToolCommand> commands = [];

    public IReadOnlyList<ToolCommand> Commands { get { lock (gate) return [.. commands]; } }
    public string PhoneFolder => windows ? WindowsPhone : LinuxPhone;
    /// <summary>What another answer to a command is, by a word in it ("start", "-Stop", "vphone-make.ps1", "describe").</summary>
    public Dictionary<string, Func<ToolCommand, Action<string>?, CancellationToken, Task<ToolResult>>> Instead { get; } = [];
    public static ToolResult Bad(params string[] words) => new(1, [], words);

    /// <summary>A PC with the tool, its phone "work", and what the tool needs.</summary>
    public static (PretendPc Pc, PretendTool Tool) New(bool windows)
    {
        var pc = new PretendPc();
        if (windows)
        {
            pc.Variables["APPDATA"] = @"C:\Users\you\AppData\Roaming";
            pc.Variables["SystemRoot"] = @"C:\Windows";
            pc.Registry[@"Software\vphone-windows InstallDir"] = WindowsInstall;
            pc.Write(WindowsInstall + @"\vphone.ps1", "");
            pc.Write(WindowsInstall + @"\VERSION", "0.6.1\r\n");
            pc.Write(@"C:\Users\you\AppData\Roaming\vphone-windows\phones.txt", "D:\\Phones\\work\r\nD:\\Phones\\gone\r\n");
            pc.Write(WindowsPhone + @"\Disk.img", "");
            pc.Write(WindowsPhone + @"\config.plist", "<dict><key>guestProductType</key>\n\t<string>iPad16,1</string></dict>");
        }
        else
        {
            pc.OnPath["vphone"] = "/home/you/.local/bin/vphone";
            pc.OnPath["git"] = "/usr/bin/git";
            pc.Links["/home/you/.local/bin/vphone"] = "/home/you/vphone-linux/vphone";
            pc.Write(LinuxPhone + "/.create-state", "restored\nbooted\n");
            pc.Write(LinuxPhone + "/cid", "7\n");
            pc.Write("/home/you/vphone-setup-work/devices/half/.create-state", "restored\n");
        }
        return (pc, new PretendTool(pc, windows));
    }

    public bool IsOn => pc.ProcessAlive(Emulator, "qemu-system");
    public void TurnOn(int vsock = 4456)
    {
        lock (pc.Processes) pc.Processes[Emulator] = "qemu-system-aarch64";
        if (windows) pc.Write(Running, $$"""{"Pid":4711,"Control":50100,"Vsock":{{vsock}},"Qmp":4455,"VM":"D:/Phones/work","NoBar":false,"Smp":8,"Started":"639000000000000000"}""");
    }
    public void TurnOff() => pc.Kill(Emulator);

    public async Task<ToolResult> RunAsync(ToolCommand command, Action<string>? line = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        lock (gate) commands.Add(command);
        foreach (var (word, other) in Instead)
            if (command.Arguments.Any(argument => argument == word || argument.EndsWith('\\' + word))) return await other(command, line, cancel);
        var words = command.Arguments;
        if (words.Contains("describe")) return new(0, ["v0.9.1"], []);
        if (words.Contains("-Command")) return new(0, ["NVIDIA GeForce RTX 3060 Ti"], []);
        if (words[0] == "status") return new(0, [IsOn ? "work running (QEMU pid 4711), vsock CID 7" : "work stopped, vsock CID 7"], []);
        if (words[0] == "stop" || words.Contains("-Stop")) { TurnOff(); return new(0, [], []); }
        TurnOn();
        return new(0, ["started"], []);
    }
}

/// <summary>A phone's control service on this computer, for tests: the CONNECT line, then one HTTP request a connection.</summary>
sealed class PretendPhone : IAsyncDisposable
{
    readonly Socket listener;
    readonly CancellationTokenSource end = new();
    readonly Task serving;
    readonly object gate = new();
    string text = "copied long before";
    int count = 5;

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"phone-{Guid.NewGuid():N}"[..20] + ".sock");
    public int Port { get; }
    public string Health { get; set; } = """{"status":"ok","name":"vphoned","api_version":1,"ios":"27.0.1","capabilities":["touch","clipboard"]}""";
    public List<string> Requests { get; } = [];
    public string Text { get { lock (gate) return text; } }
    public void Copy(string words) { lock (gate) (text, count) = (words, count + 1); }

    public PretendPhone(bool port = false)
    {
        listener = port ? new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(port ? new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0) : new UnixDomainSocketEndPoint(Path));
        listener.Listen(8);
        if (port) Port = ((System.Net.IPEndPoint)listener.LocalEndPoint!).Port;
        serving = ServeAsync();
    }

    async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var stream = new NetworkStream(await listener.AcceptAsync(end.Token), ownsSocket: true);
                try { await AnswerAsync(stream); } catch (IOException) { }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    async Task AnswerAsync(Stream stream)
    {
        async Task<string> LineAsync()
        {
            var (line, one) = (new StringBuilder(), new byte[1]);
            while (await stream.ReadAsync(one, end.Token) == 1 && one[0] != '\n') line.Append((char)one[0]);
            return line.ToString().TrimEnd('\r');
        }
        if (await LineAsync() != "CONNECT 1339") return;
        await stream.WriteAsync("OK 1073741824\n"u8.ToArray());
        var first = await LineAsync();
        var length = 0;
        while (await LineAsync() is { Length: > 0 } header)
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[15..]);
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, end.Token);
        lock (gate) Requests.Add($"{first[..first.LastIndexOf(' ')]} {Encoding.UTF8.GetString(body)}".Trim());
        var answer = Encoding.UTF8.GetBytes(first.StartsWith("GET /v1/health") ? Health : Call(JsonNode.Parse(body)!));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {answer.Length}\r\n\r\n"));
        await stream.WriteAsync(answer);
    }

    string Call(JsonNode request)
    {
        lock (gate)
            switch ((string)request["method"]!)
            {
                case "clipboard.get": return new JsonObject { ["result"] = new JsonObject { ["text"] = text, ["has_text"] = true, ["change_count"] = count } }.ToJsonString();
                case "clipboard.set": (text, count) = ((string)request["params"]!["text"]!, count + 1); return """{"result":{}}""";
                default: return """{"error":{"code":"not_found","message":"no such method","hint":"methods.list"}}""";
            }
    }

    public async ValueTask DisposeAsync() { end.Cancel(); listener.Dispose(); await serving; File.Delete(Path); }
}

/// <summary>This computer's clipboard, for tests.</summary>
sealed class PretendClipboard : IHostClipboard
{
    public event Action? Copied;
    public string? Text { get; private set; }
    public List<string> Written { get; } = [];
    public int Reads { get; private set; }
    public void Copy(string? text) { Text = text; Copied?.Invoke(); }
    public Task<ClipboardContent?> ReadAsync(CancellationToken cancel = default) { Reads++; return Task.FromResult<ClipboardContent?>(new(Text, null)); }
    public Task WriteAsync(ClipboardContent content, CancellationToken cancel = default) { lock (Written) Written.Add(content.Text!); Text = content.Text; return Task.CompletedTask; }
}
