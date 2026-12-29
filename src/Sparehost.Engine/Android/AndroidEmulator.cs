using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Sparehost.Engine.Android;

/// <summary>One file of Google's, with the size and the checksum its list gives.</summary>
public sealed record GoogleFile(Uri Address, long Bytes, string Sha1);

/// <summary>A package of Google's: "emulator", or "system-images;android-34;google_apis_playstore;x86_64".</summary>
public sealed record AndroidPackage(string Path, string Revision, string License, GoogleFile File)
{
    /// <summary>Its folder among Google's Android files: the path with ";" as "/".</summary>
    public string Folder => Path.Replace(';', '/');
    /// <summary>The one folder inside its zip file: "emulator", "x86_64".</summary>
    public string Top => Path[(Path.LastIndexOf(';') + 1)..];
}

/// <summary>One Android to choose. <paramref name="Api"/>: Google's number for it, "34" or "37.2".</summary>
public sealed record AndroidVersion(string Api, AndroidPackage Package, bool Installed)
{
    public int Major => AndroidEmulator.Numbers(Api).Major;
    /// <summary>"14": the name people know it by.</summary>
    public string Name
    {
        get
        {
            var (major, minor) = AndroidEmulator.Numbers(Api);
            return major switch { 30 => "11", 31 => "12", 32 => "12L", _ => $"{major - 20}{(minor > 0 ? $".{minor}" : "")}" };
        }
    }
    /// <summary>"Android 14"</summary>
    public string Title => $"Android {Name}";
    /// <summary>Versions of one Android share a line in the list (12 and 12L; 17 and 17.2).</summary>
    internal int Family => Major == 32 ? 31 : Major;
}

/// <summary>
/// A phone or tablet's shape. Android takes any size; these are Google's own phones'. <paramref name="Density"/> is Android's
/// dpi step, which sets how big things are drawn; <paramref name="Ppi"/> the real screen's points per inch; <paramref name="Corner"/>
/// the screen's corner radius in pixels.
/// </summary>
public sealed record AndroidDevice(string Id, string Name, int Width, int Height, int Density, double Ppi, int Corner, bool IsTablet);

/// <summary>Everything Google's lists say: the packages for this computer, and Google's terms by the name the packages give them.</summary>
public sealed record AndroidPackages(IReadOnlyList<AndroidPackage> All, IReadOnlyDictionary<string, string> Licenses)
{
    public AndroidPackage? Find(string path) => All.FirstOrDefault(package => package.Path == path);
    public AndroidPackages With(AndroidPackages other) =>
        new([.. All, .. other.All], Licenses.Concat(other.Licenses.Where(pair => !Licenses.ContainsKey(pair.Key))).ToDictionary());
}

/// <summary>What a start passes for its sound, microphone and camera: arguments, and lines of config.ini.</summary>
public sealed record AndroidMedia(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Config);

/// <summary>The rules of Google's Android Emulator that need no computer to work out: its package lists, versions, settings file and command line.</summary>
public static partial class AndroidEmulator
{
    public static readonly Uri Repository = new("https://dl.google.com/android/repository/");
    public const string ToolsList = "repository2-3.xml", ImagesList = "sys-img/google_apis_playstore/sys-img2-3.xml";
    /// <summary>The Android picked at first: the one Sparehost was tested with, and the lightest of the recent ones.</summary>
    public const string Recommended = "34";
    /// <summary>The oldest Android offered.</summary>
    public const int Oldest = 30;

    // MARK: Google's package lists

    /// <summary>Only Google's own download server, over https.</summary>
    public static bool IsGoogles(Uri address) => address.IsAbsoluteUri && address.Scheme == Uri.UriSchemeHttps && address.Host == "dl.google.com" && address.IsDefaultPort;

    /// <summary>Android's word for this computer's processor: the images made for it run at full speed, the others hardly at all.</summary>
    public static string Abi(bool arm64) => arm64 ? "arm64-v8a" : "x86_64";

