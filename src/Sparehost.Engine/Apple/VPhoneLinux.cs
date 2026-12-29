using System.Text.RegularExpressions;

namespace Sparehost.Engine.Apple;

/// <summary>vphone-linux: a command, `vphone`, in a checkout the person built. It makes its phones itself, in a terminal.</summary>
internal sealed partial class VPhoneLinux(IToolRunner runner, IAppleHost host) : VPhoneTool(runner, host)
{
    /// <summary>What a person runs in the tool's folder, because it asks for an administrator's password.</summary>
    public static readonly IReadOnlyList<string> MakingCommands = ["./setup/setup.sh", "./setup/create-vm.sh"];

    public override string Name => "vphone-linux";
    public override string Page => "https://github.com/YahiaAngelo/vphone-linux";
    public override string TestedWith => "v0.9.1";
    protected override Version Oldest => new(0, 9, 1);
    public override bool StopsAtOnce => true;

    public override string? Find()
    {
        if (Host.Environment(Override) is { } own) return Host.FileExists(own) ? own : null;
        var local = In(Host.HomeDirectory, ".local", "bin", "vphone");
        return Host.FindOnPath("vphone") ?? (Host.FileExists(local) ? local : null);
    }

    /// <summary>The command has no version of its own; its checkout has a tag. A copy without tags (a ZIP, a shallow clone) can't say one.</summary>
    protected override async Task<string?> VersionAsync(string location, CancellationToken cancel)
    {
        if (Host.FindOnPath("git") is not { } git) return null;
        var program = Host.ResolveLink(location);
        try
        {
            var said = await AskAsync(new(git, ["-C", program[..Math.Max(1, program.LastIndexOf('/'))], "describe", "--tags"]), cancel);
            return said.ExitCode == 0 && said.Output.FirstOrDefault()?.Trim() is { Length: > 0 } tag ? tag : null;
        }
        catch (Failure) { return null; }
    }

    string Devices => Host.Environment("VSETUP_DEVICES") ?? In(Host.HomeDirectory, "vphone-setup-work", "devices");

    public override IReadOnlyList<PhoneEntry> Phones() => Host.Directories(Devices).Where(IsFinished).Select(Entry)
        .Where(phone => !phone.Name.StartsWith('-')).ToList();   // the tool would read such a name as an option

    /// <summary>The tool writes the steps it has done into this file; the last is "booted".</summary>
    public override bool IsFinished(string phoneFolder) =>
        Host.ReadText(In(phoneFolder, ".create-state"))?.Split('\n').Any(line => line.Trim() == "booted") == true;

    public override ToolCommand Start(string location, PhoneEntry phone, int cpus, int memoryGiB) => new(location, ["start", phone.Name])
    {
        Environment = new Dictionary<string, string?> { ["SMP"] = $"{cpus}", ["MEM"] = $"{memoryGiB}G" },
    };

    public override ToolCommand Stop(string location, PhoneEntry phone) => new(location, ["stop", phone.Name]);

    public override async Task<PhoneState> StateAsync(string location, PhoneEntry phone, CancellationToken cancel)
    {
        var said = await AskAsync(new(location, ["status", phone.Name]), cancel);
        var (on, process, cid) = said.ExitCode == 0 ? Status(said.Output, phone.Name) : default;
        if (on != true) return new(on);
        cid ??= int.TryParse(Host.ReadText(In(phone.Folder, "cid"))?.Trim(), out var kept) ? kept : null;
        return new(true, process, cid is { } number ? PhoneLine.Socket(In(Host.Environment("VSOCK_DIR") ?? "/tmp/vphone-vsock", $"{number}.sock")) : null);
    }

    /// <summary>
    /// "NAME running (QEMU pid 4711), vsock CID 3" or "NAME stopped, vsock CID 3". The exit code is 0 either way, so the word
    /// counts; the name is taken off first, because a phone can be called "running".
    /// </summary>
    internal static (bool? On, int? Process, int? Cid) Status(IReadOnlyList<string> lines, string name)
    {
        foreach (var line in lines)
        {
            var match = StatusPattern().Match(line.Trim());
            var before = match.Groups["name"].Value.Trim().TrimEnd(':');
            if (!match.Success || (before.Length > 0 && before != name)) continue;
            int? Number(string group) => int.TryParse(match.Groups[group].Value, out var value) ? value : null;
            return (match.Groups["word"].Value == "running", Number("pid"), Number("cid"));
        }
        return default;
    }

    [GeneratedRegex(@"^(?<name>.*?)\b(?<word>running|stopped)\b(?: \(QEMU pid (?<pid>\d+)\))?(?:, vsock CID (?<cid>\d+))?\.?$")]
    private static partial Regex StatusPattern();
}
