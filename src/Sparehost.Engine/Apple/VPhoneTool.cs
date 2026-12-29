namespace Sparehost.Engine.Apple;

/// <summary>What the tool says about one phone.</summary>
/// <param name="On">Null: the tool gave no clear answer.</param>
/// <param name="Process">The emulator's process, when it is on and the tool names it.</param>
/// <param name="Line">Where the phone's control service answers: a port on this computer (Windows) or a socket file (Linux).</param>
internal sealed record PhoneState(bool? On, int? Process = null, PhoneLine? Line = null);

/// <summary>
/// One of the two iPhone tools: where it is, which version, its phones, and the words of its commands. What it answers is read
/// by pure functions, because no phone was ever started with any of this.
/// </summary>
internal abstract class VPhoneTool(IToolRunner runner, IAppleHost host)
{
    /// <summary>Set by the person, or by a test: which copy of the tool to use.</summary>
    protected const string Override = "SPAREHOST_VPHONE";
    /// <summary>
    /// What the emulator's program is called on both systems, "qemu-system-aarch64" (.exe), as far as Linux keeps a name (15 letters).
    /// Never less of it: Sparehost's own Ubuntu and Windows machines run in "qemu-system-x86_64", and a process's number is given out again.
    /// </summary>
    public const string Emulator = "qemu-system-aar";

    /// <summary>For a question that the tool answers at once.</summary>
    public TimeSpan Short { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Asks something, with that limit.</summary>
    protected Task<ToolResult> AskAsync(ToolCommand command, CancellationToken cancel) => runner.RunAsync(command, Name, Short, cancel);
    protected IAppleHost Host => host;

    public abstract string Name { get; }
    public abstract string Page { get; }
    public abstract string TestedWith { get; }
    protected abstract Version Oldest { get; }

    /// <summary>Windows: its install folder. Linux: the full path of its command. Null when it isn't there.</summary>
    public abstract string? Find();
    /// <summary>What it says its version is. Null: there is no way to ask on this PC, which is no reason to stop.</summary>
    protected abstract Task<string?> VersionAsync(string location, CancellationToken cancel);
    /// <summary>Its finished phones.</summary>
    public abstract IReadOnlyList<PhoneEntry> Phones();
    public abstract bool IsFinished(string phoneFolder);
    public abstract ToolCommand Start(string location, PhoneEntry phone, int cpus, int memoryGiB);
    public abstract ToolCommand Stop(string location, PhoneEntry phone);
    public abstract Task<PhoneState> StateAsync(string location, PhoneEntry phone, CancellationToken cancel);
    /// <summary>Turning it off at once goes through the tool first (Linux), or not at all (Windows, whose tool only asks politely).</summary>
    public abstract bool StopsAtOnce { get; }
    /// <summary>The tool's own words for a phone that broke down; null when it says nothing.</summary>
    public virtual string? CrashWords(PhoneEntry phone) => null;

    public async Task<AppleTool> LookAsync(CancellationToken cancel)
    {
        var none = new AppleTool(Name, Page, TestedWith, null, null, AppleWords.ToolMissing(Name, Page));
        if (Find() is not { } location) return none;
        var found = none with { Location = location, Problem = null };
        if (await VersionAsync(location, cancel) is not { } said) return found with { Warning = $"Sparehost couldn't read which version of {Name} this is. It was written for {TestedWith}." };
        return found with { Version = said, Problem = Number(said) is { } number && number >= Oldest ? null : AppleWords.UnknownVersion(Name, said, TestedWith) };
    }

    /// <summary>"v0.9.1", "0.6.1", "v0.9.1-3-g67f471d": the numbers in front. Null when there are none.</summary>
    internal static Version? Number(string said)
    {
        var digits = string.Concat(said.Trim().TrimStart('v').TakeWhile(c => char.IsAsciiDigit(c) || c == '.')).TrimEnd('.');
        return digits.Contains('.') && Version.TryParse(digits, out var version) ? new(version.Major, version.Minor, Math.Max(0, version.Build)) : null;
    }

    protected PhoneEntry Entry(string folder)
    {
        var plain = folder.TrimEnd('/', '\\');
        return new(plain[(plain.LastIndexOfAny(['/', '\\']) + 1)..], plain, PhoneEntry.ModelIn(host.ReadText(In(plain, "config.plist"))));
    }

    /// <summary>
    /// A file in a folder, with the folder's own kind of slash: a Windows path stays one when a test asks about it on Linux.
    /// </summary>
    internal static string In(string folder, params string[] names)
    {
        var slash = folder.Contains('\\') ? "\\" : "/";
        return folder.TrimEnd('/', '\\') + slash + string.Join(slash, names);
    }

    /// <summary>The last things a tool said before it gave up, as they are. PowerShell's notes on where in a script it was are left out.</summary>
    internal static string LastWords(ToolResult result)
    {
        static List<string> Said(IReadOnlyList<string> lines) => lines.Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("At ", StringComparison.Ordinal) && !line.StartsWith('+')).TakeLast(3).ToList();
        var words = Said(result.Errors);
        if (words.Count == 0) words = Said(result.Output);
        return words.Count == 0 ? $"it ended with code {result.ExitCode} and said nothing." : string.Join("\n", words);
    }
}
