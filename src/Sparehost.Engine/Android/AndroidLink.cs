using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Emulator = Android.Emulation.Control;

namespace Sparehost.Engine.Android;

/// <summary>
/// The emulator's control line: gRPC on a port of 127.0.0.1, with the password the emulator made for this start. Only this
/// computer can reach the port, and only this account can read the password.
/// </summary>
sealed class ControlLine : IDisposable
{
    readonly GrpcChannel channel;
    readonly Metadata password;
    public Emulator.EmulatorController.EmulatorControllerClient Client { get; }

    public ControlLine(int port, string token)
    {
        channel = GrpcChannel.ForAddress($"http://127.0.0.1:{port}", new GrpcChannelOptions
        {
            // A whole picture is 10 to 16 MB when it can't go through shared memory.
            MaxReceiveMessageSize = 64 << 20,
            HttpHandler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5), EnableMultipleHttp2Connections = false },
        });
        password = new() { { "authorization", $"Bearer {token}" } };
        Client = new(channel);
    }

    public CallOptions Options(CancellationToken cancel, double? seconds = null) =>
        new(password, seconds is { } limit ? DateTime.UtcNow.AddSeconds(limit) : null, cancel);

    public void Dispose() => channel.Dispose();
}

/// <summary>
/// The phone's screen: its picture from the emulator, and fingers and keys to it. One object for as long as the phone runs; when
/// the control line breaks while the emulator runs on, it connects again by itself.
/// </summary>
sealed class AndroidScreen : IScreen, IAsyncDisposable
{
    const int Pressure = 512;

    readonly Func<ControlLine?> connect;
    readonly Func<string, CancellationToken, Task> type;
    readonly Action<string> log;
    readonly string sharedFile;
    readonly AndroidDevice device;
    readonly CancellationTokenSource end = new();
    readonly Channel<Emulator.InputEvent> input = Channel.CreateUnbounded<Emulator.InputEvent>(new() { SingleReader = true });
    readonly Task pictures, events;
    readonly Lock gate = new();
    byte[] frame = [];
    int width, height;
    ControlLine? line;
    TaskCompletionSource<ControlLine> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="connect">A new control line, or null while the emulator doesn't answer yet.</param>
    /// <param name="type">Types a text inside Android.</param>
    public AndroidScreen(AndroidDevice device, string sharedFile, Func<ControlLine?> connect, Func<string, CancellationToken, Task> type, Action<string> log)
    {
        (this.device, this.sharedFile, this.connect, this.type, this.log) = (device, sharedFile, connect, type, log);
        pictures = Task.Run(PicturesAsync);
        events = Task.Run(EventsAsync);
    }

    /// <summary>The first picture came.</summary>
    public event Action? Live;
    public event Action<int, int, int, int>? Damaged;
    public bool IsTouch => true;
    public int Width { get { lock (gate) return width; } }
    public int Height { get { lock (gate) return height; } }

    public (int Width, int Height) CopyFrame(ref byte[] into)
    {
        lock (gate)
        {
            var size = width * height * 4;
            if (into.Length < size) into = new byte[size];
            frame.AsSpan(0, size).CopyTo(into);
            return (width, height);
        }
    }

    // MARK: Pictures

    async Task PicturesAsync()
    {
        int empty = 0;
        // On Windows there is no place in memory for a file, only the disk: there the pictures are sent.
        var shared = !OperatingSystem.IsWindows();
        while (!end.IsCancellationRequested)
        {
            var came = false;
            try
            {
                if (connect() is { } fresh)
                {
                    lock (gate) { line = fresh; connected.TrySetResult(fresh); }
                    try { await StreamAsync(fresh, shared, () => came = true); }
                    finally
                    {
                        lock (gate) { line = null; connected = new(TaskCreationOptions.RunContinuationsAsynchronously); }
                        fresh.Dispose();
                    }
                    if (!came && ++empty == 5) log("Android: no picture from the emulator.");
                }
            }
            catch (OperationCanceledException) when (end.IsCancellationRequested) { return; }
            catch (RpcException e) when (shared && e.StatusCode is StatusCode.FailedPrecondition or StatusCode.InvalidArgument or StatusCode.Internal)
            {
                shared = false;
                log($"Android: the emulator doesn't share its picture ({e.Status.Detail}), so it is sent instead.");
            }
            catch (Exception e) when (e is RpcException or IOException or HttpRequestException or ObjectDisposedException or InvalidOperationException) { }
            if (came) empty = 0;
            try { await Task.Delay(1000, end.Token); } catch (OperationCanceledException) { return; }
        }
    }

