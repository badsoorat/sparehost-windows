using System.Buffers.Binary;
using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// What a Windows installation disc (ISO) holds, read from its sources/install.wim: which editions, for which processor, in
/// which language. Only the file's header and its own description are read, never the 7 GB in between.
/// </summary>
/// <param name="Architecture">"arm64", "x64", "x86"; null when the file doesn't say.</param>
/// <param name="Build">"26300.9457"</param>
/// <param name="Language">"en-US"</param>
public sealed record WindowsImage(IReadOnlyList<WindowsImage.Edition> Editions, string? Architecture, string? Build, string? Language)
{
    public sealed record Edition(int Index, string Name);

    /// <summary>The edition Sparehost installs: Pro, else Home, else the first one on the disc.</summary>
    public Edition? Preferred =>
        Editions.FirstOrDefault(edition => edition.Name == "Windows 11 Pro") ?? Editions.FirstOrDefault(edition => edition.Name == "Windows 11 Home") ?? Editions.FirstOrDefault();

    /// <summary>Why this disc can't be used on this computer; null when it can.</summary>
    public string? Problem(bool arm64)
    {
        if (Architecture is { } other && other != (arm64 ? "arm64" : "x64"))
            return arm64
                ? "This is Windows for Intel and AMD PCs. This computer has an Arm processor and runs Windows 11 for Arm: choose “Windows 11 (multi-edition ISO for Arm64)” on Microsoft's page."
                : (other == "arm64" ? "This is Windows for Arm PCs." : "This is a 32-bit Windows.") + " This computer has an Intel or AMD processor and runs Windows 11 for x64: choose “Windows 11 (multi-edition ISO for x64 devices)” on Microsoft's page.";
        if (Preferred == null) return "This disc has no Windows to install.";
        if (Build is { } build && int.TryParse(build.Split('.')[0], out var major) && major < 22000)
            return $"This is an older Windows. Sparehost installs Windows 11{(arm64 ? " for Arm" : "")}.";
        return null;
    }

    /// <summary>Reads a disc file (ISO): that it is for this computer's processor and starts on it, and what it installs.</summary>
    public static WindowsImage ReadDisc(string path, bool arm64)
    {
        using var file = File.OpenRead(path);
        var disc = new UdfDisc(UdfDisc.Reader(file));
        var wim = disc.Find("sources/install.wim") ?? throw new Failure("This disc has no Windows to install (sources/install.wim). Use the ISO from Microsoft's page.");
        var image = Read((offset, count) => disc.Contents(wim, offset, count));
        if (image.Problem(arm64) is { } problem) throw new Failure(problem);
        if (disc.Find(arm64 ? "efi/boot/bootaa64.efi" : "efi/boot/bootx64.efi") == null)
            throw new Failure($"This disc can't start on this computer. Use Windows 11 for {(arm64 ? "Arm64" : "x64")} from Microsoft's page.");
        return image;
    }

    /// <summary>Reads install.wim through <paramref name="read"/> (offset, count).</summary>
    internal static WindowsImage Read(Func<long, int, byte[]> read)
    {
        var header = read(0, 208);
        if (header.Length < 96 || !header.AsSpan().StartsWith("MSWIM\0\0\0"u8)) throw new Failure("This disc's install.wim isn't a Windows image.");
        var size = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(72)) & 0x00FF_FFFF_FFFF_FFFF;   // the eighth byte holds flags
        var offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(80));
        if (size is <= 2 or >= 32 * 1024 * 1024) throw new Failure("This disc's install.wim has no description of its editions.");
        var data = offset < 0 ? [] : read(offset, (int)size);
        if (data.Length != size || size % 2 != 0) throw new Failure("This disc's install.wim can't be read. It may not have downloaded completely.");
        return Parse(Encoding.Unicode.GetString(data));
    }

    internal static WindowsImage Parse(string xml)
    {
        static string? First(string tag, string text)
        {
            var from = text.IndexOf($"<{tag}>", StringComparison.Ordinal);
            if (from < 0) return null;
            from += tag.Length + 2;
            var to = text.IndexOf($"</{tag}>", from, StringComparison.Ordinal);
            return to < 0 ? null : text[from..to];
        }
        var editions = new List<Edition>();
        string? architecture = null, build = null, language = null;
        foreach (var part in xml.Split("<IMAGE ").Skip(1))
        {
            const string mark = "INDEX=\"";
            var at = part.IndexOf(mark, StringComparison.Ordinal);
            if (at < 0 || !int.TryParse(string.Concat(part.Skip(at + mark.Length).TakeWhile(char.IsAsciiDigit)), out var index)) continue;
            if ((First("NAME", part) ?? First("DISPLAYNAME", part)) is not { } name) continue;
            editions.Add(new Edition(index, name));
            if (First("ARCH", part) is { } raw) architecture ??= raw switch { "0" => "x86", "9" => "x64", "12" => "arm64", _ => "other" };
            if (First("BUILD", part) is { } major) build ??= First("SPBUILD", part) is { } minor ? $"{major}.{minor}" : major;
            language ??= First("DEFAULT", part) ?? First("LANGUAGE", part);
        }
        return new WindowsImage(editions, architecture, build, language);
    }
}

/// <summary>
/// Reads files out of a Windows installation disc (an ISO holding a UDF 1.02 file system) without mounting it, which would need
/// an administrator. Only what those discs use is understood.
/// </summary>
public sealed class UdfDisc
{
    /// <summary>A file on the disc. Its pieces say where it is, in order.</summary>
    public sealed record Entry(long Size, IReadOnlyList<(long Offset, long Length)> Pieces);
    sealed record Node(Entry File, bool IsFolder, byte[]? Embedded);

