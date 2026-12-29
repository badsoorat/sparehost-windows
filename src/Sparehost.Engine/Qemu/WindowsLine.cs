using System.Net.Sockets;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// The socket behind one of Windows' two serial ports. QEMU says when the port inside is opened and closed (SetOpen). When it
/// closes, or what arrives makes no sense, the socket is connected anew, so half a message never reaches the next helper, or us.
/// (GuestLine does this for Ubuntu, whose messages have another shape.)
/// </summary>
sealed class WindowsLine : IDisposable
{
    /// <summary>Takes what arrived; false when this isn't our helper talking and the line should start over.</summary>
    public delegate bool Receiver(ReadOnlySpan<byte> bytes);

    readonly string path;
    readonly Func<Receiver> begin;
    readonly SemaphoreSlim sending = new(1, 1);
    readonly object gate = new();
    Socket? socket;
    bool over;

    /// <param name="begin">Gives a new receiver for each connection. It runs on the line's own thread.</param>
    public WindowsLine(string path, Func<Receiver> begin)
    {
        this.path = path;
        this.begin = begin;
        new Thread(Read) { IsBackground = true, Name = "sparehost.windows" }.Start();
    }

    public bool IsOpen { get; private set; }

    public void SetOpen(bool open)
    {
        if (IsOpen == open) return;
        IsOpen = open;
        if (!open) lock (gate) { socket?.Dispose(); socket = null; }
    }

    /// <summary>False when nobody holds the port inside, or the line broke.</summary>
    public async Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancel = default)
    {
        Socket? line;
        lock (gate) line = socket;
        if (!IsOpen || line == null) return false;
        await sending.WaitAsync(cancel);
        try
        {
            for (var sent = 0; sent < data.Length;) sent += await line.SendAsync(data[sent..], CancellationToken.None);
            return true;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { return false; }
        finally { sending.Release(); }
    }

    void Read()
    {
        var buffer = new byte[1 << 18];
        while (true)
        {
            Socket? line;
            try { line = UnixSocket.ConnectAsync(path).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is SocketException or IOException) { line = null; }
            lock (gate)
            {
                if (over || line == null) { line?.Dispose(); return; }
                socket = line;
            }
            var receive = begin();
            try
            {
                for (int count; (count = line.Receive(buffer)) > 0 && receive(buffer.AsSpan(0, count));) { }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            line.Dispose();
            lock (gate) { if (socket == line) socket = null; if (over) return; }
            Thread.Sleep(50);
        }
    }

    public void Dispose()
    {
        lock (gate) { over = true; socket?.Dispose(); }
    }
}
