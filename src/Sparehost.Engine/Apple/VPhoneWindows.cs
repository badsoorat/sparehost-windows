using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sparehost.Engine.Apple;

/// <summary>vphone-windows: a folder of PowerShell scripts and its own QEMU, installed for one person.</summary>
internal sealed partial class VPhoneWindows(IToolRunner runner, IAppleHost host) : VPhoneTool(runner, host)
{
    public override string Name => "vphone-windows";
    public override string Page => "https://github.com/atomsprout/vphone-windows";
    public override string TestedWith => "0.6.1";
    /// <summary>The first with -ListRunning and -Stop -VM.</summary>
    protected override Version Oldest => new(0, 5, 69);
    public override bool StopsAtOnce => false;

    /// <summary>The longest path of a phone's folder that the tool takes.</summary>
    public const int LongestFolder = 110;

    public override string? Find()
    {
        bool IsThere(string? folder) => folder is not null && Host.FileExists(In(folder, "vphone.ps1"));
        if (Host.Environment(Override) is { } own) return IsThere(own) ? own : null;
        string?[] usual = [Host.RegistryValue(@"Software\vphone-windows", "InstallDir"), Host.Environment("LOCALAPPDATA") is { } local ? In(local, "Programs", "vphone-windows") : null];
        return usual.FirstOrDefault(IsThere);
    }

    protected override Task<string?> VersionAsync(string location, CancellationToken cancel) =>
        Task.FromResult<string?>(Host.ReadText(In(location, "VERSION"))?.Split('\n')[0].Trim() ?? "");

    string? Own(params string[] names) => Host.Environment("APPDATA") is { } roaming ? In(roaming, ["vphone-windows", .. names]) : null;

    /// <summary>The tool keeps a list of every phone folder it knows; one that is gone stays in the list.</summary>
    public override IReadOnlyList<PhoneEntry> Phones() => (Own("phones.txt") is { } list ? Host.ReadText(list) ?? "" : "").TrimStart('\uFEFF').Split('\n')
        .Select(line => line.Trim()).Where(line => line.Length > 0).DistinctBy(Plain).Where(IsFinished).Select(Entry).ToList();

    public override bool IsFinished(string phoneFolder) => Host.FileExists(In(phoneFolder, "Disk.img"));

    // MARK: Commands

    /// <summary>A script of the tool's. After -File PowerShell takes every argument as it is and runs none of it.</summary>
    ToolCommand Script(string location, string script, params string[] arguments) =>
        new(PowerShell, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", In(location, script), .. arguments]) { WorkingDirectory = location };

    /// <summary>Windows' own PowerShell by its full path, so no other program of that name is started.</summary>
    string PowerShell => Host.Environment("SystemRoot") is { } windows ? In(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe") : "powershell.exe";

    public override ToolCommand Start(string location, PhoneEntry phone, int cpus, int memoryGiB) =>
        Script(location, "vphone.ps1", "-VM", phone.Folder, "-Smp", $"{cpus}", "-Mem", $"{memoryGiB}G");

    public override ToolCommand Stop(string location, PhoneEntry phone) => Script(location, "vphone.ps1", "-Stop", "-VM", phone.Folder);

    public ToolCommand Make(string location, string destination, PhoneModel model, string log) =>
        Script(location, "vphone-make.ps1", "-Destination", destination, "-Device", model.Id, "-Log", log);

    /// <summary>The names of this PC's graphics cards; empty when Windows doesn't say.</summary>
    public async Task<IReadOnlyList<string>> GraphicsAsync(CancellationToken cancel)
    {
        try
        {
            var said = await AskAsync(new(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", "(Get-CimInstance Win32_VideoController).Name"]), cancel);
            return said.ExitCode == 0 ? said.Output.Select(line => line.Trim()).Where(line => line.Length > 0).ToList() : [];
        }
        catch (Failure) { return []; }
    }

    // MARK: State

    /// <summary>Read from the tool's own files, so it is known even when the tool itself is gone.</summary>
    public override Task<PhoneState> StateAsync(string location, PhoneEntry phone, CancellationToken cancel)
    {
        foreach (var file in Own("running") is { } folder ? Host.Files(folder) : [])
            if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Running(Host.ReadText(file)) is { } state
                && Plain(state.Phone) == Plain(phone.Folder) && Host.ProcessAlive(state.Process, Emulator))
                return Task.FromResult(new PhoneState(true, state.Process, state.Port is { } port ? PhoneLine.Port(port) : null));
        return Task.FromResult(new PhoneState(false));
    }

    /// <summary>The tool writes the same folder with either slash.</summary>
    static string Plain(string folder) => folder.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();

    /// <summary>One file of the tool's running\ folder: which phone, which process, and the port of the phone's control service.</summary>
    internal static (int Process, string Phone, int? Port)? Running(string? json)
    {
        try
        {
            if (json is null) return null;
            using var file = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            if (file.RootElement.ValueKind != JsonValueKind.Object) return null;
            int? Number(string key) => file.RootElement.TryGetProperty(key, out var value) && int.TryParse(value.ToString(), out var number) && number > 0 ? number : null;
            return Number("Pid") is { } process && file.RootElement.TryGetProperty("VM", out var phone) && phone.ValueKind == JsonValueKind.String
                ? (process, phone.GetString()!, Number("Vsock") is { } port and <= 65535 ? port : null) : null;
        }
        catch (JsonException) { return null; }   // half written: the next look reads it whole
    }

    public override string? CrashWords(PhoneEntry phone) => CrashLine(Host.ReadText(In(phone.Folder, "qemu.err.log")));

    /// <summary>The last line that the tool itself counts as a breakdown.</summary>
    internal static string? CrashLine(string? log) => log?.Split('\n').LastOrDefault(line => CrashPattern().IsMatch(line))?.Trim();

    [GeneratedRegex(@"fatal:|panicked at|Insufficient system resources|device creation: (stage|device)=|vphone: crash: (exception|access violation|dump saved)")]
    private static partial Regex CrashPattern();
}

internal enum MakeStep { Other, Step, Progress, Done, Failed }

/// <summary>A line of vphone-make.ps1: "STEP 1/2 Check this PC", "PROGRESS ...", "DONE folder", "FAILED why".</summary>
/// <param name="Text">What to show or to keep; for a step "Step 1 of 2: Check this PC".</param>
internal sealed partial record MakeLine(MakeStep Kind, string Text)
{
    public static MakeLine Read(string line)
    {
        line = line.Trim();
        if (StepPattern().Match(line) is { Success: true } step) return new(MakeStep.Step, $"Step {step.Groups[1].Value} of {step.Groups[2].Value}: {step.Groups[3].Value}");
        foreach (var (word, kind) in new[] { ("PROGRESS", MakeStep.Progress), ("DONE", MakeStep.Done), ("FAILED", MakeStep.Failed) })
            if (line == word || line.StartsWith(word + " ", StringComparison.Ordinal)) return new(kind, line[word.Length..].Trim());
        return new(MakeStep.Other, line);
    }

    [GeneratedRegex(@"^STEP (\d+)/(\d+) (.+)$")] private static partial Regex StepPattern();
}
