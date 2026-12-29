namespace Sparehost.Engine.Qemu;

/// <summary>
/// Words that come from inside a machine and may end in this computer's terminal, logs or windows. Whatever runs inside can
/// write them, so they lose what a terminal would obey (control characters) and what would make text read backwards, and
/// they have a longest length.
/// </summary>
static class GuestText
{
    const int LongestSentence = 300, LongestValue = 4000, LongestName = 64, MostValues = 100;

    /// <summary>One line: an error's words.</summary>
    public static string Sentence(string text) => Harmless(text, LongestSentence, lines: false).Trim();

    /// <summary>A value of an answer. Its lines stay: a helper's steps are one a line.</summary>
    public static string Value(string text) => Harmless(text, LongestValue, lines: true);

    /// <summary>Puts one of an answer's values with the others.</summary>
    public static void Add(Dictionary<string, string> values, string name, string text)
    {
        if (values.Count < MostValues) values[Harmless(name, LongestName, lines: false)] = Value(text);
    }

    static string Harmless(string text, int longest, bool lines)
    {
        if (text.Length > longest) text = text[..(char.IsHighSurrogate(text[longest - 1]) ? longest - 1 : longest)];
        return string.Concat(text.Replace("\r\n", "\n").Select(c => lines && c == '\n' ? c : IsHarmful(c) ? ' ' : c));
    }

    /// <summary>C0, DEL and C1; Unicode's own line ends; the marks that turn the direction of writing around.</summary>
    static bool IsHarmful(char c) => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
}
