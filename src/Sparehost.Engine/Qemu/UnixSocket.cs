using System.Net.Sockets;
using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>Sockets that are files, open to this person only: how Sparehost and QEMU talk. No network, no ports.</summary>
public static class UnixSocket
{
    /// <summary>The longest path a socket may have on Linux (its field is 108 bytes, the last one zero).</summary>
    public const int LongestPath = 107;

    public static bool Fits(string path) => Encoding.UTF8.GetByteCount(path) <= LongestPath;

    /// <summary>Connects as soon as something listens there; null after 10 seconds of nothing.</summary>
    public static async Task<Socket?> ConnectAsync(string path, CancellationToken cancel = default)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveBufferSize = 1 << 20 };
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancel); return socket; }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
            await Task.Delay(50, cancel);
        }
        return null;
    }
}
