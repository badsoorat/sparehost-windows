using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Sparehost.Engine.Qemu;

namespace Sparehost;

/// <summary>The pointer over a machine's screen: the machine's own shape, or none where the picture holds one already.</summary>
sealed class WinCursor : IDisposable
{
    nint handle;
    public InputCursor? Cursor { get; }

    /// <param name="shape">Null: nothing to see.</param>
    public WinCursor(PointerShape? shape)
    {
        var (width, height, pixels) = shape is { Width: > 0, Height: > 0 } ? (shape.Width, shape.Height, shape.Pixels) : (32, 32, new byte[32 * 32 * 4]);
        // Windows wants the picture and a mask; with a see-through picture the mask only has to be there.
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        var color = CreateDIBSection(0, ref info, 0, out var bits, 0, 0);
        var mask = CreateBitmap(width, height, 1, 1, Enumerable.Repeat((byte)0xFF, (width + 15) / 16 * 2 * height).ToArray());
        try
        {
            if (color == 0 || mask == 0) return;
            Marshal.Copy(pixels, 0, bits, Math.Min(pixels.Length, width * height * 4));
            var icon = new IconInfo { IsIcon = false, HotX = (uint)Math.Clamp(shape?.HotX ?? 0, 0, width - 1), HotY = (uint)Math.Clamp(shape?.HotY ?? 0, 0, height - 1), Mask = mask, Color = color };
            handle = CreateIconIndirect(ref icon);
            if (handle != 0) Cursor = FromHandle(handle);
        }
        finally { DeleteObject(color); DeleteObject(mask); }
    }

    /// <summary>Windows App SDK makes its cursors from Windows' own ones only through this COM door.</summary>
    static InputCursor? FromHandle(nint cursor)
    {
        using var factory = WinRT.ActivationFactory.Get("Microsoft.UI.Input.InputCursor");
        var door = (ICursorDoor)Marshal.GetObjectForIUnknown(factory.ThisPtr);
        if (door.CreateFromHCursor(cursor, out var made) < 0 || made == 0) return null;
        try { return WinRT.MarshalInspectable<InputCursor>.FromAbi(made); }
        finally { Marshal.Release(made); }
    }

    public void Dispose()
    {
        Cursor?.Dispose();
        if (handle != 0) DestroyCursor(handle);
        handle = 0;
    }

    /// <summary>IInputCursorStaticsInterop, from Microsoft.UI.Input.InputCursor.Interop.h. The first three are every WinRT object's.</summary>
    [ComImport, Guid("ac6f5065-90c4-46ce-beb7-05e138e54117"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICursorDoor
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        [PreserveSig] int CreateFromHCursor(nint cursor, out nint made);
    }

    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, X, Y, Used, Important, Colors; }
    [StructLayout(LayoutKind.Sequential)] struct IconInfo { [MarshalAs(UnmanagedType.Bool)] public bool IsIcon; public uint HotX, HotY; public nint Mask, Color; }
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint CreateBitmap(int width, int height, uint planes, uint bits, byte[] data);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint thing);
    [DllImport("user32.dll")] static extern nint CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll")] static extern bool DestroyCursor(nint cursor);
}
