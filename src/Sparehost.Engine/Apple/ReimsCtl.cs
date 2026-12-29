using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sparehost.Engine.Apple;

/// <summary>One macOS that reims-ctl can get from Apple. <paramref name="Word"/> is the tool's own word for it.</summary>
public sealed record MacRelease(string Word, string Version)
{
    /// <summary>"macOS Tahoe 26"</summary>
    public string Title => $"macOS {char.ToUpperInvariant(Word[0])}{Word[1..]} {Version}";
}

/// <summary>What reims-ctl says a machine of its is doing.</summary>
public enum ReimsCtlState
{
    Running, Paused, Suspending, Suspended, Stopped,
    /// <summary>Its settings can't be read.</summary>
    Broken,
    /// <summary>Its folder is gone.</summary>
    Missing,
    /// <summary>A word this Sparehost doesn't know.</summary>
    Unknown,
}

/// <summary>One machine in `reims-ctl list --json`.</summary>
public sealed record ReimsCtlEntry(string Name, string Directory, ReimsCtlState State, int? Process, string? Why)
{
    /// <summary>Its processor and memory are in use.</summary>
    public bool IsOn => State is ReimsCtlState.Running or ReimsCtlState.Paused or ReimsCtlState.Suspending;
    public bool IsOff => State is ReimsCtlState.Stopped or ReimsCtlState.Suspended;
}

public enum ReimsCtlStop { ShutDown, PoweredOff, Failed }

/// <summary>
/// What Sparehost knows of reims-ctl, a separate project's program that makes and runs macOS machines: where it is, which
/// versions, its commands and its answers. Read from the project's own documents and source; never run against the real
/// program. Everything here is plain words in, plain words out, so it can be tested without it.
/// </summary>
public static partial class ReimsCtl
{
    public const string Name = "reims-ctl";
    /// <summary>The project's own page. Sparehost shows the address and installs nothing.</summary>
    public const string Page = "https://github.com/steelbrain/reims-vgpu";
    /// <summary>The version this code was written for, by reading. An older one is refused, a newer one goes on.</summary>
    public const string TestedWith = "2026-12-28.5b25cbd";
    /// <summary>The full path of the program, for a copy in an unusual place (and for tests).</summary>
    public const string Override = "SPAREHOST_REIMS_CTL";

    /// <summary>The first is the one a new machine gets.</summary>
    public static readonly IReadOnlyList<MacRelease> Releases = [new("tahoe", "26"), new("sequoia", "15"), new("sonoma", "14")];

    /// <summary>By the tool's word or by number: "tahoe", "26", "macOS 26". Null: the first. Throws Failure for one that isn't offered.</summary>
    public static MacRelease Release(string? asked)
    {
        if (string.IsNullOrWhiteSpace(asked)) return Releases[0];
        var word = asked.Trim().ToLowerInvariant();
        if (word.StartsWith("macos", StringComparison.Ordinal)) word = word["macos".Length..].Trim();
        return Releases.FirstOrDefault(one => word == one.Word || word == one.Version || word == $"{one.Word} {one.Version}")
            ?? throw new Failure($"No such macOS: {asked}. Versions: {string.Join(", ", Releases.Select(one => $"{one.Word} ({one.Version})"))}.");
    }

    // MARK: Finding it

    /// <summary>Where its own install script puts it, in the order they are tried (PATH comes after them).</summary>
    internal static IReadOnlyList<string> Places(bool windows, string home) => windows
        ? [$@"{home.TrimEnd('\\')}\reims-ctl\bin\reims-ctl.exe"]
        : [$"{home.TrimEnd('/')}/reims-ctl/bin/reims-ctl", $"{home.TrimEnd('/')}/.local/bin/reims-ctl"];

