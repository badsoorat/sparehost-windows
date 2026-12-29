namespace Sparehost.Engine.Qemu;

/// <summary>
/// A Linux key code as the number QEMU's screen line takes: the PC keyboard's old scan code (AT set 1), with 0x80 for the
/// keys that were added later (arrows, the right Ctrl, the Super key). From QEMU's own key list (keycodemapdb).
/// </summary>
public static class PcKeys
{
    /// <summary>Null for a key a PC keyboard never had.</summary>
    public static byte? FromEvdev(int code) =>
        code is >= 1 and <= 88 and not (84 or 85) ? (byte)code : Later.TryGetValue(code, out var key) ? key : null;

    // Linux took its first 88 codes from the same old keyboard, so only the ones after them need a list.
    static readonly Dictionary<int, byte> Later = new()
    {
        [85] = 118, [89] = 115, [90] = 120, [91] = 119, [92] = 121, [93] = 112, [94] = 123, [95] = 92,          // Japanese keys
        [96] = 156, [97] = 157, [98] = 181, [99] = 84, [100] = 184, [101] = 91,                                  // keypad Enter, right Ctrl, keypad /, Print, right Alt
        [102] = 199, [103] = 200, [104] = 201, [105] = 203, [106] = 205, [107] = 207, [108] = 208, [109] = 209, // Home, up, Page Up, left, right, End, down, Page Down
        [110] = 210, [111] = 211, [112] = 239, [113] = 160, [114] = 174, [115] = 176, [116] = 222,              // Insert, Delete, mute, volume, power
        [117] = 89, [118] = 206, [119] = 198, [120] = 139, [121] = 126, [122] = 114, [123] = 113, [124] = 125,  // keypad =, Pause, keypad comma, Korean and Japanese keys
        [125] = 219, [126] = 220, [127] = 221,                                                                  // Super left, Super right, Menu
        [128] = 232, [129] = 133, [130] = 134, [131] = 135, [132] = 140, [133] = 248, [134] = 100, [135] = 101,
        [136] = 193, [137] = 188, [138] = 245, [139] = 158, [140] = 161, [141] = 102, [142] = 223, [143] = 227,
        [144] = 103, [145] = 104, [146] = 105, [148] = 159, [149] = 151, [150] = 130, [151] = 106, [152] = 146,
        [153] = 107, [154] = 166, [155] = 236, [156] = 230, [157] = 235, [158] = 234, [159] = 233, [160] = 163,
        [161] = 108, [162] = 253, [163] = 153, [164] = 162, [165] = 144, [166] = 164, [167] = 177, [168] = 152, // media keys
        [169] = 99, [171] = 129, [172] = 178, [173] = 231, [176] = 136, [177] = 117, [178] = 143, [179] = 246,
        [180] = 251, [181] = 137, [182] = 138,
        [183] = 93, [184] = 94, [185] = 95, [186] = 85, [187] = 131, [188] = 247, [189] = 132, [190] = 90,       // F13 to F24
        [191] = 116, [192] = 249, [193] = 109, [194] = 111,
        [200] = 168, [201] = 169, [202] = 171, [203] = 172, [204] = 173, [205] = 165, [206] = 175, [207] = 179,
        [208] = 180, [209] = 182, [210] = 185, [211] = 186, [212] = 187, [213] = 189, [214] = 190, [215] = 191,
        [216] = 192, [217] = 229, [218] = 194, [219] = 195, [220] = 196, [221] = 197, [222] = 148, [223] = 202,
        [224] = 204, [225] = 212, [226] = 237, [227] = 214, [228] = 215, [229] = 216, [230] = 217, [231] = 218,
        [232] = 228, [233] = 142, [234] = 213, [235] = 240, [236] = 241, [237] = 242, [238] = 243, [239] = 244,
    };
}

/// <summary>What a US keyboard types: the key (its Linux code) and whether Shift is held.</summary>
public static class UsKeyboard
{
    public const int LeftShift = 42;

    /// <summary>Null when no key of a US keyboard makes this character.</summary>
    public static (int Code, bool Shift)? Key(char c) => Keys.TryGetValue(c, out var key) ? key : null;

    static readonly Dictionary<char, (int, bool)> Keys = Make();

    static Dictionary<char, (int, bool)> Make()
    {
        var keys = new Dictionary<char, (int, bool)> { [' '] = (57, false), ['\n'] = (28, false), ['\t'] = (15, false) };
        // Each row of the keyboard, plain and with Shift, starting at the Linux code of its first key.
        void Row(int first, string plain, string shifted)
        {
            for (var i = 0; i < plain.Length; i++) { keys[plain[i]] = (first + i, false); keys[shifted[i]] = (first + i, true); }
        }
        Row(2, "1234567890-=", "!@#$%^&*()_+");
        Row(16, "qwertyuiop[]", "QWERTYUIOP{}");
        Row(30, "asdfghjkl;'`", "ASDFGHJKL:\"~");
        Row(43, "\\zxcvbnm,./", "|ZXCVBNM<>?");
        return keys;
    }
}

/// <summary>
/// Keys pressed as whole presses: a key goes down and up in one message to QEMU, whose keyboard then hands the machine one
/// movement every 8 ms. The system inside repeats a key that stays down for half a second, so nothing here (a busy computer,
/// a stretched sleep) may come between a key's down and its up.
/// </summary>
public static class KeyStrokes
{
    /// <summary>One typed character, Shift included. Linux codes.</summary>
    public static (int Code, bool Down)[] Character(int code, bool shift) =>
        shift ? [(UsKeyboard.LeftShift, true), (code, true), (code, false), (UsKeyboard.LeftShift, false)] : [(code, true), (code, false)];

    /// <summary>
    /// The rest after a press: longer than the keyboard takes to hand it over. Its queue holds 16 movements and silently drops
    /// the rest, which is how the Mac app once lost letters.
    /// </summary>
    public static TimeSpan RestAfter(int movements) => TimeSpan.FromMilliseconds(12 * movements);
}
