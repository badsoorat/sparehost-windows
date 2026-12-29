using System.Buffers.Binary;
using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>A file on a small disk: "drivers/NetKVM/netkvm.inf" and its bytes.</summary>
public sealed record FatFile(string Path, byte[] Data);

/// <summary>
/// Writes a small FAT32 disk image with files on it, with nothing mounted and no other program: the disk with the answers for
/// a system's first start. Linux, Windows Setup and the firmware all read FAT. Long names included. The Mac app's own writer.
/// </summary>
public static class FatImage
{
    const int Sector = 512, Reserved = 32;
    const uint End = 0x0FFF_FFFF;

    sealed class Node(string name, byte[]? data)
    {
        public readonly string Name = name;
        public readonly byte[]? Data = data;       // null: a folder
        public readonly List<Node> Children = [];
        public int Cluster;
    }

    /// <summary><paramref name="megabytes"/> of at least 34: FAT32 needs 65,525 clusters, here of one sector each.</summary>
    public static byte[] Make(IEnumerable<FatFile> files, string label, int megabytes = 34)
    {
        if (megabytes is < 34 or > 1024) throw new Failure("The answer disk must be 34 to 1024 MB");
        var root = new Node("", null);
        foreach (var file in files)
        {
            var parts = file.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) throw new Failure("A file on the answer disk has no name");
            var node = root;
            foreach (var part in parts[..^1])
            {
                var next = node.Children.Find(child => child.Name == part && child.Data == null);
                if (next == null) node.Children.Add(next = new Node(part, null));
                node = next;
            }
            node.Children.Add(new Node(parts[^1], file.Data));
        }

        var sectors = megabytes * 1024 * 1024 / Sector;
        // One FAT's size: 4 bytes a cluster, one cluster a sector, two FATs.
        var fatSectors = 1;
        while ((sectors - Reserved - 2 * fatSectors + 2) * 4 > fatSectors * Sector) fatSectors++;
        var clusters = sectors - Reserved - 2 * fatSectors;
        var dataStart = Reserved + 2 * fatSectors;
        var image = new byte[sectors * Sector];
        var fat = new uint[clusters + 2];
        fat[0] = 0x0FFF_FFF8; fat[1] = End;
        var free = 2;

        int Allocate(int bytes)
        {
            var count = Math.Max(1, (bytes + Sector - 1) / Sector);
            if (free + count > clusters + 2) throw new Failure("The files don't fit on the answer disk");
            var first = free;
            for (var c = first; c < first + count; c++) fat[c] = c == first + count - 1 ? End : (uint)(c + 1);
            free += count;
            return first;
        }
        void Put(ReadOnlySpan<byte> data, int cluster) => data.CopyTo(image.AsSpan((dataStart + cluster - 2) * Sector));
        void Write(Node node, int parent)
        {
            var isRoot = node == root;
            foreach (var child in node.Children)
            {
                if (child.Data is { } data)
                {
                    if (data.Length == 0) continue;
                    child.Cluster = Allocate(data.Length);
                    Put(data, child.Cluster);
                }
                else
                {
                    child.Cluster = Allocate(FolderSize(child, isRoot: false));
                    Write(child, isRoot ? 0 : node.Cluster);
                }
            }
            var entries = new List<byte>();
            if (isRoot) entries.AddRange(Entry(Padded(label.ToUpperInvariant(), 11), 0x08, 0, 0));
            else
            {
                entries.AddRange(Entry(Padded(".", 11), 0x10, node.Cluster, 0));
                entries.AddRange(Entry(Padded("..", 11), 0x10, parent, 0));
            }
            var taken = new HashSet<string>();
            foreach (var child in node.Children)
            {
                var name = ShortName(child.Name, taken);
                entries.AddRange(LongName(child.Name, name));
                entries.AddRange(Entry(name, child.Data == null ? (byte)0x10 : (byte)0x20, child.Cluster, child.Data?.Length ?? 0));
            }
            Put(entries.ToArray(), node.Cluster);
        }
        root.Cluster = Allocate(FolderSize(root, isRoot: true));
        Write(root, 0);