    /// <summary>The program, or null. A path the person set is the only one looked at: another copy would be a surprise.</summary>
    internal static string? Find(IAppleHost host, bool windows) =>
        host.Environment(Override) is { Length: > 0 } own ? (host.FileExists(own) ? own : null)
        : Places(windows, host.HomeDirectory).FirstOrDefault(host.FileExists) ?? host.FindOnPath(windows ? "reims-ctl.exe" : "reims-ctl");

    // MARK: Its version

    /// <summary>"2026-12-28.5b25cbd" from what `reims-ctl --version` prints; null when no line says it.</summary>
    internal static string? Version(IEnumerable<string> lines) =>
        lines.Select(line => VersionPattern().Match(line)).FirstOrDefault(match => match.Success)?.Groups[1].Value;

    /// <summary>Null when Sparehost goes on with this version; else the sentence that stops it. Only the date counts.</summary>
    internal static string? VersionProblem(string? version) =>
        version is null || string.CompareOrdinal(version[..10], TestedWith[..10]) < 0 ? AppleWords.UnknownVersion(Name, version ?? "", TestedWith) : null;

    // MARK: Its commands

    /// <summary>What the tool calls a machine. Said once, when it is made, then kept in apple.json.</summary>
    internal static string VmName(string machine) => $"sparehost-{machine}";

    internal static readonly IReadOnlyList<string> AskVersion = ["--version"], Doctor = ["doctor"], List = ["list", "--json"];

    /// <param name="plainGraphics">Without the tool's own graphics driver, which needs a newer Linux.</param>
    internal static IReadOnlyList<string> Create(string vm, string folder, MacRelease release, int cpus, int memoryGiB, int diskGiB, bool plainGraphics) =>
    [
        "create", vm, "--dir", folder, "--macos", release.Word, "--cpus", $"{cpus}", "--memory", $"{memoryGiB}G", "--disk-size", $"{diskGiB}G",
        .. plainGraphics ? (string[])["--graphics", "vmware-svga"] : [],
    ];

    internal static IReadOnlyList<string> Start(string vm) => ["start", vm];
    internal static IReadOnlyList<string> Stop(string vm, bool force) => force ? ["stop", vm, "--force"] : ["stop", vm];
    /// <summary>Without --yes it deletes nothing and still ends with 0.</summary>
    internal static IReadOnlyList<string> Delete(string vm) => ["delete", vm, "--yes"];
    internal static IReadOnlyList<string> Eject(string vm) => ["eject", vm];
    internal static IReadOnlyList<string> Resize(string vm, int diskGiB) => ["resize", vm, $"{diskGiB}G"];
    internal static IReadOnlyList<string> SetSizes(string vm, int cpus, int memoryGiB) => ["set", vm, "--cpus", $"{cpus}", "--memory", $"{memoryGiB}G"];

    /// <summary>A switch of Sparehost's in the tool's words; null for one it doesn't have.</summary>
    internal static IReadOnlyList<string>? SetSwitch(string vm, string name, bool on) => name switch
    {
        Switches.Sound => ["set", vm, $"--audio={(on ? "true" : "false")}"],
        Switches.Microphone => ["set", vm, "--audio-input", on ? "default" : "off"],
        Switches.Camera => ["set", vm, "--webcam", on ? "default" : "off"],
        _ => null,
    };

    /// <summary>Sparehost's machines and downloads are its own: the person's own list in reims-ctl is never touched.</summary>
    internal static IReadOnlyDictionary<string, string?> Environment(string root) => new Dictionary<string, string?>
    {
        ["REIMS_CTL_CONFIG_DIR"] = Path.Combine(Path.GetFullPath(root), Name, "config"),
        ["REIMS_CTL_DATA_DIR"] = Path.Combine(Path.GetFullPath(root), Name, "data"),
    };

    // MARK: Its answers

