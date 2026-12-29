using System.Buffers.Binary;

namespace Sparehost.Engine.Qemu;

/// <summary>A machine's disk file (qcow2): how long it is, and making it longer.</summary>
public static class QemuImage
{
    public const long GiB = 1L << 30;

    /// <summary>The disk's size as the machine sees it, from the file's first bytes; null when it isn't a qcow2 file.</summary>
    public static long? VirtualSize(string file)
    {
        var head = new byte[32];
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return null;
        return head.AsSpan().StartsWith("QFI"u8) && head[3] == 0xFB ? BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(24)) : null;
    }

    /// <summary>Makes the disk <paramref name="gibibytes"/> long if it is shorter. A disk never shrinks: that would cut its end off.</summary>
    public static async Task GrowAsync(string file, int gibibytes, CancellationToken cancel = default)
    {
        var size = VirtualSize(file) ?? throw new Failure("The machine's disk can't be read.");
        if (size >= gibibytes * GiB) return;
        await QemuHost.RunDiskToolAsync(["resize", "-q", "-f", "qcow2", file, $"{gibibytes}G"], "The machine's disk couldn't be made larger: ", cancel);
    }
}
