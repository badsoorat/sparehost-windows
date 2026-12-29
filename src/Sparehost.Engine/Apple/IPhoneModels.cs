using System.Text.RegularExpressions;

namespace Sparehost.Engine.Apple;

/// <summary>A model vphone-windows can make, with the iOS it gets and its screen in points.</summary>
public sealed record PhoneModel(string Id, string Name, string Ios, int Width, int Height)
{
    /// <summary>The ones `vphone-make.ps1 -Device` takes in 0.6.1. The first is its own default.</summary>
    public static readonly IReadOnlyList<PhoneModel> All =
    [
        new("iPhone17,3", "iPhone 16", "27.0.1", 430, 932),
        new("iPhone19,4", "iPhone Duo", "27.1", 466, 678),
        new("iPad16,1", "iPad mini", "27.0.1", 744, 1133),
    ];

    /// <summary>By Apple's identifier or by its name.</summary>
    public static PhoneModel? Find(string? word) =>
        All.FirstOrDefault(model => string.Equals(model.Id, word, StringComparison.OrdinalIgnoreCase) || string.Equals(model.Name, word, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A finished phone of the tool's, which a Sparehost machine can point at.</summary>
/// <param name="Name">What the tool calls it: its folder's name.</param>
/// <param name="Model">Apple's identifier, "iPhone17,3"; null when its folder doesn't say.</param>
/// <param name="UsedBy">The Sparehost machine that points at it already, or null.</param>
public sealed partial record PhoneEntry(string Name, string Folder, string? Model, string? UsedBy = null)
{
    /// <summary>"iPhone 16", "iPhone18,1", or "iPhone" when the model isn't known.</summary>
    public string ModelName => PhoneModel.Find(Model)?.Name ?? Model ?? "iPhone";

    /// <summary>The model in a phone folder's config.plist.</summary>
    internal static string? ModelIn(string? plist) => plist is not null && ModelPattern().Match(plist) is { Success: true } match ? match.Groups[1].Value : null;

    [GeneratedRegex(@"<key>guestProductType</key>\s*<string>([A-Za-z]+\d+,\d+)</string>")] private static partial Regex ModelPattern();
}

/// <summary>
/// How `create --ios --phone X` travels in a CreateRequest: as its Device, marked, so it can't be mistaken for a model to make.
/// </summary>
public static class PhoneRequests
{
    const string Mark = "phone:";

    /// <summary>This request, for a phone that exists already. <paramref name="phone"/>: its name in the tool, or its folder.</summary>
    public static CreateRequest Linking(this CreateRequest request, string phone) => request with { Device = Mark + phone };

    /// <summary>The phone to link; null when a new one is to be made.</summary>
    public static string? LinkedPhone(this CreateRequest request) =>
        request.Os == GuestOS.IOS && request.Device?.StartsWith(Mark, StringComparison.Ordinal) == true ? request.Device[Mark.Length..] : null;
}
