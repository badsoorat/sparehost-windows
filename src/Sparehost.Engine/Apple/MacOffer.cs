namespace Sparehost.Engine.Apple;

/// <summary>
/// What the New page shows for macOS: whether the tool is on this PC, what stops a machine from being made, and what the
/// person should know first. MacKind.OfferAsync asks; creating asks the same questions again.
/// </summary>
/// <param name="Program">Where the tool is; null when it isn't found.</param>
/// <param name="Version">"2026-12-28.5b25cbd"; null when it isn't found or doesn't say.</param>
/// <param name="Problem">One sentence that stops it; null when a machine can be made.</param>
/// <param name="Warnings">Shown; they stop nothing. The tool's own doctor is among them.</param>
public sealed record MacOffer(string? Program, string? Version, string? Problem, IReadOnlyList<string> Warnings)
{
    public const string Tool = ReimsCtl.Name, Page = ReimsCtl.Page;
    public static IReadOnlyList<MacRelease> Releases => ReimsCtl.Releases;

    public bool IsToolFound => Program is not null;
    internal bool PlainGraphics { get; init; }
}
