using System.Runtime.InteropServices;

namespace Sparehost;

/// <summary>
/// Signing out, restarting and shutting Windows down: while a machine is on, Windows is told why it should wait, and asked to. It
/// then lists Sparehost with that reason, and goes on by itself as soon as Sparehost has let go. Also tells when Windows took the
/// screen for itself: the lock screen, Ctrl+Alt+Delete, an administrator's question.
/// </summary>
sealed class WinSession : IDisposable
{
    const uint QueryEnd = 0x11, End = 0x16, SessionChange = 0x2B1, DesktopSwitch = 0x20;
    readonly nint window;
    readonly Func<bool> mayEnd;
    readonly Action<bool> ended;
    readonly Action away;
    readonly SubclassProc proc;   // kept: Windows calls it for as long as the window is there
    readonly EventProc switched;
    readonly nint watch;
    string? reason;

    /// <param name="mayEnd">Windows wants to end the session. False makes it wait.</param>
    /// <param name="ended">True: it ends now, whatever is on. False: it was called off.</param>
    /// <param name="away">Windows took the screen for itself, or gave it back; the keys pressed meanwhile were its own.</param>
    public WinSession(nint window, Func<bool> mayEnd, Action<bool> ended, Action away)
    {
        (this.window, this.mayEnd, this.ended, this.away, proc) = (window, mayEnd, ended, away, Called);
        switched = (_, _, _, _, _, _, _) => Away();
        SetWindowSubclass(window, proc, 1, 0);
        // Both are needed: Ctrl+Alt+Delete changes only the desktop, and a session cut off from afar only the session.
        WTSRegisterSessionNotification(window, 0);
        watch = SetWinEventHook(DesktopSwitch, DesktopSwitch, 0, switched, 0, 0, 0);
    }

    nint Called(nint hwnd, uint message, nint wide, nint @long, nuint id, nuint data)
    {
        switch (message)
        {
            case QueryEnd: return mayEnd() ? 1 : 0;
            case End: ended(wide != 0); return 0;
            case SessionChange: Away(); return DefSubclassProc(hwnd, message, wide, @long);
            default: return DefSubclassProc(hwnd, message, wide, @long);
        }
    }

    /// <summary>Windows itself calls this: an error must not go back into it.</summary>
    void Away() { try { away(); } catch (Exception e) { App.LogOnce("session", e); } }

    /// <summary>Why Windows should wait; null: nothing is on any more. On the window's thread.</summary>
    public void Hold(string? why)
    {
        if (why == reason) return;
        reason = why;
        if (why is null) ShutdownBlockReasonDestroy(window); else ShutdownBlockReasonCreate(window, why);
    }

    public void Dispose()
    {
        Hold(null);
        if (watch != 0) UnhookWinEvent(watch);
        WTSUnRegisterSessionNotification(window);
        RemoveWindowSubclass(window, proc, 1);
    }

    // MARK: Coming to the front

    /// <summary>The program the person has just started may bring another one forward; it passes that right on.</summary>
    public static void LetOthersComeForward() => AllowSetForegroundWindow(-1);
    public static void ComeForward(nint window) => SetForegroundWindow(window);

    /// <summary>The taskbar button asks for a look until the window is in front.</summary>
    public static void Flash(nint window)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = 2 | 12, Count = 3 };
        FlashWindowEx(ref info);
    }

    delegate nint SubclassProc(nint hwnd, uint message, nint wide, nint @long, nuint id, nuint data);
    delegate void EventProc(nint hook, uint what, nint hwnd, int item, int child, uint thread, uint time);
    [StructLayout(LayoutKind.Sequential)] struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hwnd, uint message, nint wide, nint @long);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    [DllImport("user32.dll")] static extern nint SetWinEventHook(uint first, uint last, nint module, EventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool ShutdownBlockReasonCreate(nint hwnd, string reason);
    [DllImport("user32.dll")] static extern bool ShutdownBlockReasonDestroy(nint hwnd);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int process);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
}
