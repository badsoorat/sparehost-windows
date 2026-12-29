using System.Buffers.Binary;
using System.IO.Compression;

namespace Sparehost.Engine;

/// <summary>Writes a screen's picture as a PNG file, and makes it smaller. Pictures are IScreen's: blue, green, red, unused; no padding.</summary>
public static class Png
{
    static readonly uint[] Table = MakeTable();

    public static byte[] Encode(ReadOnlySpan<byte> picture, int width, int height)
    {
        if (width <= 0 || height <= 0 || picture.Length < (long)width * height * 4) throw new ArgumentException("not a picture");
        using var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var stride = width * 3;
            byte[] row = new byte[stride], above = new byte[stride], line = new byte[stride + 1];
            for (var y = 0; y < height; y++)
            {
                var from = picture.Slice(y * width * 4, width * 4);
                for (int x = 0, i = 0; x < from.Length; x += 4, i += 3) { row[i] = from[x + 2]; row[i + 1] = from[x + 1]; row[i + 2] = from[x]; }
                // Each row as its difference from the row above or from the pixel to the left, whichever is smaller: screens
                // are full of flat areas, which this turns into zeros.
                long up = 0, left = 0;
                for (var i = 0; i < stride; i++)
                {
                    up += Math.Abs((int)(sbyte)(row[i] - above[i]));
                    left += Math.Abs((int)(sbyte)(row[i] - (i < 3 ? 0 : row[i - 3])));
                }
                line[0] = (byte)(up <= left ? 2 : 1);
                for (var i = 0; i < stride; i++) line[i + 1] = (byte)(row[i] - (up <= left ? above[i] : i < 3 ? 0 : row[i - 3]));
                zip.Write(line);
                (row, above) = (above, row);
            }
        }

        using var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 2;   // 8 bits a colour; red, green, blue
        Chunk(file, "IHDR"u8, header);
        Chunk(file, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        Chunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    /// <summary>The picture at most <paramref name="mostWidth"/> wide; each new pixel is the average of those it stands for.</summary>
    public static (byte[] Picture, int Width, int Height) Shrink(ReadOnlySpan<byte> picture, int width, int height, int mostWidth)
    {
        if (width <= mostWidth) return (picture[..(width * height * 4)].ToArray(), width, height);
        var tall = Math.Max(1, (int)((long)height * mostWidth / width));
        var small = new byte[mostWidth * tall * 4];
        for (var y = 0; y < tall; y++)
        {
            int top = (int)((long)y * height / tall), bottom = Math.Max(top + 1, (int)((long)(y + 1) * height / tall));
            for (var x = 0; x < mostWidth; x++)
            {
                int start = (int)((long)x * width / mostWidth), stop = Math.Max(start + 1, (int)((long)(x + 1) * width / mostWidth));
                int blue = 0, green = 0, red = 0, count = (bottom - top) * (stop - start);
                for (var from = top; from < bottom; from++)
                {
                    var pixels = picture.Slice((from * width + start) * 4, (stop - start) * 4);
                    for (var i = 0; i < pixels.Length; i += 4) { blue += pixels[i]; green += pixels[i + 1]; red += pixels[i + 2]; }
                }
                var to = (y * mostWidth + x) * 4;
                small[to] = (byte)(blue / count); small[to + 1] = (byte)(green / count); small[to + 2] = (byte)(red / count);
            }
        }
        return (small, mostWidth, tall);
    }

    static void Chunk(Stream file, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        file.Write(number); file.Write(kind); file.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(0xFFFFFFFF, kind), data));
        file.Write(number);
    }

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data) crc = Table[(byte)(crc ^ value)] ^ crc >> 8;
        return crc;
    }

    static uint[] MakeTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ c >> 1 : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
