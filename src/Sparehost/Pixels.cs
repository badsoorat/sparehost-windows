using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Sparehost;

/// <summary>Plain arithmetic on 4-byte pixels (blue, green, red, unused), done off the window's thread.</summary>
public static class Pixels
{
    /// <summary>
    /// Halves a picture in both directions, averaging each 2 x 2 block, in place. A phone's screen is shown at a third of its
    /// size: letting the graphics card skip pixels makes its text jagged, so the picture is halved first.
    /// </summary>
    public static (int Width, int Height) Halve(byte[] pixels, int width, int height)
    {
        int w = width / 2, h = height / 2;
        for (var y = 0; y < h; y++)
        {
            int above = y * 2 * width * 4, below = above + width * 4, to = y * w * 4;
            for (var x = 0; x < w; x++, above += 8, below += 8, to += 4)
                for (var c = 0; c < 4; c++)
                    pixels[to + c] = (byte)((pixels[above + c] + pixels[above + c + 4] + pixels[below + c] + pixels[below + c + 4] + 2) >> 2);
        }
        return (w, h);
    }

    /// <summary>Halves until it is less than twice the wanted size.</summary>
    public static (int Width, int Height) FitTo(byte[] pixels, int width, int height, int wantedWidth, int wantedHeight)
    {
        while (wantedWidth > 0 && wantedHeight > 0 && width >= wantedWidth * 2 && height >= wantedHeight * 2)
            (width, height) = Halve(pixels, width, height);
        return (width, height);
    }

    /// <summary>A machine leaves the fourth byte of a pixel unused; Windows reads it as how solid the pixel is.</summary>
    public static void MakeSolid(byte[] pixels, int count)
    {
        var words = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(0, count * 4));
        var wide = MemoryMarshal.Cast<uint, System.Numerics.Vector<uint>>(words);
        var solid = new System.Numerics.Vector<uint>(0xFF000000);
        for (var i = 0; i < wide.Length; i++) wide[i] |= solid;
        for (var i = wide.Length * System.Numerics.Vector<uint>.Count; i < words.Length; i++) words[i] |= 0xFF000000;
    }

    /// <summary>Puts a picture into a bitmap Windows can draw; the same one again when the size hasn't changed. On the window's thread.</summary>
    public static WriteableBitmap Bitmap(WriteableBitmap? old, byte[] pixels, int width, int height)
    {
        var bitmap = old is not null && old.PixelWidth == width && old.PixelHeight == height ? old : new WriteableBitmap(width, height);
        pixels.CopyTo(0, bitmap.PixelBuffer, 0, width * height * 4);
        bitmap.Invalidate();
        return bitmap;
    }
}