    /// <summary>The machines in `list --json`; null when that isn't what came back.</summary>
    internal static IReadOnlyList<ReimsCtlEntry>? ParseList(string json)
    {
        try
        {
            using var all = JsonDocument.Parse(json);
            if (all.RootElement.ValueKind != JsonValueKind.Array) return null;
            var found = new List<ReimsCtlEntry>();
            foreach (var one in all.RootElement.EnumerateArray())
            {
                string? Text(string key) => one.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (one.ValueKind != JsonValueKind.Object || Text("name") is not { } name) return null;
                int? process = one.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var number) ? number : null;
                found.Add(new(name, Text("dir") ?? "", State(Text("state")), process, Text("why")));
            }
            return found;
        }
        catch (JsonException) { return null; }
    }

    static ReimsCtlState State(string? word) => word switch
    {
        "running" => ReimsCtlState.Running, "paused" => ReimsCtlState.Paused, "suspending" => ReimsCtlState.Suspending, "suspended" => ReimsCtlState.Suspended,
        "stopped" => ReimsCtlState.Stopped, "broken" => ReimsCtlState.Broken, "missing" => ReimsCtlState.Missing, _ => ReimsCtlState.Unknown,
    };

    /// <summary>What is wrong with a machine the tool can't run, or no longer has; null when nothing is.</summary>
    internal static string? EntryProblem(ReimsCtlEntry? entry) => entry?.State switch
    {
        null => $"{Name} doesn't have this machine any more. Its macOS can't be started; delete it and make a new one.",
        ReimsCtlState.Broken => $"{Name} can't read this machine's settings{(entry.Why is { Length: > 0 } why ? $": {why}" : ".")}",
        ReimsCtlState.Missing => $"The folder with this machine's macOS is gone ({entry.Directory}). Delete the machine and make a new one.",
        _ => null,
    };

    internal static ReimsCtlStop StopOutcome(int exitCode) => exitCode switch { 0 => ReimsCtlStop.ShutDown, 3 => ReimsCtlStop.PoweredOff, _ => ReimsCtlStop.Failed };

    /// <summary>Someone started it already, in the tool's own window or in a terminal.</summary>
    internal static bool SaysAlreadyRuns(ToolResult result) => result.Errors.Concat(result.Output).Any(line => line.Contains("already runs", StringComparison.Ordinal));

    /// <summary>The lines of `doctor` that say FAIL, without that word.</summary>
    internal static IReadOnlyList<string> DoctorProblems(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith("FAIL ", StringComparison.Ordinal)).Select(line => line["FAIL ".Length..].Trim()).Where(line => line.Length > 0).ToList();

    /// <summary>The tool's own reason, as it says it: its last lines of errors, or of output when there are none.</summary>
    internal static string LastWords(ToolResult result)
    {
        static List<string> Last(IReadOnlyList<string> lines) => lines.Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(3).ToList();
        var words = Last(result.Errors) is { Count: > 0 } errors ? errors : Last(result.Output);
        return words.Count > 0 ? string.Join(" ", words) : $"{Name} ended with code {result.ExitCode} and said nothing.";
    }

    /// <summary>A line about this machine without the machine's name in front; null for any other line.</summary>
    internal static string? Own(string vm, string line) => line.StartsWith(vm + ": ", StringComparison.Ordinal) ? line[(vm.Length + 2)..].Trim() : null;

    /// <summary>
    /// A line of `create` as Sparehost's setup says it, "Downloading the recovery image: 37% of 850 MB, about 2 min left"; its
    /// percent moves the app's bar (SetupProgress). Null for a line that isn't progress.
    /// </summary>
    internal static string? Progress(string vm, string line) =>
        line.StartsWith("warning: ", StringComparison.Ordinal) ? Capital(line)
        : Own(vm, line) is { Length: > 0 } step && step != "done" ? Capital(step) : null;

    static string Capital(string words) => char.ToUpperInvariant(words[0]) + words[1..];

    [GeneratedRegex(@"^reims-ctl (\d{4}-\d\d-\d\d\.[0-9a-f]{7})(?![0-9a-f])")] private static partial Regex VersionPattern();
}
