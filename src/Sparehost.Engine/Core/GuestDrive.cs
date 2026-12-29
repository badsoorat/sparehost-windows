namespace Sparehost.Engine;

/// <summary>
/// `sparehost action NAME ...`: looks at a machine's screen and uses its pointer and keyboard, as an agent does. Coordinates are
/// the screenshot's pixels. The verbs, their arguments and their answers are the Mac app's.
/// </summary>
public static class GuestDrive
{
    public static readonly IReadOnlySet<string> Verbs = new HashSet<string> { "status", "screenshot", "snapshot", "click", "move", "drag", "scroll", "type", "key" };

    /// <summary>How long to wait for a text to be typed.</summary>
    public static TimeSpan TypingTime(string text) => TimeSpan.FromSeconds(Math.Max(30, 10 + text.Length / 20.0));

    /// <summary>Wheel notches for a number of pixels: one notch is about 40, and any scroll is at least one.</summary>
    public static int Notches(int pixels) => pixels == 0 ? 0 : Math.Sign(pixels) * Math.Max(1, (int)Math.Round(Math.Abs(pixels) / 40.0, MidpointRounding.AwayFromZero));

    /// <summary>Does one action. <paramref name="exchange"/> is the machine's exchange folder: a screenshot lands there as image-ID.png.</summary>
    public static async Task<Dictionary<string, string>> RunAsync(string verb, IReadOnlyDictionary<string, string> arguments, IScreen? screen, Machine machine, string exchange, CancellationToken cancel = default)
    {
        if (screen is null || screen.Width <= 0 || screen.Height <= 0) throw NoPicture(machine);
        int width = screen.Width, height = screen.Height;
        bool touch = screen.IsTouch, twice = arguments.GetValueOrDefault("double") == "true";

        int Number(string key, int least, int most) =>
            arguments.TryGetValue(key, out var raw) && int.TryParse(raw, out var value) && value >= least && value <= most ? value
                : throw new Failure($"Invalid {key}; expected {least}...{most}");
        (int X, int Y) Point(string x = "x", string y = "y") => (Number(x, 0, width - 1), Number(y, 0, height - 1));
        Task Pause(int milliseconds) => Task.Delay(milliseconds, cancel);

        switch (verb)
        {
            case "status":
                return new()
                {
                    ["driver"] = machine.IsAndroid ? "emulator" : "direct", ["os"] = machine.Guest.Word(), ["width"] = width.ToString(), ["height"] = height.ToString(),
                    ["screenRecording"] = "true", ["accessibility"] = "true", ["version"] = AppVersion.Text,
                };

            case "screenshot" or "snapshot":
            {
                if (!Guid.TryParse(arguments.GetValueOrDefault("requestID"), out var id)) throw new Failure("Missing request id");
                byte[] picture = [];
                (width, height) = screen.CopyFrame(ref picture);
                if (width <= 0 || height <= 0) throw NoPicture(machine);
                var name = $"image-{id.ToString("D").ToUpperInvariant()}.png";
                new Mailbox(exchange, create: true).Write(Png.Encode(picture, width, height), name);
                return new() { ["image"] = name, ["width"] = width.ToString(), ["height"] = height.ToString() };
            }

            case "click":
            {
                var (x, y) = Point();
                var button = arguments.GetValueOrDefault("button") switch { "right" => PointerButtons.Right, "middle" => PointerButtons.Middle, _ => PointerButtons.Left };
                if (touch)
                {
                    // A finger. The right button is touch and hold.
                    var hold = button == PointerButtons.Right;
                    for (var i = 0; i < (twice && !hold ? 2 : 1); i++) await Press(x, y, PointerButtons.Left, hold ? 800 : 60, 80);
                }
                else
                {
                    screen.Pointer(x, y, PointerButtons.None);
                    await Pause(40);
                    // Ubuntu takes two clicks very close together as one, so there is a short rest between them.
                    for (var i = 0; i < (twice ? 2 : 1); i++) await Press(x, y, button, 40, machine.IsUbuntu ? 120 : 60);
                }
                break;
            }

            case "move":
            {
                if (touch) throw new Failure("A phone has no pointer to move. Use click (a tap) or drag (a swipe).");
                var (x, y) = Point();
                screen.Pointer(x, y, PointerButtons.None);
                break;
            }

            case "drag":
            {
                var start = Point(); var end = Point("x2", "y2");
                if (touch) { await Held(start, end, 18, 16, 0); break; }
                screen.Pointer(start.X, start.Y, PointerButtons.None);
                await Pause(40);
                var steps = Math.Clamp((int)(Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2)) / 12), 4, 30);
                await Held(start, end, steps, 15, 0);
                break;
            }

