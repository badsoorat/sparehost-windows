namespace Sparehost.Engine.Apple;

/// <summary>
/// The notice a person agrees to once, in the app, before the first macOS or iPhone machine. The mark is kept with the app's
/// own settings (settings.json); the command line only reads it. It is a promise asked for, not a lock: any program that runs as
/// this person could write the mark too, as with Google's terms for Android.
/// </summary>
public static class AppleNotice
{
    const string Key = "appleNoticeAgreed";

    public const string NotAgreed = "Apple's notice isn't agreed yet: in Sparehost, choose New Virtual Machine, then macOS or iPhone, read it and click “I understand, continue”. Only a person can.";

    public static bool IsAgreed(Store store)
    {
        using var settings = new AppSettings(store);
        return settings.Remembered(Key) == "yes";
    }

    /// <summary>Called by the app when the person clicked the button. Nothing else in Sparehost calls it.</summary>
    public static void Agree(Store store)
    {
        using var settings = new AppSettings(store);
        settings.Remember(Key, "yes");
    }

    public static string Heading => "macOS and iOS belong to Apple";

    /// <summary>The notice under its heading: paragraphs with an empty line between them. <paramref name="tool"/>: "reims-ctl", "vphone-linux", ...</summary>
    public static string Text(string tool) => string.Join("\n\n",
        $"Apple's {Spelling.Licence} allows macOS and iOS only on Apple's own hardware. Running them on this PC is outside that {Spelling.Licence}, and that choice is yours, not Sparehost's.",
        $"Sparehost contains nothing from Apple. The tool you installed ({tool}) downloads Apple's files from Apple to this PC and changes how they start.",
        "This is experimental. Sparehost's makers have never started one of these on a real PC.",
        "No App Store and no Apple ID sign-in.");
}

/// <summary>Sentences both Apple kinds use.</summary>
public static class AppleWords
{
    public const string Experimental = "Experimental. Never started on a real PC.";

    /// <param name="what">"macOS" or "iPhone".</param>
    public static string NeedsIntelOrAmd(string what) => $"{what} machines need a PC with an Intel or AMD processor. This PC has an Arm processor.";

    /// <param name="found">The version the tool says it is; empty when it says none.</param>
    public static string UnknownVersion(string tool, string found, string testedWith) =>
        $"This version of {tool} ({(found.Length == 0 ? "unknown" : found)}) is not one Sparehost knows. Sparehost was written for {testedWith}.";

    /// <param name="page">The address of the project's own page.</param>
    public static string ToolMissing(string tool, string page) =>
        $"{tool} isn't on this PC, or Sparehost can't find it. It is a separate project by other people, unsigned and experimental, and Sparehost doesn't install it. Its page: {page}";

    /// <summary>A command that took too long, and was ended.</summary>
    public static string TookTooLong(string tool, TimeSpan limit, bool silent) =>
        $"{tool} {(silent ? "said nothing" : "didn't answer")} for {(limit.TotalMinutes >= 2 ? $"{limit.TotalMinutes:0} minutes" : $"{Math.Max(1, limit.TotalSeconds):0} seconds")}, so Sparehost ended that command. Try again.";

    public static string OwnWindow(string tool) => $"This machine runs in {tool}'s own window.";

    /// <summary>The answer to a screenshot, a click or a key.</summary>
    public static string NoScreen(string tool) => $"This machine's screen is in {tool}'s own window, so Sparehost can't see or press it yet.";
}
