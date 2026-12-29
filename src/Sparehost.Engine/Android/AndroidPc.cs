using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Sparehost.Engine.Qemu;

namespace Sparehost.Engine.Android;

/// <summary>What Google's emulator needs to know about a Windows computer: the Windows side of AndroidHost.</summary>
[SupportedOSPlatform("windows")]
static partial class AndroidPc
{
    /// <summary>Google's own adb, which Sparehost downloads with the emulator, or Android Studio did.</summary>
    public static string? Adb => Path.Combine(AndroidSdk.Root, "platform-tools", "adb.exe") is var own && File.Exists(own) ? own : null;

    /// <summary>
    /// Null when the emulator can run at full speed. It uses Windows Hypervisor Platform, as QEMU does: Google ends its own
    /// driver (AEHD) on 31 December 2026.
    /// </summary>
    public static string? HypervisorProblem() => PcHost.HypervisorProblem();

    // MARK: Camera

    /// <summary>Whether Windows has a camera now. It is only looked up in Windows' list of devices; nothing is opened.</summary>
    public static bool HasCamera
    {
        get
        {
            // KSCATEGORY_VIDEO_CAMERA; 0: only devices that are there now. The answer is a list of names; an empty one is one zero.
            var kind = new Guid("e5323777-f976-4f5b-9b55-b94699c46e44");
            return CM_Get_Device_Interface_List_SizeW(out var length, in kind, null, 0) == 0 && length > 1;
        }
    }

    // MARK: Graphics

    /// <summary>The names of the graphics cards with a screen on them, "AMD Radeon RX 7800 XT".</summary>
    public static unsafe IReadOnlyList<string> GraphicsCards()
    {
        var names = new List<string>();
        var card = new DisplayDevice { Size = sizeof(DisplayDevice) };
        for (uint at = 0; EnumDisplayDevicesW(null, at, &card, 0); at++)
        {
            if ((card.Flags & 1) != 0) names.Add(new string(card.Text));
            card.Size = sizeof(DisplayDevice);
        }
        return names;
    }

    // MARK: The running emulator

    /// <summary>The folders whose avd\running holds a file for each running emulator: %TMP% (Google's release notes name it).</summary>
    public static IReadOnlyList<string> SessionFolders =>
        [Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")];

    /// <summary>adb's helper stays behind, so it must not hold anything of ours open, nor end with us.</summary>
    public static async Task StartAdbAsync(string adb, CancellationToken cancel)
    {
        try
        {
            using var process = PcProcess.Start(adb, ["start-server"], Path.GetDirectoryName(adb)!, log: null, AndroidSdk.Surroundings(), stays: true);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); }
        }
        catch (System.ComponentModel.Win32Exception) { }   // the phone's start says that adb doesn't answer
    }

    /// <summary>
    /// Asks the emulator to end, so it closes its files. Windows has no signal for that; the emulator's own console has a
    /// word, and adb carries it.
    /// </summary>
    public static async Task AskToEndAsync(string adb, string serial) => await AndroidSdk.RunAsync(adb, ["-s", serial, "emu", "kill"], 8);

    /// <summary>Ends a program and what it started: emulator.exe only starts the real one and waits for it.</summary>
    public static void End(int process)
    {
        try { using var there = Process.GetProcessById(process); there.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    /// <summary>The program behind a process number, or null when it isn't running (or isn't this person's).</summary>
    public static string? ProgramOf(int process)
    {
        try { using var there = Process.GetProcessById(process); return there.MainModule?.FileName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    unsafe struct DisplayDevice
    {
        public int Size;
        public fixed char Name[32];
        public fixed char Text[128];
        public uint Flags;
        public fixed char Id[128];
        public fixed char Key[128];
    }
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplayDevicesW(string? device, uint number, DisplayDevice* card, uint flags);
    [LibraryImport("cfgmgr32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_Interface_List_SizeW(out uint length, in Guid kind, string? device, uint flags);
}