    async Task StreamAsync(ControlLine to, bool shared, Action came)
    {
        var format = new Emulator.ImageFormat { Format = Emulator.ImageFormat.Types.ImgFormat.Rgba8888, Width = (uint)device.Width, Height = (uint)device.Height };
        using var memory = shared ? new SharedPicture(sharedFile, device.Width * device.Height * 4) : null;
        if (memory is not null) format.Transport = new() { Channel = Emulator.ImageTransport.Types.TransportChannel.Mmap, Handle = "file://" + sharedFile };
        using var call = to.Client.streamScreenshot(format, to.Options(end.Token));
        await foreach (var image in call.ResponseStream.ReadAllAsync(end.Token))
        {
            int w = (int)image.Format.Width, h = (int)image.Format.Height;
            if (w <= 0 || h <= 0) continue;   // an empty picture: the screen is off
            var size = w * h * 4;
            if (image.Image_.Length >= size) Take(image.Image_.Span[..size], w, h);
            else if (memory is not null && size <= memory.Size) Take(memory.Bytes[..size], w, h);
            else continue;
            came();
        }
    }

    void Take(ReadOnlySpan<byte> picture, int w, int h)
    {
        int top, bottom;
        var first = false;
        lock (gate)
        {
            var row = w * 4;
            if (w != width || h != height)
            {
                first = width == 0;
                (width, height, frame) = (w, h, new byte[row * h]);
                (top, bottom) = (0, h);
                ToBlueFirst(picture, frame);
            }
            else
            {
                // Only the rows that changed are drawn again: a phone's screen is large and mostly still.
                var changed = ArrayPool<byte>.Shared.Rent(row * h);
                ToBlueFirst(picture, changed);
                ReadOnlySpan<byte> fresh = changed.AsSpan(0, row * h), old = frame;
                for (top = 0; top < h && fresh.Slice(top * row, row).SequenceEqual(old.Slice(top * row, row));) top++;
                for (bottom = h; bottom > top && fresh.Slice((bottom - 1) * row, row).SequenceEqual(old.Slice((bottom - 1) * row, row));) bottom--;
                fresh[(top * row)..(bottom * row)].CopyTo(frame.AsSpan(top * row));
                ArrayPool<byte>.Shared.Return(changed);
            }
        }
        if (bottom > top) Damaged?.Invoke(0, top, w, bottom - top);
        if (first) Live?.Invoke();
    }

    /// <summary>The emulator's red, green, blue, alpha to IScreen's blue, green, red, unused.</summary>
    internal static void ToBlueFirst(ReadOnlySpan<byte> from, Span<byte> to)
    {
        var order = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        var at = 0;
        for (; at + 16 <= from.Length; at += 16) Vector128.Shuffle(Vector128.Create(from.Slice(at, 16)), order).CopyTo(to[at..]);
        for (; at + 4 <= from.Length; at += 4) (to[at], to[at + 1], to[at + 2], to[at + 3]) = (from[at + 2], from[at + 1], from[at], from[at + 3]);
    }

    // MARK: Fingers and keys

