using Sparehost.Engine;

namespace Sparehost.Demo;

/// <summary>
/// A made-up machine's screen: a quiet picture, ten times a second, with everything it was sent written on it. It shows that
/// drawing, the pointer, the wheel and keys all arrive where they should.
/// </summary>
sealed class DemoScreen : IScreen, IDisposable
{
    readonly GuestOS os;
    readonly object gate = new();
    readonly Timer timer;
    readonly DemoCanvas canvas;
    readonly byte[] backdrop, frame;
    readonly HashSet<int> down = [];
    readonly List<(int X, int Y, long At)> touches = [];
    string typed = "", lastKeys = "none yet", lastTouch = "none yet";
    int px, py, wheel, step;
    PointerButtons buttons;
    bool painting, disposed;

    public DemoScreen(GuestOS os)
    {
        this.os = os;
        (Width, Height) = os == GuestOS.Android ? (1080, 2400) : (1280, 800);
        (px, py) = (Width / 2, Height / 3);
        frame = new byte[Width * Height * 4];
        backdrop = Backdrop();
        canvas = new DemoCanvas(Width, Height);
        Paint();
        timer = new Timer(_ => Tick(), null, 100, 100);
    }

    public int Width { get; }
    public int Height { get; }
    public bool IsTouch => os == GuestOS.Android;
    public event Action<int, int, int, int>? Damaged;

    public (int Width, int Height) CopyFrame(ref byte[] into)
    {
        lock (gate)
        {
            if (into.Length < frame.Length) into = new byte[frame.Length];
            frame.CopyTo(into, 0);
        }
        return (Width, Height);
    }

    public void Pointer(int x, int y, PointerButtons now)
    {
        lock (down)
        {
            if (IsTouch && now != 0) { touches.Add((x, y, Environment.TickCount64)); lastTouch = $"{x}, {y}"; }
            (px, py, buttons) = (x, y, now);
        }
    }

    public void Scroll(int dx, int dy) { lock (down) wheel += dy; }

    public void Key(int code, bool pressed)
    {
        lock (down)
        {
            if (!pressed) { down.Remove(code); return; }
            down.Add(code);
            lastKeys = string.Join(" + ", down.OrderBy(c => c is 29 or 97 or 42 or 54 or 56 or 100 or 125 ? 0 : 1).Select(DemoKeys.Name));
            var shift = down.Contains(42) || down.Contains(54);
            if (down.Overlaps([29, 97, 56, 125])) return;
            if (code == 14) typed = typed.Length > 0 ? typed[..^1] : "";
            else if (code == 28) typed = "";
            else if (DemoKeys.Letter(code, shift) is { } c) typed += c;
            if (typed.Length > 34) typed = typed[^34..];
        }
    }

    public Task TypeAsync(string text, CancellationToken cancel = default) { lock (down) typed += text; return Task.CompletedTask; }

    void Tick()
    {
        lock (canvas)
        {
            if (painting || disposed) return;
            painting = true;
            try { step++; Paint(); } finally { painting = false; }
        }
        Damaged?.Invoke(0, 0, Width, Height);
    }

    void Paint()
    {
        canvas.Load(backdrop);
        lock (down) if (IsTouch) Phone(); else Desktop();
        lock (gate) canvas.Save(frame);
    }

