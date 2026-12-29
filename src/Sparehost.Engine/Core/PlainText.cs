using System.Text;

namespace Sparehost.Engine;

/// <summary>
/// Words that may come from inside a machine, before they reach a terminal or a log. A terminal obeys control characters, so
/// a system inside a machine could move the cursor, change what was printed before, or worse: they are taken out, and the
/// length has a limit. The marks that turn the direction of writing go too: with them a line can read as another one.
/// </summary>
public static class PlainText
{
    /// <summary>The longest message, and the longest value of an answer, that is shown.</summary>
    public const int Message = 2000, Value = 16_000;

    /// <summary>One line without control characters (C0, DEL, C1) and direction marks; line ends and tabs become a space.</summary>
    public static string Line(string? text, int most = Message) => Clean(text, most, lines: false);

    /// <summary>The same, but its line ends stay.</summary>
    public static string Lines(string? text, int most = Value) => Clean(text, most, lines: true);

    static bool IsHarmful(char c) => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';

    static string Clean(string? text, int most, bool lines)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= most && !text.Any(IsHarmful)) return text;
        var plain = new StringBuilder(Math.Min(text.Length, most + 1));
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
            if (c == '\n' && lines) { }
            else if (c is '\n' or '\r' or '\t') c = ' ';
            else if (IsHarmful(c)) continue;
            if (plain.Length == most)
            {
                if (char.IsHighSurrogate(plain[^1])) plain.Length--;   // half a character
                return plain.Append('…').ToString();
            }
            plain.Append(c);
        }
        return plain.ToString();
    }
}
