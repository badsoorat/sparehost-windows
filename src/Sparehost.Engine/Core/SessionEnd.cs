using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sparehost.Engine;

/// <summary>
/// Windows only: hears that the person logs off or shuts the computer down, and holds that up until <c>Dispose</c>. Windows
/// tells this to programs with a window and simply ends the others, so this is a window nobody sees, on a thread of its own.
/// While it waits, Windows shows <c>reason</c> on its "closing apps" screen, where the person can still go on without waiting.
/// `taskkill` without /F reaches it too.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class SessionEnd : IDisposable
{
    internal const string WindowClass = "Sparehost.SessionEnd";
    const uint Close = 0x10, QueryEnd = 0x11, End = 0x16, Destroy = 0x2, Leave = 0x8001;

    readonly string reason;
    readonly Action asked;
    readonly TimeSpan patience;
    readonly ManualResetEventSlim ready = new(), done = new();
    readonly WindowProcedure procedure;   // kept here: Windows calls it for as long as the window is there
    nint window;

    /// <param name="reason">"“vm1” is shutting down."</param>
    /// <param name="asked">Called when the session ends. Must return at once; the work goes on until Dispose.</param>
    /// <param name="patience">How long the session's end is held up at most.</param>
    public SessionEnd(string reason, Action asked, TimeSpan patience)
    {
        (this.reason, this.asked, this.patience, procedure) = (reason, asked, patience, Answer);
        // Told before the programs this one started (they have 0x280), so a machine is still there to be shut down.
        SetProcessShutdownParameters(0x3FF, 0);
        new Thread(Listen) { IsBackground = true, Name = "sparehost.session" }.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
    }

    unsafe void Listen()
    {
        fixed (char* name = WindowClass)
        {
            // The kind of window is registered once per process, so it can't have this object's procedure: the window gets that one.
            var usual = NativeLibrary.GetExport(NativeLibrary.Load("user32"), "DefWindowProcW");
            var kind = new WindowKind { Size = (uint)sizeof(WindowKind), Procedure = usual, Instance = GetModuleHandleW(0), Name = name };
            RegisterClassExW(&kind);
            window = CreateWindowExW(0, name, name, 0x80000000 /* popup, never shown */, 0, 0, 0, 0, 0, 0, kind.Instance, 0);
        }
        if (window != 0) SetWindowLongPtrW(window, -4, Marshal.GetFunctionPointerForDelegate(procedure));
        ready.Set();
        if (window == 0) return;
        while (GetMessageW(out var message, 0, 0, 0) > 0) DispatchMessageW(in message);
    }

    nint Answer(nint window, uint message, nint first, nint second)
    {
        switch (message)
        {
            case QueryEnd:
                // Another program may still keep the session open, so nothing is shut down yet.
                ShutdownBlockReasonCreate(window, reason);
                return 1;
            case End:
                if (first != 0) { asked(); done.Wait(patience); }   // Windows ends this process soon after the answer
                ShutdownBlockReasonDestroy(window);
                return 0;
            case Close: asked(); return 0;
            case Leave: DestroyWindow(window); return 0;
            case Destroy: PostQuitMessage(0); return 0;
            default: return DefWindowProcW(window, message, first, second);
        }
    }

    /// <summary>The work is done: the session may end.</summary>
    public void Dispose()
    {
        done.Set();
        if (window != 0) PostMessageW(window, Leave, 0, 0);
    }

    delegate nint WindowProcedure(nint window, uint message, nint first, nint second);

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct WindowKind { public uint Size, Style; public nint Procedure; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public char* Menu; public char* Name; public nint SmallIcon; }
    [StructLayout(LayoutKind.Sequential)]
    struct Message { public nint Window; public uint Number; public nint First, Second; public uint Time; public int X, Y; public uint Private; }

    [LibraryImport("kernel32")] private static partial nint GetModuleHandleW(nint name);
    [LibraryImport("kernel32")] private static partial int SetProcessShutdownParameters(uint level, uint flags);
    [LibraryImport("user32")] private static unsafe partial ushort RegisterClassExW(WindowKind* kind);
    [LibraryImport("user32")] private static unsafe partial nint CreateWindowExW(uint extended, char* kind, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial nint SetWindowLongPtrW(nint window, int index, nint value);
    [LibraryImport("user32")] private static partial int GetMessageW(out Message message, nint window, uint least, uint most);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(in Message message);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint first, nint second);
    [LibraryImport("user32")] private static partial int PostMessageW(nint window, uint message, nint first, nint second);
    [LibraryImport("user32")] private static partial int DestroyWindow(nint window);
    [LibraryImport("user32")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial int ShutdownBlockReasonCreate(nint window, string reason);
    [LibraryImport("user32")] private static partial int ShutdownBlockReasonDestroy(nint window);
}
