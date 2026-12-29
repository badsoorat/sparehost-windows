using System.Globalization;
using System.Text.RegularExpressions;

namespace Sparehost.Engine;

/// <summary>
/// Turns `sparehost create`'s lines (the ones a terminal shows, see Say) into what a card shows while a machine is made: one
/// line saying what happens, a bar, and one line under it with how much is done.
/// </summary>
public sealed partial class SetupProgress(string title)
{
    /// <summary>For a request: "Ubuntu 26.04 LTS", "Windows 11", "Android 14"; just the system's name when no version was asked for.</summary>
    public SetupProgress(CreateRequest request) : this(TitleOf(request)) => asSaid = request.Os is GuestOS.MacOS or GuestOS.IOS;

    /// <summary>macOS and iPhone: the steps are those of the tool that makes the machine, so its lines are shown as they are.</summary>
    readonly bool asSaid;

    public SetupState State { get; private set; } = new("Starting…", null, null, null, false);
    /// <summary>What went wrong, once the setup said so ("sparehost: ..."); shown when its process ends.</summary>
    public string? LastError { get; private set; }

    static string TitleOf(CreateRequest request) =>
        new Machine { Os = request.Os, OsVersion = request.Os == GuestOS.MacOS ? MacVersion(request.Version) : request.Version }.VersionTitle ?? SystemName.Of(request.Os);

    /// <summary>A macOS is asked for by the tool's word ("tahoe"); the card says its number, as the made machine will.</summary>
    static string? MacVersion(string? asked)
    {
        try { return Apple.ReimsCtl.Release(asked).Version; }
        catch (Failure) { return asked; }
    }

    /// <summary>Reads one line; true if anything shown changed.</summary>
    public bool Read(string line)
    {
        var before = State;
        var percent = Percent(line);
        bool Is(string start) => line.StartsWith(start, StringComparison.Ordinal);

        if (Is("sparehost: ")) { LastError = line["sparehost: ".Length..]; return false; }
        else if (asSaid)
        {
            // "downloading: 37% of 850 MB, about 2 min left": what happens, and under the bar how far it is.
            var at = percent is null ? -1 : line.IndexOf(": ", StringComparison.Ordinal);
            if (line.Length == 0) return false;
            if (at > 0 && Percent(line[..at]) is null) Show(line[..at], percent, line[(at + 2)..]); else Show(line, percent);
        }
        else if (Is("Waiting for the other")) Show($"Waiting for the other setup's download of {title}…");
        else if (Is("Downloading "))
        {
            var from = Is("Downloading Ubuntu") ? " from Canonical" : Is("Downloading Android") ? " from Google" : "";
            var amount = percent is null ? null : Sizes(line) is { } sizes ? $"{sizes.Done} GB of {sizes.Total} GB · {percent}%" : $"{percent}%";
            Show($"Step 1 of 2: downloading {title}{from}", percent, amount);
        }
        else if (Is("Checking the ")) Show("Checking the download…");
        else if (Is("Using the cached")) Show($"Using {title}, already on this computer…");
        else if (Is("Finding Ubuntu")) Show($"Asking Canonical for {title}…");
        else if (Is("Finding Android")) Show($"Asking Google for {title}…");
        else if (Is("Finding ")) Show($"Finding {title}…");
        else if (Is("Installing Ubuntu:") && percent is not null) Show("Step 2 of 2: adding Ubuntu's desktop", percent, $"{percent}% done");
        else if (Is("Installing Ubuntu")) Show("Step 2 of 2: adding Ubuntu's desktop", 0);
        else if (Is("Installing ")) Show($"Step 2 of 2: installing {title}{(percent is null ? "…" : "")}", percent, percent is null ? null : $"{percent}% installed");
        else if (Is("Android is ready")) Show("Step 2 of 2: starting it…", 100);
        else if (Is("Ubuntu is installed") || Is("Windows is installed") || Is("Android is installed")) Show($"{title} is installed. Starting it…", 100);
        else return false;
        return State != before;
    }

    void Show(string status, int? percent = null, string? amount = null) => State = State with { Status = status, Percent = percent, Amount = amount };

    /// <summary>The setup's process ended.</summary>
    internal void Finish(string? error) => State = State with { Error = error, Finished = error is null, Percent = error is null ? 100 : State.Percent };

    static int? Percent(string line) => PercentPattern().Match(line) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var percent) ? Math.Min(percent, 100) : null;

    /// <summary>"(1.8 / 19.8 GB)" gives "1.8" and "19.8".</summary>
    static (string Done, string Total)? Sizes(string line)
    {
        var match = SizePattern().Match(line);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var done)
            || !double.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var total)) return null;
        return (done.ToString("0.0", CultureInfo.InvariantCulture), total.ToString("0.0", CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"(\d+)%")] private static partial Regex PercentPattern();
    [GeneratedRegex(@"\(([\d.]+) / ([\d.]+) GB\)")] private static partial Regex SizePattern();
}
