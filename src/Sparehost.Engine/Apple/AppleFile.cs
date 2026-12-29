using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sparehost.Engine.Apple;

/// <summary>
/// apple.json in a machine's folder: what the tool calls this machine, written when it is made and never guessed again. One
/// record for both kinds; a value that a kind doesn't use is left out of the file.
/// </summary>
public sealed partial record AppleFile
{
    const string Name = "apple.json";

    /// <summary>macOS: the machine's name in reims-ctl.</summary>
    [JsonPropertyName("vmName")] public string? VmName { get; init; }
    /// <summary>iPhone: the full path of the tool's folder for this phone.</summary>
    [JsonPropertyName("phoneFolder")] public string? PhoneFolder { get; init; }
    /// <summary>iPhone on Linux: the phone's name in vphone-linux.</summary>
    [JsonPropertyName("phoneName")] public string? PhoneName { get; init; }
    /// <summary>Sparehost made it, inside the machine's folder. False: it was there before and only linked, so it is never deleted.</summary>
    [JsonPropertyName("madeBySparehost")] public bool MadeBySparehost { get; init; }

    /// <summary>Null when the file is missing or unreadable.</summary>
    public static AppleFile? Load(string machineDirectory)
    {
        try { return JsonSerializer.Deserialize<AppleFile>(File.ReadAllBytes(Path.Combine(machineDirectory, Name)), EngineJson.Options); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Written in one step, readable by its owner only, like machine.json.</summary>
    public void Save(string machineDirectory)
    {
        Directory.CreateDirectory(machineDirectory);
        var file = Path.Combine(machineDirectory, Name);
        var part = $"{file}.part-{Environment.ProcessId}";
        File.WriteAllBytes(part, JsonSerializer.SerializeToUtf8Bytes(this, EngineJson.Options));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(part, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(part, file, overwrite: true);
    }
}