            case "scroll":
            {
                int dy = Number("dy", -1000, 1000), dx = arguments.ContainsKey("dx") ? Number("dx", -1000, 1000) : 0;
                var at = arguments.ContainsKey("x") ? Point() : (X: width / 2, Y: height / 2);
                if (touch)
                {
                    // Negative dy scrolls further down the page, which is a finger moving up; it rests before it lifts, so the
                    // page stops there instead of coasting on.
                    var end = (X: Math.Clamp(at.X + dx * 2, width / 10, width * 9 / 10), Y: Math.Clamp(at.Y + dy * 2, height / 10, height * 9 / 10));
                    await Held(at, end, 25, 16, 120);
                    break;
                }
                // With no place given, Ubuntu's pointer stays where it is; Windows' goes to the middle. Both as on the Mac.
                if (arguments.ContainsKey("x") || machine.IsWindows) { screen.Pointer(at.X, at.Y, PointerButtons.None); await Pause(20); }
                int down = -Notches(dy), right = -Notches(dx);
                for (; down != 0; down -= Math.Sign(down)) { screen.Scroll(0, Math.Sign(down)); await Pause(20); }
                for (; right != 0; right -= Math.Sign(right)) { screen.Scroll(Math.Sign(right), 0); await Pause(20); }
                break;
            }

            case "type":
            {
                if (!arguments.TryGetValue("text", out var text) || text.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(text) > 32768)
                    throw new Failure("Provide text (maximum 32 KiB)");
                await screen.TypeAsync(text, cancel);
                break;
            }

            case "key":
            {
                var pressed = new Stack<int>();
                try
                {
                    foreach (var code in KeyNames.Parse(arguments.GetValueOrDefault("key") ?? "", machine.Guest)) { screen.Key(code, true); pressed.Push(code); await Pause(20); }
                }
                finally   // no key is ever left held down
                {
                    while (pressed.TryPop(out var code)) { screen.Key(code, false); await Task.Delay(20, CancellationToken.None); }
                }
                break;
            }

            default: throw new Failure($"Unknown guest action: {verb}");
        }
        return [];

        async Task Press(int x, int y, PointerButtons button, int hold, int rest)
        {
            screen.Pointer(x, y, button);
            try { await Pause(hold); } finally { screen.Pointer(x, y, PointerButtons.None); }
            await Pause(rest);
        }

        // Moves with the button (or the finger) down; `hold`: it rests at the end before it lifts.
        async Task Held((int X, int Y) start, (int X, int Y) end, int steps, int each, int hold)
        {
            try
            {
                for (var step = 0; step <= steps; step++)
                {
                    screen.Pointer(start.X + (end.X - start.X) * step / steps, start.Y + (end.Y - start.Y) * step / steps, PointerButtons.Left);
                    await Pause(each);
                }
                if (hold > 0) await Pause(hold);
            }
            finally { screen.Pointer(end.X, end.Y, PointerButtons.None); }
        }
    }

    static Failure NoPicture(Machine machine) => new(machine.IsUbuntu
        ? $"“{machine.Name}” has no picture yet: its screen is still starting. Try again in a few seconds."
        : "Its screen has no picture yet. Try again in a few seconds.");
}

/// <summary>This Sparehost's version, "0.1.0".</summary>
public static class AppVersion
{
    public static string Text { get; } = typeof(AppVersion).Assembly.GetName().Version is { } version ? version.ToString(version.Revision > 0 ? 4 : 3) : "dev";
}
