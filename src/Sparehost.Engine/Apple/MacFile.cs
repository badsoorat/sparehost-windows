using System.Text.Json.Serialization;

namespace Sparehost.Engine.Apple;

public sealed partial record AppleFile
{
    /// <summary>macOS: Apple's installer still has to be gone through by a person. Taken away by "finish-install".</summary>
    [JsonPropertyName("installerPending")] public bool? InstallerPending { get; init; }
    /// <summary>macOS: how big the disk is that the tool made; machine.json may ask for more, which is added at the next start.</summary>
    [JsonPropertyName("toolDiskGiB")] public int? ToolDiskGiB { get; init; }
    /// <summary>macOS: what to type inside it since its disk was made bigger. Nothing tells Sparehost that it was done, so it stays.</summary>
    [JsonPropertyName("diskSteps")] public IReadOnlyList<string>? DiskSteps { get; init; }
}
