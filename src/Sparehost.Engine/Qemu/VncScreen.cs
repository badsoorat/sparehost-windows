using System.Net.Sockets;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// For a window: the machine's own mouse pointer. While it is null the system inside draws its pointer into the picture (or
/// has none), so the window hides the computer's own pointer over the screen; otherwise the window shows this shape there.
/// </summary>
public interface IPointerShape
{
    PointerShape? Shape { get; }
    /// <summary>Raised on any thread.</summary>
    event Action? ShapeChanged;
}

/// <summary>
/// A QEMU machine's screen, keyboard and pointer over its VNC socket (RfbSession has the protocol). It stays connected while
/// the machine runs. Pictures come as fast as they change while someone listens to Damaged or has just used a key or the
/// pointer; otherwise about once a second, so a machine nobody looks at costs little.
/// </summary>
public sealed class VncScreen : IScreen, IPointerShape, IDisposable
{
    readonly Socket socket;
    readonly RfbSession session = new();
    readonly object gate = new();          // the session, the picture and what goes out
    readonly SemaphoreSlim typing = new(1, 1), wheel = new(1, 1);
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Action<string> log;
    readonly Func<char, string> cannotType;
    readonly Timer clock;
    readonly HashSet<int> keysHeld = [];
    bool asked = true;                     // an update is on its way (the first is asked for by the session itself)
    long usedUntil;                        // Environment.TickCount64: keys or the pointer were used just before this
    long tick;
    int pointerX, pointerY, pointerButtons;
    volatile bool closed;
    PointerShape? shape;

    VncScreen(Socket socket, Func<char, string> cannotType, Action<string> log)
    {
        this.socket = socket;
        this.cannotType = cannotType;
        this.log = log;
        session.Ready += () => ready.TrySetResult();
        session.PointerChanged += taken => shape = taken;
        clock = new Timer(_ => Tick(), null, 200, 200);
    }

    /// <summary>
    /// Connects to QEMU's screen socket. Returns once the screen's size is known. <paramref name="cannotType"/>: the words for
    /// a character no US keyboard has (they name the system inside).
    /// </summary>
    public static async Task<VncScreen> ConnectAsync(string path, Func<char, string> cannotType, Action<string> log, CancellationToken cancel = default)
    {
        var socket = await UnixSocket.ConnectAsync(path, cancel) ?? throw new Failure("The virtual machine's screen didn't answer.");
        var screen = new VncScreen(socket, cannotType, log);
        new Thread(screen.Read) { IsBackground = true, Name = "sparehost.screen" }.Start();
        try { await screen.ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException or SocketException)
        {
            screen.Dispose();
            if (e is OperationCanceledException) throw;
            throw new Failure("The virtual machine's screen didn't answer.");
        }
        return screen;
    }

    public int Width { get { lock (gate) return session.Width; } }
    public int Height { get { lock (gate) return session.Height; } }
    public bool IsTouch => false;
    public event Action<int, int, int, int>? Damaged;
    public PointerShape? Shape { get { lock (gate) return shape; } }
    public event Action? ShapeChanged;

    public (int Width, int Height) CopyFrame(ref byte[] into)
    {
        lock (gate)
        {
            if (into.Length < session.Pixels.Length) into = new byte[session.Pixels.Length];
            session.Pixels.CopyTo(into, 0);
            return (session.Width, session.Height);
        }
    }

    // MARK: The line

