namespace Sparehost.Engine.Android;

/// <summary>One of Google's texts to agree to: its name in Google's lists, a heading saying what it is for, and the text itself.</summary>
public sealed record AndroidTerms(string Id, string Heading, string Text);

/// <summary>
/// What the New dialog shows for Android: Google's versions as they are now, the terms still to agree to, and how much a choice
/// downloads. Load it when the person picks Android; when Terms(version) isn't empty show those texts with an Agree button
/// first, and call Agree only from that button.
/// </summary>
public sealed class AndroidOffer
{
    readonly AndroidPackages packages;
    readonly bool arm64, windows;

    /// <param name="windows">Null: what this computer runs.</param>
    internal AndroidOffer(AndroidPackages packages, bool arm64, bool? windows = null) { this.packages = packages; this.arm64 = arm64; this.windows = windows ?? OperatingSystem.IsWindows(); }

    /// <summary>Asks Google. Throws Failure with a sentence for the person (offer Try Again).</summary>
    public static async Task<AndroidOffer> LoadAsync(HostInfo host, CancellationToken cancel = default)
    {
        var offer = new AndroidOffer(await AndroidSdk.PackagesAsync(host.IsArm64, cancel), host.IsArm64);
        return offer.Versions.Count > 0 ? offer : throw new Failure("Google's list has no Android for this computer right now. Try again later.");
    }

    /// <summary>Newest first; Installed is looked up again each time.</summary>
    public IReadOnlyList<AndroidVersion> Versions => AndroidEmulator.Versions(packages, arm64, AndroidSdk.IsHere);
    /// <summary>The one picked at first.</summary>
    public AndroidVersion Recommended => AndroidEmulator.Pick(Versions, null)!;
    public IReadOnlyList<AndroidDevice> Devices => AndroidEmulator.Devices;

    /// <summary>"Android 14 (Recommended, 1.5 GB)", "Android 14 (on this computer)": a version's line in the list.</summary>
    public static string Label(AndroidVersion version)
    {
        var size = FormattableString.Invariant($"{version.Package.File.Bytes / 1e9:0.0} GB");
        return $"{version.Title} ({(version.Installed ? "on this computer" : version.Api == AndroidEmulator.Recommended ? "Recommended, " + size : size)})";
    }

    /// <summary>Google's terms the person hasn't agreed to yet for this version; empty once they have.</summary>
    public IReadOnlyList<AndroidTerms> Terms(AndroidVersion version) => Terms([version]);

    /// <summary>The same for several versions, each text once: Google has another one for some of the older Androids.</summary>
    public IReadOnlyList<AndroidTerms> Terms(IReadOnlyList<AndroidVersion> versions)
    {
        var needed = versions.SelectMany(version => AndroidSdk.Needed(version, packages, windows)).Distinct().ToList();
        return AndroidSdk.Terms(needed, packages).Select(id =>
        {
            List<string> uses = [.. needed.Any(package => package.License == id && package.Path is "emulator" or "platform-tools") ? ["THE EMULATOR"] : Array.Empty<string>()];
            var under = versions.Where(version => version.Package.License == id).ToList();
            if (under.Count == versions.Count) uses.Add("ANDROID ITSELF"); else uses.AddRange(under.Select(version => version.Title.ToUpperInvariant()));
            return new AndroidTerms(id, "FOR " + string.Join(", ", uses), packages.Licenses.GetValueOrDefault(id)?.Trim() ?? "");
        }).ToList();
    }

    /// <summary>The person clicked Agree under these texts. Nothing else may call this.</summary>
    public void Agree(IEnumerable<AndroidTerms> terms) => AndroidSdk.Agree(terms.Select(one => one.Id), packages);

    internal IReadOnlyList<AndroidPackage> Missing(AndroidVersion version) => AndroidSdk.Missing(version, packages, windows);
    /// <summary>What still has to be downloaded; 0 when it is all here.</summary>
    public long DownloadBytes(AndroidVersion version) => Missing(version).Sum(package => package.File.Bytes);
    /// <summary>Free space to have before Create.</summary>
    public long NeedBytes(AndroidVersion version) => AndroidEmulator.Needs(DownloadBytes(version));
    /// <summary>The storage sizes that fit once this Android has downloaded.</summary>
    public IReadOnlyList<int> StorageChoices(AndroidVersion version, long freeBytes) => ResourcePlan.NewSizes(GuestOS.Android, freeBytes - DownloadBytes(version) * 3);
}

/// <summary>
/// The New dialog's questions about Android, answered from Google's list, which is read once and kept. Agreed is false until
/// the list is here, so ask in this order: TextAsync, then (when Agreed isn't true by then) show the text with an Agree button,
/// and Agree from that button only. After that Versions, Devices and DownloadBytes answer at once.
/// </summary>
public sealed class AndroidDesk(HostInfo host)
{
    static readonly TimeSpan Fresh = TimeSpan.FromHours(1);
    readonly SemaphoreSlim reading = new(1, 1);
    AndroidOffer? offer;
    IReadOnlyList<AndroidTerms> shown = [];
    long readAt;

    /// <summary>Google's own page with the terms.</summary>
    public string Address => "https://developer.android.com/studio/terms";

    /// <summary>Reads Google's list, unless it was read within the hour. Throws Failure with a sentence for the person, for example offline.</summary>
    public async Task<AndroidOffer> LoadAsync(CancellationToken cancel = default)
    {
        await reading.WaitAsync(cancel);
        try
        {
            if (offer is null || Environment.TickCount64 - readAt > Fresh.TotalMilliseconds) (offer, readAt) = (await AndroidOffer.LoadAsync(host, cancel), Environment.TickCount64);
            return offer;
        }
        finally { reading.Release(); }
    }
    internal void Use(AndroidOffer other) => (offer, readAt) = (other, Environment.TickCount64);

    /// <summary>The person has agreed to everything the versions offered now need.</summary>
    public bool Agreed => offer is { } now && now.Terms(now.Versions).Count == 0;

    /// <summary>The texts still to agree to, each under a line saying what it is for; empty when there are none.</summary>
    public async Task<string> TextAsync(CancellationToken cancel = default)
    {
        var now = await LoadAsync(cancel);
        shown = now.Terms(now.Versions);
        return string.Join("\n\n\n", shown.Select(one => $"{one.Heading}\n\n{one.Text}"));
    }

    /// <summary>The person clicked Agree under the text TextAsync gave. Nothing else may call this.</summary>
    public void Agree()
    {
        if (offer is not { } now || shown.Count == 0) throw new Failure("Google's terms haven't been shown yet.");
        now.Agree(shown);
    }

    /// <summary>Newest first: Title is the name to show, Name the value of CreateRequest.Version. Empty before the list is here.</summary>
    public IReadOnlyList<AndroidVersion> Versions => offer?.Versions ?? [];
    /// <summary>The version to pick at first.</summary>
    public AndroidVersion? Recommended => AndroidEmulator.Pick(Versions, null);
    /// <summary>Name is both the name to show and the value of CreateRequest.Device.</summary>
    public static IReadOnlyList<AndroidDevice> Devices => AndroidEmulator.Devices;
    /// <summary>What a version (its Name; null: the recommended one) still downloads. 0 when all of it is here, and before the list is.</summary>
    public long DownloadBytes(string? version) => offer is { } now && AndroidEmulator.Pick(now.Versions, version) is { } picked ? now.DownloadBytes(picked) : 0;
}
