namespace Sparehost.Engine;

/// <summary>
/// Requests to end that a process gets while it still has something to finish politely. The first one, whoever sent it, starts
/// that. Only the person can ask for "now", by doing the same thing again (a second Ctrl+C). What the system sends never adds
/// up: one logoff can arrive as two or three messages, seconds apart.
/// </summary>
/// <param name="asked">Gets the request's number, and whether the person asked again. Called on the thread of the request.</param>
internal sealed class EndWishes(Action<int, bool> asked)
{
    /// <summary>What a person does on purpose; each is counted by itself.</summary>
    public const string Keys = "keys", Command = "command";

    readonly Dictionary<string, long> before = [];
    bool begun;

    /// <param name="person">What the person did; null when the system sent it, or when that can't be told.</param>
    public void Hear(int number, string? person = null) => Hear(number, person, Environment.TickCount64);

    internal void Hear(int number, string? person, long now)
    {
        var again = false;
        lock (before)
        {
            if (person is not null && before.TryGetValue(person, out var last))
            {
                // Two within a second are one: a wrapper around this program passes a key on that the terminal sent here as well.
                if (now - last < 1000) return;
                again = true;
            }
            else if (person is not null) before[person] = now;
            if (begun && !again) return;
            begun = true;
        }
        asked(number, again);
    }
}
