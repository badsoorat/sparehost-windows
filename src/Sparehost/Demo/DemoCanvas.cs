using System.Runtime.InteropServices;

namespace Sparehost.Demo;

/// <summary>A picture in memory that Windows' oldest drawing calls (GDI) can write on: enough for a pretend screen, with nothing added to the app.</summary>
sealed class DemoCanvas : IDisposable
{
    readonly int size;
    readonly nint dc, bitmap, before, bits;
    readonly Dictionary<(int, bool), nint> fonts = [];

    public DemoCanvas(int width, int height)
    {
        size = width * height * 4;
        dc = CreateCompatibleDC(0);
        var info = new Info { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        bitmap = CreateDIBSection(dc, ref info, 0, out bits, 0, 0);
        before = SelectObject(dc, bitmap);
        SetBkMode(dc, 1);   // text on what is there already
    }

    public void Load(byte[] pixels) => Marshal.Copy(pixels, 0, bits, size);
    public void Save(byte[] pixels) { GdiFlush(); Marshal.Copy(bits, pixels, 0, size); }

    public void Box(int x, int y, int width, int height, int round, int rgb) => Filled(rgb, () => RoundRect(dc, x, y, x + width + 1, y + height + 1, round * 2, round * 2));
    public void Shape((int X, int Y)[] points, int rgb) => Filled(rgb, () => Polygon(dc, [.. points.SelectMany(p => new[] { p.X, p.Y })], points.Length));

    void Filled(int rgb, Action draw)
    {
        nint brush = CreateSolidBrush(Bgr(rgb)), oldBrush = SelectObject(dc, brush), oldPen = SelectObject(dc, GetStockObject(8));   // no outline
        draw();
        SelectObject(dc, oldPen);
        SelectObject(dc, oldBrush);
        DeleteObject(brush);
    }

    /// <summary>Returns where the text ends.</summary>
    public int Text(string text, int x, int y, int pixels, int rgb, bool bold = false)
    {
        if (!fonts.TryGetValue((pixels, bold), out var font))
            fonts[(pixels, bold)] = font = CreateFontW(-pixels, 0, 0, 0, bold ? 600 : 400, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
        var old = SelectObject(dc, font);
        SetTextColor(dc, Bgr(rgb));
        if (text.Length > 0) TextOutW(dc, x, y, text, text.Length);
        GetTextExtentPoint32W(dc, text, text.Length, out var extent);
        SelectObject(dc, old);
        return x + extent.X;
    }

    static int Bgr(int rgb) => (rgb & 0xFF) << 16 | rgb & 0xFF00 | rgb >> 16 & 0xFF;

    public void Dispose()
    {
        SelectObject(dc, before);
        foreach (var font in fonts.Values) DeleteObject(font);
        DeleteObject(bitmap);
        DeleteDC(dc);
    }

    [StructLayout(LayoutKind.Sequential)] struct Info { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, XPels, YPels, Used, Important, Colors; }
    [StructLayout(LayoutKind.Sequential)] struct Extent { public int X, Y; }
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref Info info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint thing);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint thing);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")] static extern int SetTextColor(nint dc, int color);
    [DllImport("gdi32.dll")] static extern nint CreateSolidBrush(int color);
    [DllImport("gdi32.dll")] static extern nint GetStockObject(int which);
    [DllImport("gdi32.dll")] static extern bool RoundRect(nint dc, int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] static extern bool Polygon(nint dc, int[] points, int count);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool TextOutW(nint dc, int x, int y, string text, int count);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool GetTextExtentPoint32W(nint dc, string text, int count, out Extent size);
}
