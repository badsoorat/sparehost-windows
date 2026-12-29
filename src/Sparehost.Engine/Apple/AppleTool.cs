namespace Sparehost.Engine.Apple;

/// <summary>A tool as this PC has it, for the app's New page.</summary>
/// <param name="Name">"vphone-linux".</param>
/// <param name="Page">The address of the project's own page.</param>
/// <param name="Location">Where it was found; null when it wasn't.</param>
/// <param name="Version">As the tool says it; null when it isn't known.</param>
/// <param name="Problem">One sentence saying why no machine can be made with it now; null when one can.</param>
/// <param name="Warning">A sentence that doesn't stop anything.</param>
public sealed record AppleTool(string Name, string Page, string TestedWith, string? Location, string? Version, string? Problem, string? Warning = null)
{
    public bool Found => Location is not null;
}