    const int Sector = 2048;
    static Failure NotADisc => new("This file isn't a Windows installation disc, or it didn't download completely.");

    readonly Func<long, int, byte[]> read;
    readonly long partition;
    readonly Node root;

    /// <param name="read">Gives bytes of the disc file (offset, count); fewer where the file ends.</param>
    public UdfDisc(Func<long, int, byte[]> read)
    {
        this.read = read;
        var anchor = Block(256);
        if (Number(anchor, 0, 2) != 2) throw NotADisc;
        long length = Number(anchor, 16, 4), start = Number(anchor, 20, 4);
        long? partitionStart = null, files = null;
        for (var index = 0; index < Math.Min(length / Sector, 64); index++)
        {
            var descriptor = Block(start + index);
            var kind = Number(descriptor, 0, 2);
            if (kind == 5) partitionStart = Number(descriptor, 188, 4);
            if (kind == 6)
            {
                if (Number(descriptor, 212, 4) != Sector) throw NotADisc;
                files = Number(descriptor, 252, 4);
            }
            if (kind == 8) break;
        }
        partition = partitionStart ?? throw NotADisc;
        var set = Block(partition + (files ?? throw NotADisc));
        if (Number(set, 0, 2) != 256) throw NotADisc;
        root = At(Number(set, 404, 4));
        if (!root.IsFolder) throw NotADisc;
    }

    /// <summary>Reads from an open file.</summary>
    public static Func<long, int, byte[]> Reader(FileStream file) => (offset, count) =>
    {
        if (offset >= file.Length) return [];
        file.Position = offset;
        var bytes = new byte[Math.Min(count, file.Length - offset)];
        file.ReadExactly(bytes);
        return bytes;
    };

    /// <summary>"sources/install.wim"; null when the disc has no such file. Upper and lower case are the same.</summary>
    public Entry? Find(string path)
    {
        var current = root;
        foreach (var part in path.Split('/'))
        {
            if (!current.IsFolder) return null;
            var next = Children(current).Where(child => child.Name.Equals(part, StringComparison.OrdinalIgnoreCase)).Select(child => (long?)child.Block).FirstOrDefault();
            if (next == null) return null;
            current = At(next.Value);
        }
        return current.IsFolder ? null : current.File;
    }

    public byte[] Contents(Entry file, long offset, int count)
    {
        var result = new MemoryStream();
        long skip = offset, left = count;
        foreach (var (at, length) in file.Pieces)
        {
            if (left <= 0) break;
            if (skip >= length) { skip -= length; continue; }
            var take = (int)Math.Min(length - skip, left);
            var piece = read(at + skip, take);
            if (piece.Length != take) throw NotADisc;
            result.Write(piece);
            left -= take;
            skip = 0;
        }
        return result.ToArray();
    }

    // MARK: The file system

    static long Number(byte[] data, int at, int bytes)
    {
        long value = 0;
        for (var i = bytes - 1; i >= 0; i--) value = value << 8 | data[at + i];
        return value;
    }

    byte[] Block(long number)
    {
        var data = read(number * Sector, Sector);
        return data.Length == Sector ? data : throw NotADisc;
    }

    Node At(long number)
    {
        var entry = Block(partition + number);
        var extended = Number(entry, 0, 2) == 266;
        if (!extended && Number(entry, 0, 2) != 261) throw NotADisc;
        long size = Number(entry, 56, 8), attributes = Number(entry, extended ? 208 : 168, 4), length = Number(entry, extended ? 212 : 172, 4);
        var from = (extended ? 216 : 176) + attributes;
        if (size < 0 || from + length > entry.Length) throw NotADisc;
        int start = (int)from, end = (int)(from + length);
        var isFolder = entry[27] == 4;
        var kind = Number(entry, 34, 2) & 7;
        if (kind == 3) return new Node(new Entry(size, []), isFolder, entry[start..end]);
        if (kind > 1) throw NotADisc;
        var pieces = new List<(long, long)>();
        var left = size;
        var step = kind == 0 ? 8 : 16;
        for (var at = start; at < end && left > 0; at += step)
        {
            if (at + step > end) throw NotADisc;
            long raw = Number(entry, at, 4), bytes = raw & 0x3FFF_FFFF;
            if (bytes == 0) break;
            if (raw >> 30 != 0) throw NotADisc;   // every piece is on the disc, none in a further list
            var take = Math.Min(bytes, left);
            pieces.Add(((partition + Number(entry, at + 4, 4)) * Sector, take));
            left -= take;
        }
        if (left != 0) throw NotADisc;
        return new Node(new Entry(size, pieces), isFolder, null);
    }

    List<(string Name, long Block)> Children(Node folder)
    {
        if (folder.File.Size >= 4 * 1024 * 1024) throw NotADisc;
        var data = folder.Embedded ?? Contents(folder.File, 0, (int)folder.File.Size);
        var found = new List<(string, long)>();
        var at = 0;
        while (at + 38 <= data.Length && Number(data, at, 2) == 257)
        {
            int nameLength = data[at + 19], extra = (int)Number(data, at + 36, 2), start = at + 38 + extra;
            if (start + nameLength > data.Length) throw NotADisc;
            // Bit 3 is the folder above, bit 2 a deleted entry.
            if ((data[at + 18] & 0b1100) == 0 && nameLength > 1)
                found.Add(((data[start] == 16 ? Encoding.BigEndianUnicode : Encoding.Latin1).GetString(data, start + 1, nameLength - 1), Number(data, at + 24, 4)));
            at += (38 + extra + nameLength + 3) / 4 * 4;
        }
        return found;
    }
}
