using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sparehost.Engine;

/// <summary>
/// A process of Sparehost's own that lives on by itself. On Linux an ordinary child. On Windows .NET's Process.Start would hand
/// it every open pipe of this process, so it is started here instead: with a console nobody sees, and with only the two
/// outputs it is given.
/// </summary>
internal sealed partial class BackgroundProcess : IDisposable
{
    readonly Process? child;
    readonly SafeProcessHandle? handle;

    public int Id { get; }
    public BackgroundProcess(Process child) => (this.child, Id) = (child, child.Id);
    BackgroundProcess(SafeProcessHandle handle, int id) => (this.handle, Id) = (handle, id);

    /// <summary>
    /// Windows: the program that started this one keeps what it starts in a job, and lets nothing out of it, so it can end this
    /// process with itself. Some terminals, agents and build servers do. Always false on Linux.
    /// </summary>
    public bool StaysWithStarter => handle is not null && IsProcessInJob(handle, 0, out var inside) && inside;

    public bool HasExited => WaitForExit(0);
    public bool WaitForExit(int milliseconds) => child?.WaitForExit(milliseconds) ?? WaitForSingleObject(handle!, (uint)milliseconds) == 0;
    /// <summary>Only once it has exited.</summary>
    public int ExitCode => child?.ExitCode ?? (GetExitCodeProcess(handle!, out var code) ? code : throw new Win32Exception());
    public async Task WaitForExitAsync() { while (!HasExited) await Task.Delay(50); }
    public void Dispose() { child?.Dispose(); handle?.Dispose(); }

    /// <summary>Both outputs must be handles a child may inherit. It reads nothing.</summary>
    [SupportedOSPlatform("windows")]
    public static unsafe BackgroundProcess Start(ProcessStartInfo info, SafeHandle output, SafeHandle error)
    {
        using var nothing = Files.OpenNothing();
        var line = (CommandLineOf([info.FileName, .. info.ArgumentList]) + '\0').ToCharArray();
        var surroundings = new StringBuilder();
        foreach (var (key, value) in info.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)) surroundings.Append(key).Append('=').Append(value).Append('\0');
        surroundings.Append('\0');

        nint[] all = [nothing.DangerousGetHandle(), output.DangerousGetHandle(), error.DangerousGetHandle()];
        var passed = all.Distinct().ToArray();
        nint size = 0;
        InitializeProcThreadAttributeList(null, 1, 0, ref size);
        var list = new byte[size];
        fixed (byte* attributes = list) fixed (nint* handles = passed) fixed (char* command = line) fixed (char* environment = surroundings.ToString())
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw Refused(info);
            try
            {
                // Without this list the child would get everything that can be inherited here, the caller's pipe among it.
                if (!UpdateProcThreadAttribute(attributes, 0, 0x20002, handles, passed.Length * sizeof(nint), null, null)) throw Refused(info);
                var start = new StartupInfo { Size = sizeof(StartupInfo), Flags = 0x100 /* the three handles count */, Input = all[0], Output = all[1], Error = all[2], Attributes = attributes };
                const uint usual = 0x08000000 /* no window */ | 0x400 /* environment in Unicode */ | 0x80000 /* with attributes */, outOfTheJob = 0x01000000;
                // Out of the starter's job where that is allowed; what is left of it says StaysWithStarter.
                if (!CreateProcessW(null, command, 0, 0, true, MayLeave() ? usual | outOfTheJob : usual, environment, null, &start, out var made)
                    && !CreateProcessW(null, command, 0, 0, true, usual, environment, null, &start, out made)) throw Refused(info);
                CloseHandle(made.Thread);
                return new(new SafeProcessHandle(made.Process, ownsHandle: true), made.Id);
            }
            finally { DeleteProcThreadAttributeList(attributes); GC.KeepAlive(output); GC.KeepAlive(error); }
        }
    }

    /// <summary>Whether this process's own job, if it is in one, lets a new process out.</summary>
    static unsafe bool MayLeave()
    {
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION; its flags are at 16. 0x800: may leave when it asks; 0x1000: is out by itself.
        var limits = stackalloc byte[144];
        return !QueryInformationJobObject(0, 9, limits, 144, 0) || (*(uint*)(limits + 16) & 0x1800) != 0;
    }

    static Failure Refused(ProcessStartInfo info) => new($"{Path.GetFileName(info.FileName)} couldn't be started: {new Win32Exception().Message}");

    /// <summary>One line, as a Windows program takes it apart again: words with spaces in quotes, quotes and the backslashes before them doubled up.</summary>
    internal static string CommandLineOf(IEnumerable<string> words) => string.Join(' ', words.Select(word =>
    {
        if (word.Length > 0 && !word.Any(c => char.IsWhiteSpace(c) || c == '"')) return word;
        var quoted = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in word)
        {
            if (c == '\\') { slashes++; continue; }
            quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }));

    // MARK: Windows' calls

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct StartupInfo
    {
        public int Size; public nint Reserved, Desktop, Title; public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, MoreSize; public nint More;
        public nint Input, Output, Error; public byte* Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public nint Process, Thread; public int Id, ThreadId; }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(char* program, char* line, nint processSecurity, nint threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, char* environment, char* folder, StartupInfo* start, out ProcessInformation made);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool InitializeProcThreadAttributeList(byte* list, int count, int flags, ref nint size);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool UpdateProcThreadAttribute(byte* list, uint flags, nint attribute, void* value, nint size, void* before, void* returned);
    [LibraryImport("kernel32")] private static unsafe partial void DeleteProcThreadAttributeList(byte* list);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessInJob(SafeProcessHandle process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool inside);
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(nint job, int kind, void* answer, int size, nint returned);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out int code);
}