    // Blues and greens for one system, warm for another, so cards are told apart at a glance.
    byte[] Backdrop()
    {
        var (r, g, b) = os switch { GuestOS.Windows => (26, 82, 140), GuestOS.Android => (33, 92, 87), _ => (84, 51, 107) };
        var pixels = new byte[Width * Height * 4];
        double[][] circles = [.. Enumerable.Range(0, 5).Select(i => new[] { Width * (0.5 + 0.42 * Math.Sin(i * 1.9)), Height * (0.5 + 0.38 * Math.Cos(i * 2.6)), Math.Max(Width, Height) * (0.16 + i * 0.05) })];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                double light = 0;
                foreach (var c in circles) if ((x - c[0]) * (x - c[0]) + (y - c[1]) * (y - c[1]) < c[2] * c[2]) light += 0.07;
                var i = (y * Width + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2]) = ((byte)(b + (255 - b) * light), (byte)(g + (255 - g) * light), (byte)(r + (255 - r) * light));
            }
        return pixels;
    }

    const int Grey = 0x6B6B6B, Dark = 0x262626, White = 0xFFFFFF;

    void Desktop()
    {
        canvas.Box(0, 0, Width, 34, 0, 0x1E1E28);
        canvas.Text("Demo screen", 16, 7, 15, White, bold: true);
        canvas.Text(DateTime.Now.ToString("HH:mm:ss"), Width / 2 - 32, 7, 15, White);
        const int x = 300, y = 180, w = 680, h = 400;
        canvas.Box(x, y, w, h, 14, 0xFAFAFA);
        canvas.Text("This picture is made up", x + 32, y + 32, 26, Dark, bold: true);
        canvas.Text("It shows what reaches the virtual machine.", x + 32, y + 70, 17, Grey);
        string[] names = ["Typed", "Keys", "Pointer", "Buttons", "Wheel"];
        string[] values = [typed, lastKeys, $"{px}, {py}", buttons == 0 ? "none" : buttons.ToString(), wheel.ToString()];
        for (var i = 0; i < names.Length; i++)
        {
            canvas.Text(names[i], x + 32, y + 126 + i * 46, 18, Grey);
            var end = canvas.Text(values[i], x + 150, y + 125 + i * 46, 20, Dark, bold: true);
            if (i == 0 && step / 5 % 2 == 0) canvas.Box(end + 2, y + 126, 2, 24, 0, Dark);   // where typing goes
        }
        // The machine's own pointer: it is part of the picture.
        canvas.Shape([(px, py), (px, py + 20), (px + 5, py + 15), (px + 14, py + 14)], 0x0D0D0D);
    }

    void Phone()
    {
        canvas.Text(DateTime.Now.ToString("HH:mm"), 70, 50, 44, White, bold: true);
        canvas.Text(DateTime.Now.ToString("HH:mm"), 250, 300, 220, White);
        canvas.Text("Demo screen", 360, 560, 56, White);
        canvas.Box(80, 760, 920, 420, 60, 0xF4F7F6);
        string[] names = ["Touch", "Keys", "Typed"], values = [lastTouch, lastKeys, typed.Length > 18 ? typed[^18..] : typed];
        for (var i = 0; i < names.Length; i++)
        {
            canvas.Text(names[i], 140, 820 + i * 120, 44, Grey);
            canvas.Text(values[i], 380, 816 + i * 120, 48, Dark, bold: true);
        }
        for (var i = 0; i < 12; i++) canvas.Box(113 + i % 4 * 230, 1418 + i / 4 * 250, 164, 164, 82, 0x5E8F89 + i % 4 * 0x0A0A0A);
        var now = Environment.TickCount64;
        touches.RemoveAll(t => now - t.At > 700);
        foreach (var (x, y, _) in touches) canvas.Box(x - 50, y - 50, 100, 100, 50, 0xBFD6D3);
    }

    public void Dispose()
    {
        timer.Dispose();
        lock (canvas) { if (disposed) return; disposed = true; canvas.Dispose(); }
    }
}

/// <summary>Names and letters for the keys the demo screen writes out (a US keyboard).</summary>
static class DemoKeys
{
    const string Row1 = "1234567890-=", Row2 = "qwertyuiop[]", Row3 = "asdfghjkl;'`", Row4 = "zxcvbnm,./";
    const string Up1 = "!@#$%^&*()_+", Up3 = "ASDFGHJKL:\"~", Up4 = "ZXCVBNM<>?";

    public static char? Letter(int code, bool shift) => code switch
    {
        >= 2 and <= 13 => (shift ? Up1 : Row1)[code - 2],
        >= 16 and <= 27 => shift ? (code < 26 ? char.ToUpperInvariant(Row2[code - 16]) : "{}"[code - 26]) : Row2[code - 16],
        >= 30 and <= 41 => (shift ? Up3 : Row3)[code - 30],
        >= 44 and <= 53 => (shift ? Up4 : Row4)[code - 44],
        57 => ' ',
        _ => null,
    };

    public static string Name(int code) => code switch
    {
        1 => "Esc", 14 => "Backspace", 15 => "Tab", 28 => "Enter", 29 or 97 => "Ctrl", 42 or 54 => "Shift", 56 or 100 => "Alt", 57 => "Space",
        87 => "F11", 103 => "Up", 105 => "Left", 106 => "Right", 108 => "Down", 111 => "Delete", 116 => "Lock", 125 or 126 => "Windows",
        158 => "Back", 172 => "Home", 580 => "Recents",
        _ => Letter(code, true)?.ToString() ?? $"Key {code}",
    };
}