    /// <summary>Everything pressed goes to the phone in the order it was pressed, on one stream.</summary>
    async Task EventsAsync()
    {
        try
        {
            while (await input.Reader.WaitToReadAsync(end.Token))
            {
                Task<ControlLine> ready;
                lock (gate) ready = connected.Task;
                var to = await ready.WaitAsync(end.Token);
                try
                {
                    using var call = to.Client.streamInputEvent(to.Options(end.Token));
                    await foreach (var one in input.Reader.ReadAllAsync(end.Token)) await call.RequestStream.WriteAsync(one, end.Token);
                }
                catch (Exception e) when (e is RpcException or InvalidOperationException or IOException or ObjectDisposedException)
                {
                    // The line broke. What was waiting is old by now.
                    while (input.Reader.TryRead(out _)) { }
                    await Task.Delay(300, end.Token);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    readonly Lock fingers = new();
    (int X, int Y)? at;
    bool pressed, held;
    long pressedAt;

    void Touch(int x, int y, bool down)
    {
        var touch = new Emulator.TouchEvent();
        touch.Touches.Add(new Emulator.Touch { X = Math.Clamp(x, 0, device.Width - 1), Y = Math.Clamp(y, 0, device.Height - 1), Pressure = down ? Pressure : 0 });
        input.Writer.TryWrite(new() { TouchEvent = touch });
    }

    /// <summary>The left button is a finger; the right one is a finger that stays long enough to be "touch and hold".</summary>
    public void Pointer(int x, int y, PointerButtons buttons)
    {
        lock (fingers)
        {
            var down = (buttons & (PointerButtons.Left | PointerButtons.Right)) != 0;
            at = (x, y);
            if (down)
            {
                if (!pressed) { StopScrolling(); pressedAt = Environment.TickCount64; held = (buttons & PointerButtons.Right) != 0; }
                pressed = true;
                Touch(x, y, true);
            }
            else if (pressed)
            {
                pressed = false;
                var early = held ? 800 - (Environment.TickCount64 - pressedAt) : 0;
                if (early <= 0) Touch(x, y, false);
                else _ = LiftLaterAsync(x, y, (int)early);
            }
        }
    }
    async Task LiftLaterAsync(int x, int y, int milliseconds)
    {
        await Task.Delay(milliseconds);
        lock (fingers) if (!pressed) Touch(x, y, false);
    }

    // A phone has no wheel (the emulator drops wheel events), so a notch is a finger that drags the page a little. Notches that
    // follow each other are one long drag, and the finger rests before it lifts, so the page stops there instead of coasting on.
    (double X, double Y) toScroll;
    int scrolling;

    public void Scroll(int dx, int dy)
    {
        lock (fingers)
        {
            if (pressed) return;
            var step = device.Density * 0.35;   // about 56 of Android's own points
            toScroll = (toScroll.X - dx * step, toScroll.Y - dy * step);
            if (scrolling == 0) _ = ScrollAsync(++scrolls);
        }
    }
    int scrolls;
    void StopScrolling()
    {
        if (scrolling == 0) return;
        Touch((int)finger.X, (int)finger.Y, false);
        (scrolling, toScroll) = (0, default);
    }
    (double X, double Y) finger;

    async Task ScrollAsync(int mine)
    {
        double left = device.Width * 0.12, right = device.Width * 0.88, top = device.Height * 0.15, bottom = device.Height * 0.85;
        bool Place()
        {
            var (x, y) = at ?? (device.Width / 2, device.Height / 2);
            finger = (Math.Clamp(x, left, right), Math.Clamp(y, top, bottom));
            Touch((int)finger.X, (int)finger.Y, true);
            return true;
        }
        lock (fingers) { scrolling = mine; Place(); }
        var rested = 0;
        while (rested < 8)
        {
            await Task.Delay(16);
            lock (fingers)
            {
                if (scrolling != mine) return;
                double Part(double whole) => Math.Abs(whole) < 2 ? whole : Math.Clamp(whole * 0.35, -device.Height / 24.0, device.Height / 24.0);
                double dx = Part(toScroll.X), dy = Part(toScroll.Y);
                if (dx == 0 && dy == 0) { rested++; continue; }
                rested = 0;
                double x = finger.X + dx, y = finger.Y + dy;
                if (x < left || x > right || y < top || y > bottom)
                {
                    // The finger reached the edge: it lifts and starts again on the other side.
                    Touch((int)finger.X, (int)finger.Y, false);
                    at = (dx == 0 ? (int)finger.X : (int)(dx > 0 ? left : right), dy == 0 ? (int)finger.Y : (int)(dy > 0 ? top : bottom));
                    Place();
                    continue;
                }
                finger = (x, y);
                toScroll = (toScroll.X - dx, toScroll.Y - dy);
                Touch((int)x, (int)y, true);
            }
        }
        lock (fingers) if (scrolling == mine) StopScrolling();
    }

    public void Key(int evdevCode, bool down)
    {
        var key = new Emulator.KeyboardEvent { EventType = down ? Emulator.KeyboardEvent.Types.KeyEventType.Keydown : Emulator.KeyboardEvent.Types.KeyEventType.Keyup };
        // A phone's own buttons go by the names the emulator gives them; the rest are a keyboard's.
        if (NameOf(evdevCode) is { } name) key.Key = name;
        else (key.CodeType, key.KeyCode) = (Emulator.KeyboardEvent.Types.KeyCodeType.Evdev, evdevCode);
        input.Writer.TryWrite(new() { KeyEvent = key });
    }
    internal static string? NameOf(int evdevCode) => evdevCode switch
    {
        KeyNames.Home => "GoHome", KeyNames.Back => "GoBack", KeyNames.Recents => "AppSwitch", KeyNames.Power => "Power", _ => null,
    };

    /// <summary>Only a US keyboard's letters can be typed, and not a very long text.</summary>
    internal static bool IsTypeable(string text) => text.Length <= 1000 && text.All(c => c is >= ' ' and < '\x7f' or '\n' or '\t');

    /// <summary>
    /// The command that types a text inside Android. Not the emulator's keyboard: its line holds 64 events, a letter is four,
    /// and what a busy phone can't take in time is lost without a word.
    /// </summary>
    internal static string TypingCommand(string text)
    {
        List<string> commands = [];
        foreach (var part in Regex.Split(text, "(\n|\t)").Where(part => part.Length > 0))
            commands.Add(part switch
            {
                "\n" => "input keyevent 66",
                "\t" => "input keyevent 61",
                // Android reads %s as a space, so a real "%s" goes in two pieces.
                _ => string.Join(" && ", part.Replace("%s", "%\0s").Split('\0').Select(piece => $"input text '{piece.Replace(" ", "%s").Replace("'", "'\\''")}'")),
            });
        return string.Join(" && ", commands);
    }

    public Task TypeAsync(string text, CancellationToken cancel = default) => text.Length == 0 ? Task.CompletedTask : type(text.Replace("\r\n", "\n"), cancel);

    public async ValueTask DisposeAsync()
    {
        await end.CancelAsync();
        input.Writer.TryComplete();
        await Task.WhenAll(pictures, events);
    }
}

/// <summary>The file in memory the emulator puts the phone's picture in. Only this account can open it.</summary>
sealed unsafe class SharedPicture : IDisposable
{
    readonly string path;
    readonly MemoryMappedFile file;
    readonly MemoryMappedViewAccessor view;
    readonly byte* start;
    public int Size { get; }

    public SharedPicture(string path, int size)
    {
        (this.path, Size) = (path, size);
        File.Delete(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(path, options);
        file = MemoryMappedFile.CreateFromFile(stream, null, size, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        view = file.CreateViewAccessor(0, size, MemoryMappedFileAccess.Read);
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
    }

    public ReadOnlySpan<byte> Bytes => new(start, Size);

    public void Dispose()
    {
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        file.Dispose();
        File.Delete(path);
    }
}