    /// <summary>
    /// Reads one of Google's lists: final releases only (its "stable" channel), the files for this computer's system and processor.
    /// <paramref name="folder"/> is the address of the folder the list is in; the files' addresses are relative to it.
    /// </summary>
    public static AndroidPackages Parse(string xml, Uri folder, bool arm64, bool windows = false)
    {
        XElement root;
        try { root = XDocument.Parse(xml).Root!; }
        catch (XmlException) { throw new Failure("Google's list of Android versions couldn't be read. Try again later."); }
        static IEnumerable<XElement> Children(XElement? parent, string name) => parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];
        static XElement? Child(XElement? parent, string name) => Children(parent, name).FirstOrDefault();

        var licenses = new Dictionary<string, string>();
        foreach (var node in Children(root, "license")) if (node.Attribute("id")?.Value is { } id) licenses.TryAdd(id, node.Value);
        var stable = Children(root, "channel").Where(node => node.Value == "stable").Select(node => node.Attribute("id")?.Value).ToHashSet();
        var packages = new List<AndroidPackage>();
        foreach (var node in Children(root, "remotePackage"))
        {
            if (node.Attribute("path")?.Value is not { } path || Child(node, "channelRef")?.Attribute("ref")?.Value is not { } channel || !stable.Contains(channel)
                || Child(node, "uses-license")?.Attribute("ref")?.Value is not { } license) continue;
            var revision = string.Join('.', Child(node, "revision")?.Elements().Select(part => part.Value) ?? []);
            foreach (var archive in Children(Child(node, "archives"), "archive"))
            {
                if (Child(archive, "host-os")?.Value is { } os && os != (windows ? "windows" : "linux")) continue;
                if (Child(archive, "host-arch")?.Value is { } processor && processor != (arm64 ? "aarch64" : "x64")) continue;
                var complete = Child(archive, "complete");
                if (Child(complete, "url")?.Value is not { } name || !Uri.TryCreate(folder, name, out var address) || !IsGoogles(address)
                    || !long.TryParse(Child(complete, "size")?.Value, CultureInfo.InvariantCulture, out var bytes) || bytes <= 0
                    || Child(complete, "checksum")?.Value.ToLowerInvariant() is not { } sum || !Sha1Pattern().IsMatch(sum)) continue;
                packages.Add(new(path, revision, license, new(address, bytes, sum)));
                break;
            }
        }
        return new(packages, licenses);
    }

    internal static (int Major, int Minor) Numbers(string api)
    {
        var parts = api.Split('.');
        int Part(int at) => parts.Length > at && int.TryParse(parts[at], CultureInfo.InvariantCulture, out var number) ? number : 0;
        return (Part(0), Part(1));
    }

    /// <summary>The Androids with Google Play for this processor: final ones only (no beta, no canary, no extension builds), newest first.</summary>
    public static IReadOnlyList<AndroidVersion> Versions(AndroidPackages packages, bool arm64, Func<AndroidPackage, bool>? installed = null)
    {
        var found = new List<AndroidVersion>();
        foreach (var package in packages.All)
        {
            if (package.Path.Split(';') is not ["system-images", var system, "google_apis_playstore", var abi] || abi != Abi(arm64) || !SystemPattern().IsMatch(system)) continue;
            var api = system["android-".Length..];
            if (api.EndsWith(".0", StringComparison.Ordinal)) api = api[..^2];
            // Google lists some Androids twice (one file, an entry for each kind of computer).
            if (Numbers(api).Major >= Oldest && found.All(version => version.Api != api)) found.Add(new(api, package, installed?.Invoke(package) ?? false));
        }
        return found.OrderByDescending(version => Numbers(version.Api)).ToList();
    }

    /// <summary>The list people see first: the newest of each Android. The rest go under Older Versions.</summary>
    public static (IReadOnlyList<AndroidVersion> Main, IReadOnlyList<AndroidVersion> Older) Split(IReadOnlyList<AndroidVersion> all)
    {
        var main = all.DistinctBy(version => version.Family).ToList();
        return (main, all.Except(main).ToList());
    }

    /// <summary>The version asked for ("14" or "34"); with none asked for, the recommended one, or the newest.</summary>
    public static AndroidVersion? Pick(IReadOnlyList<AndroidVersion> all, string? wanted) => wanted is null
        ? all.FirstOrDefault(version => version.Api == Recommended) ?? all.FirstOrDefault()
        : all.FirstOrDefault(version => version.Name == wanted || version.Api == wanted);

    // MARK: Google's terms

    /// <summary>
    /// What Android's own tools keep in the "licenses" folder once the person has agreed: the text's SHA-1. Sparehost keeps the
    /// same, so an agreement given in Android Studio counts here, and a new text is asked about again.
    /// </summary>
    public static string LicenseMark(string text) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text.Trim())));

    /// <summary>Whether the file's marks (one a line) hold this text's.</summary>
    public static bool Agreed(string text, string marks) => marks.Split('\n').Any(line => line.Trim() == LicenseMark(text));

    // MARK: Phones

    public static readonly IReadOnlyList<AndroidDevice> Devices =
    [
        new("pixel_8", "Pixel 8", 1080, 2400, 420, 428, 100, false),
        new("pixel_9_pro_xl", "Pixel 9 Pro XL", 1344, 2992, 480, 486, 130, false),
        new("pixel_tablet", "Pixel Tablet", 2560, 1600, 320, 276, 40, true),
    ];
    /// <summary>By its id or its name; null when there is no such device.</summary>
    public static AndroidDevice? Device(string? wanted) =>
        Devices.FirstOrDefault(device => string.Equals(device.Id, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(device.Name, wanted, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Free space to have before making one: the download, what it unpacks to (about twice that), and the smallest phone.
    /// </summary>
    public static long Needs(long download) => download * 3 + 10_000_000_000;

    /// <summary>The name of the phone inside its own folder (avd/sparehost.avd).</summary>
    public const string Avd = "sparehost";

    /// <summary>config.ini: what Android Studio's device manager would write, which needs Java and isn't here.</summary>
    public static string Config(AndroidDevice device, AndroidVersion version, bool arm64, int memoryGiB, int cores, int diskGiB, string graphics)
    {
        (string, string)[] values =
        [
            ("AvdId", Avd), ("avd.ini.displayname", device.Name), ("avd.ini.encoding", "UTF-8"),
            ("PlayStore.enabled", "yes"), ("abi.type", Abi(arm64)), ("hw.cpu.arch", arm64 ? "arm64" : "x86_64"),
            ("image.sysdir.1", version.Package.Folder + "/"),
            ("tag.id", "google_apis_playstore"), ("tag.display", "Google Play"), ("target", $"android-{version.Api}"),
            ("hw.device.manufacturer", "Google"), ("hw.device.name", device.Id),
            ("hw.lcd.width", $"{device.Width}"), ("hw.lcd.height", $"{device.Height}"), ("hw.lcd.density", $"{device.Density}"),
            ("hw.initialOrientation", device.Width > device.Height ? "landscape" : "portrait"),
            ("hw.cpu.ncore", $"{cores}"), ("hw.ramSize", $"{memoryGiB * 1024}"), ("vm.heapSize", "384"),
            ("disk.dataPartition.size", $"{diskGiB}G"),
            ("hw.gpu.enabled", "yes"), ("hw.gpu.mode", graphics), ("hw.keyboard", "yes"), ("hw.mainKeys", "no"), ("hw.dPad", "no"),
            ("hw.trackBall", "no"), ("hw.sdCard", "no"), ("hw.battery", "yes"), ("hw.accelerometer", "yes"), ("hw.gps", "yes"),
            ("hw.audioInput", "no"), ("hw.audioOutput", "yes"), ("hw.camera.back", "emulated"), ("hw.camera.front", "emulated"),
            ("showDeviceFrame", "no"), ("fastboot.forceColdBoot", "yes"), ("fastboot.forceFastBoot", "no"),
        ];
        return string.Concat(values.Select(pair => $"{pair.Item1}={pair.Item2}\n"));
    }

    /// <summary>"key=value" lines, as all of the emulator's own files are.</summary>
    public static IReadOnlyDictionary<string, string> Values(string text)
    {
        var all = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
            if (line.IndexOf('=') is >= 0 and var at) all[line[..at].Trim()] = line[(at + 1)..].Trim();
        return all;
    }

    /// <summary>The settings file with some values changed and everything else (what the emulator added too) as it was.</summary>
    public static string Changing(string config, IReadOnlyDictionary<string, string> values)
    {
        var left = values.ToDictionary();
        var lines = config.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var key = line.Split('=')[0].Trim();
            return left.Remove(key, out var value) ? $"{key}={value}" : line.TrimEnd('\r');
        }).ToList();
        lines.AddRange(left.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
        return string.Join('\n', lines) + "\n";
    }

    // MARK: Starting

    /// <summary>
    /// The microphone needs the sound on: -no-audio takes the emulator's whole audio away. Without -allow-host-audio the phone
    /// hears silence. The camera's lines in the file always stay the made-up scene: only the arguments of this one start name the
    /// computer's camera, so a phone started with Camera off can't have it left over from an earlier start.
    /// </summary>
    public static AndroidMedia Media(bool sound, bool microphone, bool camera)
    {
        var hears = sound && microphone;
        var arguments = new List<string>();
        if (!sound) arguments.Add("-no-audio");
        if (hears) arguments.Add("-allow-host-audio");
        if (camera) arguments.AddRange(["-camera-back", "webcam0", "-camera-front", "webcam0"]);
        return new(arguments, new Dictionary<string, string> { ["hw.audioInput"] = hears ? "yes" : "no", ["hw.camera.back"] = "emulated", ["hw.camera.front"] = "emulated" });
    }

    /// <summary>
    /// The emulator's command line: no window, always a fresh start, and a control line that listens on this computer only and
    /// wants a password (-grpc alone would listen to the whole network without one). <paramref name="added"/> is the added
    /// storage's file: it goes where a memory card would, the one place Android looks for a disk to join.
    /// </summary>
    public static IReadOnlyList<string> Arguments(int port, int control, string graphics, AndroidMedia media, string? added) =>
    [
        "-avd", Avd, "-ports", $"{port},{port + 1}", "-no-window", "-no-snapshot", "-gpu", graphics,
        "-grpc", $"{control}", "-grpc-use-token", "-no-metrics", "-no-location-ui", "-crash-report-mode", "never", .. media.Arguments,
        .. added is null ? Array.Empty<string>() : ["-sdcard", added],
    ];

    // MARK: Ports

    /// <summary>The emulator's console ports adb looks at by itself: even, 5554 to 5584; adb's own is the next one up.</summary>
    public static readonly IReadOnlyList<int> Ports = Enumerable.Range(0, 16).Select(n => 5554 + n * 2).ToList();
    /// <summary>The phone's name for adb, so each phone keeps the port it first got.</summary>
    public static string Serial(int port) => $"emulator-{port}";
    /// <summary>Its own port if that is free now, else the first one free that no other phone keeps, else any free one.</summary>
    public static int? Port(int? kept, IReadOnlySet<int> others, Func<int, bool> isFree)
    {
        if (kept is { } own && Ports.Contains(own) && isFree(own)) return own;
        return Ports.Cast<int?>().FirstOrDefault(port => !others.Contains(port!.Value) && isFree(port.Value)) ?? Ports.Cast<int?>().FirstOrDefault(port => isFree(port!.Value));
    }

    // MARK: Clipboard

    /// <summary>Android hands a copy to an app in one piece of at most 1 MB, two bytes a letter.</summary>
    public const int ClipboardLimit = 400_000;

    // MARK: Words

    /// <summary>The emulator says its own reason in its log; the last such line helps more than "it stopped".</summary>
    public static string LastWords(string log) =>
        log.Split('\n').Select(line => ReasonPattern().Match(line.TrimEnd('\r'))).LastOrDefault(match => match.Success)?.Groups[1].Value.Trim() ?? "";

    [GeneratedRegex("^[0-9a-f]{40}$")] private static partial Regex Sha1Pattern();
    [GeneratedRegex(@"^android-\d+(\.\d+)?$")] private static partial Regex SystemPattern();
    [GeneratedRegex(@"^(?:FATAL|ERROR)\s*\|\s*(.+)$")] private static partial Regex ReasonPattern();
}
