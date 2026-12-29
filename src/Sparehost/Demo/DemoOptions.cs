namespace Sparehost.Demo;

/// <summary>
/// SPAREHOST_DEMO makes the app show made-up machines: the way to take design pictures and to try every screen without making
/// anything. "1", or words with ";" between them: show=PLACE, size=WIDTHxHEIGHT, empty, no-android, terms, update, host, no-qemu.
/// PLACE: machine:NAME, settings, settings:NAME, new:ubuntu, new:windows, new:android, new:macos, new:ios, delete:NAME,
/// rename:NAME, shutdown:NAME, message:WORDS (an error above the page), ready:NAME (as if its setup had just finished).
/// </summary>
public sealed record DemoOptions
{
    public bool Empty { get; init; }
    public bool NoAndroid { get; init; }
    /// <summary>Google's terms and Apple's notice have not been agreed to yet.</summary>
    public bool Terms { get; init; }
    /// <summary>An update waits for Sparehost to quit.</summary>
    public bool Update { get; init; }
    /// <summary>Something is missing on this computer.</summary>
    public bool HostTrouble { get; init; }
    /// <summary>QEMU is missing: machines don't start until its button has been pressed.</summary>
    public bool NoQemu { get; init; }
    public string? Show { get; init; }
    public (int Width, int Height)? Size { get; init; }

    /// <summary>Null: the real app.</summary>
    public static DemoOptions? Wanted => Environment.GetEnvironmentVariable("SPAREHOST_DEMO") is { Length: > 0 } words and not "0" ? Parse(words) : null;

    /// <summary>A folder beside the usual one: nothing the demo writes (errors, screenshots) lies among real machines.</summary>
    public static Sparehost.Engine.Store Store => new(Path.TrimEndingDirectorySeparator(new Sparehost.Engine.Store().Root) + "-demo");

    static DemoOptions Parse(string words)
    {
        var options = new DemoOptions();
        foreach (var word in words.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            options = word switch
            {
                "empty" => options with { Empty = true },
                "no-android" => options with { NoAndroid = true },
                "terms" => options with { Terms = true },
                "update" => options with { Update = true },
                "host" => options with { HostTrouble = true },
                "no-qemu" => options with { NoQemu = true },
                _ when word.StartsWith("show=", StringComparison.Ordinal) => options with { Show = word["show=".Length..] },
                _ when word.StartsWith("size=", StringComparison.Ordinal) && word["size=".Length..].Split('x') is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height)
                    => options with { Size = (width, height) },
                _ => options,
            };
        return options;
    }
}
