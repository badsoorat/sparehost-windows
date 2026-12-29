namespace Sparehost.Engine;

/// <summary>The key names agents use ("cmd+space", "ctrl+alt+t", "return") as Linux evdev codes. The names are the Mac app's.</summary>
public static class KeyNames
{
    public const int LeftMeta = 125, LeftCtrl = 29, LeftAlt = 56, LeftShift = 42;
    /// <summary>A phone's own buttons.</summary>
    public const int Home = 172, Back = 158, Recents = 580, Power = 116, VolumeUp = 115, VolumeDown = 114;

    static readonly Dictionary<string, int> Keys = Make();

    static Dictionary<string, int> Make()
    {
        var keys = new Dictionary<string, int>
        {
            ["return"] = 28, ["enter"] = 28, ["tab"] = 15, ["space"] = 57, ["escape"] = 1, ["esc"] = 1,
            // As in the Mac app: "delete" is the key that deletes to the right, "backspace" the one that deletes to the left.
            ["backspace"] = 14, ["delete"] = 111, ["forwarddelete"] = 111, ["insert"] = 110,
            ["home"] = 102, ["end"] = 107, ["pageup"] = 104, ["pagedown"] = 109, ["up"] = 103, ["down"] = 108, ["left"] = 105, ["right"] = 106,
            ["menu"] = 127, ["apps"] = 127, ["capslock"] = 58, ["printscreen"] = 99,
            ["-"] = 12, ["="] = 13, ["["] = 26, ["]"] = 27, [";"] = 39, ["'"] = 40, ["`"] = 41, ["\\"] = 43, [","] = 51, ["."] = 52, ["/"] = 53,
            ["f11"] = 87, ["f12"] = 88, ["0"] = 11,
        };
        for (var n = 1; n <= 9; n++) keys[n.ToString()] = n + 1;
        for (var n = 1; n <= 10; n++) keys[$"f{n}"] = 58 + n;
        foreach (var (row, first) in new[] { ("qwertyuiop", 16), ("asdfghjkl", 30), ("zxcvbnm", 44) })
            for (var i = 0; i < row.Length; i++) keys[row[i].ToString()] = first + i;
        return keys;
    }

    static readonly Dictionary<string, int> PhoneKeys = new()
    {
        ["home"] = Home, ["back"] = Back, ["recents"] = Recents, ["apps"] = Recents, ["lock"] = Power, ["power"] = Power,
        ["volumeup"] = VolumeUp, ["volumedown"] = VolumeDown, ["return"] = 28, ["enter"] = 28, ["tab"] = 15, ["escape"] = 1, ["esc"] = 1, ["space"] = 57,
        ["backspace"] = 14, ["delete"] = 14, ["forwarddelete"] = 111, ["up"] = 103, ["down"] = 108, ["left"] = 105, ["right"] = 106,
        ["pageup"] = 104, ["pagedown"] = 109, ["end"] = 107, ["search"] = 217, ["menu"] = 139,
    };

    static int? Modifier(string word) => word switch
    {
        "cmd" or "command" or "super" or "win" or "windows" or "meta" => LeftMeta,
        "ctrl" or "control" => LeftCtrl,
        "alt" or "option" => LeftAlt,
        "shift" => LeftShift,
        _ => null,
    };

    /// <summary>The codes to press, in order: the modifiers, then the key. A modifier alone is a press too ("super" opens Activities).</summary>
    public static IReadOnlyList<int> Parse(string chord, GuestOS os)
    {
        if (os is GuestOS.Android or GuestOS.IOS)
        {
            var key = chord.ToLowerInvariant();
            return PhoneKeys.TryGetValue(key, out var button) ? [button]
                : throw new Failure($"Unknown key: {key}. Keys: {string.Join(", ", PhoneKeys.Keys.Order(StringComparer.Ordinal))}");
        }
        var parts = chord.ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries);
        var unknown = new Failure($"Unknown key: {chord}. Example: {(os == GuestOS.Windows ? "win+r" : "cmd+space")}, return, ctrl+a");
        if (parts.Length == 0) throw unknown;
        var codes = new List<int>();
        foreach (var part in parts[..^1]) codes.Add(Modifier(part) ?? throw new Failure($"Unknown modifier: {part}"));
        codes.Add(Modifier(parts[^1]) ?? (Keys.TryGetValue(parts[^1], out var code) ? code : throw unknown));
        return codes;
    }
}