        // Boot sector, its copy, and the free-space hint.
        var boot = new byte[Sector];
        void Set(int value, int at, int bytes) { for (var i = 0; i < bytes; i++) boot[at + i] = (byte)(value >> (8 * i)); }
        ((ReadOnlySpan<byte>)[0xEB, 0x58, 0x90]).CopyTo(boot);
        "MSWIN4.1"u8.CopyTo(boot.AsSpan(3));
        Set(Sector, 11, 2); Set(1, 13, 1); Set(Reserved, 14, 2); Set(2, 16, 1);
        Set(0xF8, 21, 1); Set(63, 24, 2); Set(255, 26, 2); Set(sectors, 32, 4);
        Set(fatSectors, 36, 4); Set(root.Cluster, 44, 4); Set(1, 48, 2); Set(6, 50, 2);
        Set(0x80, 64, 1); Set(0x29, 66, 1); Set(0x5350_4152, 67, 4);
        Padded(label.ToUpperInvariant(), 11).CopyTo(boot, 71);
        "FAT32   "u8.CopyTo(boot.AsSpan(82));
        boot[510] = 0x55; boot[511] = 0xAA;
        var info = new byte[Sector];
        void Note(uint value, int at) => BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(at), value);
        Note(0x4161_5252, 0); Note(0x6141_7272, 484); Note((uint)(clusters + 2 - free), 488); Note((uint)free, 492); Note(0xAA55_0000, 508);
        foreach (var copy in (int[])[0, 6]) { boot.CopyTo(image, copy * Sector); info.CopyTo(image, (copy + 1) * Sector); }
        for (var copy = 0; copy < 2; copy++)
            for (var c = 0; c < fat.Length; c++)
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((Reserved + copy * fatSectors) * Sector + c * 4), fat[c]);
        return image;
    }

    static int FolderSize(Node node, bool isRoot) => 32 * ((isRoot ? 1 : 2) + node.Children.Sum(child => 1 + LongEntries(child.Name)) + 1);

    static byte[] Padded(string text, int length)
    {
        var bytes = Enumerable.Repeat((byte)' ', length).ToArray();
        Encoding.UTF8.GetBytes(text).AsSpan()[..Math.Min(length, Encoding.UTF8.GetByteCount(text))].CopyTo(bytes);
        return bytes;
    }

    static byte[] Entry(byte[] name, byte attributes, int cluster, int size)
    {
        var entry = new byte[32];
        name.CopyTo(entry, 0);
        entry[11] = attributes;
        // 1 January 2025: a fixed date, so the same files always make the same disk.
        foreach (var at in (int[])[16, 18, 24]) { entry[at] = 0x21; entry[at + 1] = 0x5A; }
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(20), (ushort)(cluster >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(26), (ushort)cluster);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(28), size);
        return entry;
    }

    static int LongEntries(string name) => (name.Length + 12) / 13;

    /// <summary>"AUTOUN~1XML": the 8.3 name every file also has.</summary>
    internal static byte[] ShortName(string name, HashSet<string> taken)
    {
        static string Clean(string text) => string.Concat(text.ToUpperInvariant().Where(c => c is not (' ' or '.'))
            .Select(c => char.IsAsciiLetterOrDigit(c) || "_-~!#$%&".Contains(c) ? c : '_'));
        var dot = name.LastIndexOf('.');
        var stem = Clean(dot > 0 ? name[..dot] : name);
        var ending = dot > 0 ? Clean(name[(dot + 1)..]) : "";
        if (ending.Length > 3) ending = ending[..3];
        var fits = stem.Length <= 8 && name.ToUpperInvariant() == (ending == "" ? stem : $"{stem}.{ending}");
        var start = stem[..Math.Min(8, stem.Length)];
        for (var n = 1; !fits && n == 1 || taken.Contains($"{start}.{ending}"); n++)
        {
            var tail = $"~{n}";
            start = stem[..Math.Min(8 - tail.Length, stem.Length)] + tail;
        }
        taken.Add($"{start}.{ending}");
        return [.. Padded(start, 8), .. Padded(ending, 3)];
    }

    static readonly int[] Places = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];

    static byte[] LongName(string name, byte[] shortName)
    {
        byte sum = 0;
        foreach (var b in shortName) sum = (byte)((byte)(sum >> 1 | sum << 7) + b);
        var count = LongEntries(name);
        var units = Enumerable.Repeat('\uFFFF', count * 13).ToArray();
        name.CopyTo(units);
        if (name.Length < units.Length) units[name.Length] = '\0';
        var entries = new byte[count * 32];
        for (var part = count; part >= 1; part--)
        {
            var entry = entries.AsSpan((count - part) * 32, 32);
            entry[0] = (byte)(part | (part == count ? 0x40 : 0));
            entry[11] = 0x0F; entry[13] = sum;
            for (var i = 0; i < Places.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(entry[Places[i]..], units[(part - 1) * 13 + i]);
        }
        return entries;
    }
}
