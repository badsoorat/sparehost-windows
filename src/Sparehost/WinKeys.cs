using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sparehost;

/// <summary>From Windows' numbers for keys (the keyboard's own scan codes) to Linux's, which IScreen.Key takes.</summary>
static class WinKeys
{
    public const int LeftCtrl = 29, RightCtrl = 97, LeftAlt = 56, F11 = 87;

    /// <summary>0 for a key a machine doesn't get.</summary>
    public static int Linux(int scan, bool extended) => (extended, scan) switch
    {
        (true, 0x1C) => 96, (true, 0x1D) => 97, (true, 0x35) => 98, (true, 0x37) => 99, (true, 0x38) => 100, (true, 0x46) => 119,
        (true, 0x47) => 102, (true, 0x48) => 103, (true, 0x49) => 104, (true, 0x4B) => 105, (true, 0x4D) => 106, (true, 0x4F) => 107,
        (true, 0x50) => 108, (true, 0x51) => 109, (true, 0x52) => 110, (true, 0x53) => 111, (true, 0x5B) => 125, (true, 0x5C) => 126,
        (true, 0x5D) => 127, (true, 0x45) => 69,
        (true, _) => 0,   // sound and media keys stay this computer's
        (false, 0x45) => 119,   // Pause: Windows calls Num Lock "extended" and Pause not
        (false, >= 0x01 and <= 0x53) => scan,   // Linux took its numbers from these
        (false, 0x54) => 99, (false, 0x56) => 86, (false, 0x57) => 87, (false, 0x58) => 88, (false, 0x59) => 117,
        (false, >= 0x64 and <= 0x6E) => scan - 0x64 + 183, (false, 0x76) => 194,   // F13 to F24
        (false, 0x70) => 93, (false, 0x73) => 89, (false, 0x79) => 92, (false, 0x7B) => 94, (false, 0x7D) => 124, (false, 0x7E) => 121,
        _ => 0,
    };
}

/// <summary>
/// Sees every key before Windows acts on it, while a machine's screen has the keyboard: the only way for the Windows key, Alt+Tab
/// and Ctrl+Esc to reach the machine. Windows never hands over Ctrl+Alt+Delete and Windows+L, so Send keys has those.
/// </summary>
sealed class KeyboardHook : IDisposable
{
    readonly Func<int, bool, bool, bool> take;
    readonly HookProc proc;   // kept: Windows calls it for as long as the hook is there
    nint hook;

    /// <param name="take">Scan code, extended, pressed. True when the machine took the key: then nothing else gets it.</param>
    public KeyboardHook(Func<int, bool, bool, bool> take)
    {
        (this.take, proc) = (take, Called);
        using var self = Process.GetCurrentProcess();
        hook = SetWindowsHookExW(13, proc, GetModuleHandleW(self.MainModule?.ModuleName), 0);
    }

    nint Called(int code, nint message, nint data)
    {
        if (code == 0)
        {
            var key = Marshal.PtrToStructure<KeyData>(data);
            // 0x21D: the Ctrl that Windows makes up in front of AltGr; the machine's own layout does that itself. 0xE7: typed text, no key.
            if (key.Scan == 0x21D) return 1;
            if (key.Virtual != 0xE7 && key.Scan != 0 && take((int)key.Scan & 0xFF, (key.Flags & 1) != 0, (key.Flags & 0x80) == 0)) return 1;
        }
        return CallNextHookEx(hook, code, message, data);
    }

    public void Dispose()
    {
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
    }

    [StructLayout(LayoutKind.Sequential)] struct KeyData { public uint Virtual, Scan, Flags, Time; public nint Extra; }
    delegate nint HookProc(int code, nint message, nint data);
    [DllImport("user32.dll", SetLastError = true)] static extern nint SetWindowsHookExW(int kind, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? name);
}
