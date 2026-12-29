using Sparehost.Engine.Apple;

namespace Sparehost.Engine;

/// <summary>`sparehost create`'s words and what they ask for, both ways: the app writes them, the command line reads them.</summary>
public static class CreateArguments
{
    static readonly string[] Sizes = ["cpus", "memory", "disk"], Screen = ["width", "height"];

    /// <summary>The words after `create` for this request.</summary>
    public static IReadOnlyList<string> Of(CreateRequest request)
    {
        List<string> words = [request.Name, $"--{request.Os.Word()}"];
        void Add(string option, object? value) { if (value?.ToString() is { Length: > 0 } text) words.AddRange([$"--{option}", text]); }
        Add("display-name", request.DisplayName);
        Add("version", request.Version);
        if (request.LinkedPhone() is { } phone) Add("phone", phone); else Add("device", request.Device);
        Add("iso", request.IsoPath); Add("iso-url", request.IsoUrl);
        Add("cpus", request.Cpus); Add("memory", request.MemoryGiB); Add("disk", request.DiskGiB);
        Add("width", request.Width); Add("height", request.Height);
        if (request.KeepInstaller) words.Add("--keep-installer");
        if (request.Offline) words.Add("--offline");
        return words;
    }

    /// <summary>Reads those words; throws Failure for what doesn't fit this kind of machine or this computer.</summary>
    public static CreateRequest Parse(IReadOnlyList<string> words, HostInfo host)
    {
        // On a Mac no word means macOS. Here macOS is the odd one out, so ask instead of guessing.
        if (!words.Any(word => word is "--ubuntu" or "--android" or "--windows" or "--ios" or "--macos"))
            throw new Failure("Say which system the new machine gets: --ubuntu, --windows, --android, --macos or --ios.");
        GuestOS os = words.Contains("--ubuntu") ? GuestOS.Ubuntu : words.Contains("--android") ? GuestOS.Android : words.Contains("--windows") ? GuestOS.Windows
            : words.Contains("--ios") ? GuestOS.IOS : GuestOS.MacOS;
        // Said before anything else is looked at: on such a PC a word about an option would only be a less useful answer.
        if (os is GuestOS.IOS or GuestOS.MacOS && Kinds.For(os).Unavailable(host) is { } why) throw new Failure(why);
        var given = os switch
        {
            GuestOS.Ubuntu => new Arguments(words, ["ubuntu", "keep-installer"], ["version", "display-name", .. Sizes, .. Screen]),
            GuestOS.Android => new Arguments(words, ["android"], ["version", "device", "display-name", "memory", "disk"]),
            GuestOS.MacOS => new Arguments(words, ["macos"], ["version", "display-name", .. Sizes]),
            GuestOS.IOS => new Arguments(words, ["ios"], ["phone", "device", "display-name", "cpus", "memory"]),
            _ => new Arguments(words, ["windows", "offline", "keep-installer"], ["iso", "iso-url", "display-name", .. Sizes, .. Screen]),
        };
        var name = given.MachineName("default");
        if (os == GuestOS.Windows && given["iso"] is null && given["iso-url"] is null)
            throw new Failure($"Provide --iso {(OperatingSystem.IsWindows() ? @"C:\path\to\Windows.iso" : "/path/to/Windows.iso")}: Windows 11, from Microsoft's download page (https://www.microsoft.com/software-download)");
        if (given["phone"] is not null && given["device"] is not null) throw new Failure("Use --phone for a phone that exists, or --device to make a new one, not both.");
        var needs = ResourcePlan.NeedsOf(os, host);
        var memory = os == GuestOS.Android ? ResourcePlan.MemoryRange(os, host.MemoryBytes) : (needs.MinimumMemoryGiB, Math.Max(needs.MinimumMemoryGiB, ResourcePlan.HostGiB(host.MemoryBytes)));
        var request = new CreateRequest(name, os)
        {
            DisplayName = given["display-name"], Version = given["version"], Device = given["device"],
            IsoPath = given["iso"] is { } iso ? FullPath(iso) : null, IsoUrl = given["iso-url"],
            Cpus = given.Integer("cpus", needs.MinimumCores, Math.Max(needs.MinimumCores, Math.Min(64, host.Cores))),
            MemoryGiB = given.Integer("memory", memory.Item1, memory.Item2),
            DiskGiB = given.Integer("disk", needs.MinimumDiskGiB, needs.MaximumDiskGiB),
            Width = given.Integer("width", 800, 3840), Height = given.Integer("height", 600, 2160),
            KeepInstaller = given.Has("keep-installer"), Offline = given.Has("offline"),
        };
        // A phone is named as the tool names it, or by its folder.
        return given["phone"] is { } phone ? request.Linking(phone.Contains('/') || phone.Contains('\\') || phone == "~" ? FullPath(phone) : phone) : request;
    }

    /// <summary>A path as a person types it: "~/Downloads/x.iso" too.</summary>
    internal static string FullPath(string path) => Path.GetFullPath(path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || OperatingSystem.IsWindows() && path.StartsWith(@"~\", StringComparison.Ordinal)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : path);
}

/// <summary>A command's words, sorted into plain ones, options with a value and flags. The rules and the refusals are the Mac app's.</summary>
public sealed class Arguments
{
    readonly Dictionary<string, string> options = [];
    readonly HashSet<string> flags = [];
    public List<string> Plain { get; } = [];
    public IReadOnlyDictionary<string, string> Options => options;

    public Arguments(IEnumerable<string> words, IReadOnlyCollection<string>? allowedFlags = null, IReadOnlyCollection<string>? allowedOptions = null)
    {
        var input = words.ToList();
        for (var i = 0; i < input.Count; i++)
        {
            var word = input[i];
            if (word == "--") { Plain.AddRange(input[(i + 1)..]); break; }
            if (!word.StartsWith("--", StringComparison.Ordinal)) { Plain.Add(word); continue; }
            var name = word[2..];
            if (flags.Contains(name) || options.ContainsKey(name)) throw new Failure($"Duplicate option: {word}");
            if (allowedFlags?.Contains(name) == true) flags.Add(name);
            else if (allowedOptions?.Contains(name) == true)
            {
                if (++i >= input.Count || input[i].StartsWith("--", StringComparison.Ordinal)) throw new Failure($"Missing value for {word}");
                options[name] = input[i];
            }
            else throw new Failure($"Unknown option: {word}");
        }
    }

    public bool Has(string flag) => flags.Contains(flag);
    public string? this[string option] => options.GetValueOrDefault(option);

    /// <summary>Null when the option wasn't given.</summary>
    public int? Integer(string option, int least, int most)
    {
        if (this[option] is not { } raw) return null;
        return int.TryParse(raw, out var value) && value >= least && value <= most ? value : throw new Failure($"--{option} must be in {least}...{most}");
    }

    public string MachineName(string fallback)
    {
        if (Plain.Count > 1) throw new Failure("Expected one VM name");
        var name = Plain.FirstOrDefault() ?? fallback;
        Store.ValidateName(name);
        return name;
    }
}