    void Read()
    {
        var buffer = new byte[1 << 20];
        var changes = new List<(int X, int Y, int W, int H)>();
        session.Updated += (x, y, w, h) => { asked = false; if (w > 0) changes.Add((x, y, w, h)); };
        try
        {
            while (true)
            {
                var count = socket.Receive(buffer);
                if (count == 0) break;
                PointerShape? before, after;
                lock (gate)
                {
                    before = shape;
                    session.Receive(buffer.AsSpan(0, count));
                    after = shape;
                    if (!asked && Quick) Ask();
                    Flush();
                }
                foreach (var (x, y, w, h) in changes) Damaged?.Invoke(x, y, w, h);
                changes.Clear();
                if (!ReferenceEquals(before, after)) ShapeChanged?.Invoke();
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        catch (Failure failure) { log("screen: " + failure.Message); }
        ready.TrySetException(new IOException("closed"));
        Dispose();
    }

    bool Quick => Damaged != null || Environment.TickCount64 < usedUntil;

    void Tick()
    {
        lock (gate)
        {
            if (closed || session.Width == 0) return;
            tick++;
            if (!Quick && tick % 5 != 0) return;
            session.StayQuick();
            if (!asked) Ask();
            Flush();
        }
    }

    void Ask() { asked = true; session.RequestUpdate(); }

    void Flush()
    {
        var bytes = session.TakeOutgoing();
        if (bytes.Length == 0 || closed) return;
        try { for (var sent = 0; sent < bytes.Length;) sent += socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }   // the machine stopped; the reader sees it too
    }

    void Used() { usedUntil = Environment.TickCount64 + 3000; if (!asked) Ask(); }

    // MARK: Input

    static int Bits(PointerButtons buttons) =>
        (buttons.HasFlag(PointerButtons.Left) ? 1 : 0) | (buttons.HasFlag(PointerButtons.Middle) ? 2 : 0) | (buttons.HasFlag(PointerButtons.Right) ? 4 : 0);

    public void Pointer(int x, int y, PointerButtons buttons)
    {
        lock (gate)
        {
            (pointerX, pointerY, pointerButtons) = (x, y, Bits(buttons));
            session.Pointer(x, y, pointerButtons);
            Used();
            Flush();
        }
    }

    public void Scroll(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        _ = TurnWheelAsync(dx, dy);
    }

    /// <summary>
    /// QEMU's mouse has one wheel (up and down). Sideways is Shift with the wheel, as on any PC mouse; programs read it so.
    /// Its queue holds 16 movements, so notches go one at a time.
    /// </summary>
    async Task TurnWheelAsync(int dx, int dy)
    {
        await wheel.WaitAsync();
        try
        {
            await Turn(dy);
            if (dx == 0) return;
            bool ours;
            lock (gate) ours = !keysHeld.Contains(UsKeyboard.LeftShift);
            if (ours) { Key(UsKeyboard.LeftShift, true); await Task.Delay(30); }
            await Turn(dx);
            if (ours) { await Task.Delay(30); Key(UsKeyboard.LeftShift, false); }
        }
        finally { wheel.Release(); }

        async Task Turn(int notches)
        {
            for (var i = 0; i < Math.Min(Math.Abs(notches), 1000) && !closed; i++)
            {
                lock (gate)
                {
                    session.Pointer(pointerX, pointerY, pointerButtons | (notches > 0 ? 16 : 8));
                    session.Pointer(pointerX, pointerY, pointerButtons);
                    Used();
                    Flush();
                }
                await Task.Delay(20);
            }
        }
    }

    public void Key(int evdevCode, bool down)
    {
        lock (gate) { Press(evdevCode, down); Used(); Flush(); }
    }

    void Press(int evdevCode, bool down)
    {
        if (PcKeys.FromEvdev(evdevCode) is not { } place) return;
        if (down) keysHeld.Add(evdevCode); else keysHeld.Remove(evdevCode);
        session.Key(place, down);
    }

    public async Task TypeAsync(string text, CancellationToken cancel = default)
    {
        text = text.Replace("\r\n", "\n");
        var keys = new List<(int Code, bool Shift)>(text.Length);
        foreach (var c in text) keys.Add(UsKeyboard.Key(c) ?? throw new Failure(cannotType(c)));
        await typing.WaitAsync(cancel);
        try
        {
            foreach (var (code, shift) in keys)
            {
                cancel.ThrowIfCancellationRequested();
                if (closed) throw new Failure("The machine stopped; the text isn't all typed.");
                var steps = KeyStrokes.Character(code, shift);
                lock (gate) { foreach (var (key, down) in steps) Press(key, down); Used(); Flush(); }
                await Task.Delay(KeyStrokes.RestAfter(steps.Length), CancellationToken.None);
            }
        }
        finally { typing.Release(); }
    }

    public void Dispose()
    {
        closed = true;
        clock.Dispose();
        socket.Dispose();
    }
}
