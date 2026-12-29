using Sparehost.Engine;
using Sparehost.Engine.Apple;

namespace Sparehost.Engine.Tests.Apple;

/// <summary>A PC that is only told about.</summary>
sealed class PretendMacPc(string home) : IAppleHost
{
    public HashSet<string> Files { get; } = [];
    public Dictionary<string, string> Variables { get; } = [];
    public Dictionary<string, string> OnPath { get; } = [];
    public Dictionary<string, string> Texts { get; } = [];
    public HashSet<int> Alive { get; } = [];
    public long Free { get; set; } = 500_000_000_000;

    public string? Environment(string name) => Variables.GetValueOrDefault(name);
    public string HomeDirectory => home;
    public bool FileExists(string path) => Files.Contains(path);
    public bool DirectoryExists(string path) => false;
    public string? ReadText(string path) => Texts.GetValueOrDefault(path);
    public IReadOnlyList<string> Directories(string path) => [];
    public string? FindOnPath(string program) => OnPath.GetValueOrDefault(program);
    public string? RegistryValue(string key, string name) => null;
    public long FreeBytes(string path) => Free;
    public bool ProcessAlive(int pid, string nameContains) => nameContains == "qemu" && Alive.Contains(pid);
    public void Kill(int pid) => Alive.Remove(pid);
    public string? KernelRelease { get; set; } = "7.2.0-10-generic";
    public string? OsRelease(string key) => null;
}

/// <summary>reims-ctl in memory: one list of machines, every call written down. Answers can be swapped, by verb.</summary>
sealed class PretendReimsCtl : IToolRunner
{
    readonly object gate = new();
    readonly List<ToolCommand> commands = [];
    public Dictionary<string, (string State, string Folder, string? Why)> Machines { get; } = [];
    public Dictionary<string, Func<ToolCommand, ToolResult>> Instead { get; } = [];
    /// <summary>These commands never end by themselves.</summary>
    public HashSet<string> Hangs { get; } = [];
    /// <summary>A polite stop waits for this, as for a macOS that takes its time.</summary>
    public Task ShutsDown { get; set; } = Task.CompletedTask;

    public IReadOnlyList<ToolCommand> Commands { get { lock (gate) return [.. commands]; } }
    public IReadOnlyList<string> Calls => Commands.Select(one => string.Join(' ', one.Arguments)).ToList();
    /// <summary>Without the questions, which are asked again and again.</summary>
    public IReadOnlyList<string> Changes => Calls.Where(call => call is not ("list --json" or "--version" or "doctor")).ToList();
    public void Be(string vm, string state, string? why = null) { lock (gate) Machines[vm] = (state, Machines.GetValueOrDefault(vm).Folder ?? "", why); }

    public async Task<ToolResult> RunAsync(ToolCommand command, Action<string>? line = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        Func<ToolCommand, ToolResult>? other;
        lock (gate) { commands.Add(command); other = Instead.GetValueOrDefault(command.Arguments[0]); }
        if (Hangs.Contains(command.Arguments[0])) await Task.Delay(Timeout.Infinite, cancel);
        if (command.Arguments is ["stop", _]) await ShutsDown.WaitAsync(cancel);
        ToolResult result;
        if (other is not null) result = other(command); else lock (gate) result = Answer(command.Arguments);
        foreach (var text in result.Output.Concat(result.Errors)) line?.Invoke(text);
        return result;
    }

    static ToolResult Good(params string[] lines) => new(0, lines, []);
    public static ToolResult Bad(string words, int code = 1) => new(code, [], ["reims-ctl: " + words]);

    ToolResult Answer(IReadOnlyList<string> words)
    {
        var vm = words.Count > 1 ? words[1] : "";
        bool known = Machines.TryGetValue(vm, out var it), on = it.State is "running" or "paused";
        switch (words[0])
        {
            case "--version": return Good("reims-ctl 2026-12-28.5b25cbd (5b25cbd3506452db2c25e554fe6e84d7135b5726)");
            case "doctor": return new(1, ["ok   host: pretend", "FAIL usb: no rule"], []);
            case "list":
                return Good(System.Text.Json.JsonSerializer.Serialize(Machines.Select(pair => new Dictionary<string, object?>
                    { ["name"] = pair.Key, ["dir"] = pair.Value.Folder, ["state"] = pair.Value.State, ["pid"] = null, ["why"] = pair.Value.Why }.Where(one => one.Key != "why" || one.Value is not null).ToDictionary())));
            case "create":
                if (known) return Bad($"a VM named {vm} already exists");
                Machines[vm] = ("stopped", words[3], null);
                return Good($"{vm}: downloading the image: 37% of 850 MB, about 2 min left", $"{vm}: done", $"created {vm} in {words[3]}");
            case var _ when !known: return Bad($"no VM named {vm}");
            case "start":
                if (on) return Bad($"{vm} already runs (pid 7)");
                Machines[vm] = ("running", it.Folder, null);
                return Good($"{vm}: running, pid 7");
            case "stop": Machines[vm] = ("stopped", it.Folder, null); return Good($"{vm}: stopped");
            case "eject": return Good($"{vm}: the installer goes at the next start");
            case "resize": return Good($"{vm}: grown", "diskutil one", "diskutil two", "diskutil three");
            case "delete":
                if (on) return Bad($"{vm} is running (pid 7): stop it first");
                if (!words.Contains("--yes")) return Good("nothing deleted");
                Machines.Remove(vm);
                return Good();
            default: return Good($"{vm}: saved");
        }
    }
}
