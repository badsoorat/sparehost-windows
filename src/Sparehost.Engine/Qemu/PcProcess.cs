using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// Programs Sparehost runs in the background on Windows: with no window, their messages in a file, and ended by Windows itself
/// when this process ends, however it ends. That is a job object: Windows ends every program in it when its last handle goes, and
/// only this process has one. .NET's own Process can't do these three together (and would pass every open handle on).
/// </summary>
[SupportedOSPlatform("windows")]
static unsafe partial class PcProcess
{
    /// <summary>
    /// Starts a program. <paramref name="log"/>: the file for its messages, or null for none. <paramref name="stays"/>: it lives on
    /// after this process (adb's own helper does).
    /// </summary>
    /// <exception cref="Win32Exception">Windows can't start it.</exception>
    public static Process Start(string program, IReadOnlyList<string> arguments, string folder, string? log, IReadOnlyDictionary<string, string>? environment = null, bool stays = false)
    {
        var secure = new SecurityAttributes { Length = sizeof(SecurityAttributes), Inherit = 1 };
        using var nothing = Open("NUL", GenericRead | GenericWrite, OpenExisting, ref secure);
        using var messages = log == null ? null : Open(log, GenericWrite, CreateAlways, ref secure);
        nint input = nothing.DangerousGetHandle(), output = messages?.DangerousGetHandle() ?? input;

        nuint size = 0;
        InitializeProcThreadAttributeList(null, 2, 0, ref size);
        var list = (byte*)NativeMemory.Alloc(size);
        var ready = false;
        try
        {
            Check(InitializeProcThreadAttributeList(list, 2, 0, ref size));
            ready = true;
            // Only these handles go to the program, nothing else this process has open.
            var handles = stackalloc nint[2] { input, output };
            Check(UpdateProcThreadAttribute(list, 0, AttributeHandleList, handles, (nuint)((output == input ? 1 : 2) * sizeof(nint)), null, null));
            // In the job from its first moment: no time between its start and the job in which this process could go.
            var job = stays ? 0 : Job.DangerousGetHandle();
            if (!stays) Check(UpdateProcThreadAttribute(list, 0, AttributeJobList, &job, (nuint)sizeof(nint), null, null));

            var start = new StartupInfoEx { Size = sizeof(StartupInfoEx), Flags = UseStandardHandles, Input = input, Output = output, Error = output, Attributes = list };
            var line = (CommandLine(program, arguments) + "\0").ToCharArray();
            var block = environment == null ? null : EnvironmentBlock(environment);
            ProcessInformation made;
            bool started;
            fixed (char* words = line, block_ = block, at = folder, file = program)
                started = CreateProcessW(file, words, null, null, true, ExtendedStartupInfo | NoWindow | UnicodeEnvironment | Suspended, block_, at, &start, &made);
            if (!started) throw new Win32Exception(Marshal.GetLastPInvokeError());
            // It doesn't run yet: .NET can't take over a program that ended already, and one that can't work ends at once.
            // The handle taken now lets its exit code be read after its end.
            Process? process = null;
            try
            {
                process = Process.GetProcessById(made.Id);
                _ = process.SafeHandle;
                if (ResumeThread(made.Thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastPInvokeError());
                return process;
            }
            catch { TerminateProcess(made.Process, 1); process?.Dispose(); throw; }
            finally { CloseHandle(made.Thread); CloseHandle(made.Process); }
        }
        finally
        {
            if (ready) DeleteProcThreadAttributeList(list);
            NativeMemory.Free(list);
        }
    }

    // MARK: Words

    /// <summary>A command line that Windows' programs take apart into exactly these words again.</summary>
    internal static string CommandLine(string program, IEnumerable<string> arguments) => string.Join(' ', arguments.Prepend(program).Select(Quoted));

    static string Quoted(string word)
    {
        if (word.Length > 0 && !word.Any(c => c is ' ' or '\t' or '\n' or '\v' or '"')) return word;
        var text = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in word)
        {
            // Backslashes count only before a quote: there each one is written twice.
            if (c == '\\') { slashes++; continue; }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }

    /// <summary>This process's surroundings with some values changed.</summary>
    static string EnvironmentBlock(IReadOnlyDictionary<string, string> changed)
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry one in Environment.GetEnvironmentVariables()) all[(string)one.Key] = (string?)one.Value ?? "";
        foreach (var (name, value) in changed) all[name] = value;
        return string.Concat(all.Select(pair => $"{pair.Key}={pair.Value}\0")) + "\0";
    }

    // MARK: The job

    static readonly Lazy<SafeFileHandle> job = new(() =>
    {
        var made = CreateJobObjectW(null, null);
        if (made.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var limits = new ExtendedLimits();
        limits.Basic.LimitFlags = KillOnJobClose;
        Check(SetInformationJobObject(made, ExtendedLimitInformation, &limits, sizeof(ExtendedLimits)));
        return made;
    });
    /// <summary>One for this process, never closed by it: Windows does that when it ends.</summary>
    static SafeFileHandle Job => job.Value;

    // MARK: Files

    /// <summary>A file without its empty parts on the disk: a new disk of 32 GB then takes no space until something is written.</summary>
    public static void MakeSparse(SafeFileHandle file)
    {
        uint back;
        Check(DeviceIoControl(file, SetSparse, null, 0, null, 0, &back, null));
    }

    static SafeFileHandle Open(string path, uint access, uint how, ref SecurityAttributes secure)
    {
        var handle = CreateFileW(path, access, ShareRead | ShareWrite, ref secure, how, 0, 0);
        return handle.IsInvalid ? throw new Win32Exception(Marshal.GetLastPInvokeError()) : handle;
    }

    static void Check(bool worked) { if (!worked) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    // MARK: Windows

    const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ShareRead = 1, ShareWrite = 2, CreateAlways = 2, OpenExisting = 3;
    const uint ExtendedStartupInfo = 0x00080000, NoWindow = 0x08000000, UnicodeEnvironment = 0x400, Suspended = 0x4, KillOnJobClose = 0x2000, SetSparse = 0x000900C4;
    const int UseStandardHandles = 0x100, ExtendedLimitInformation = 9;
    const nuint AttributeHandleList = 0x00020002, AttributeJobList = 0x0002000D;

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes { public int Length; public nint Descriptor; public int Inherit; }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
        public byte* Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public nint Process, Thread; public int Id, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint LeastMemory, MostMemory;
        public uint ProcessCount;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong Reads, Writes, Others, BytesRead, BytesWritten, BytesOther;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, ref SecurityAttributes secure, uint how, uint flags, nint template);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(char* program, char* line, void* process, void* thread, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, char* environment, char* folder, StartupInfoEx* start, ProcessInformation* made);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(byte* list, int count, int flags, ref nuint size);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(byte* list, uint flags, nuint attribute, void* value, nuint size, void* before, void* sizeBefore);
    [LibraryImport("kernel32")] private static partial void DeleteProcThreadAttributeList(byte* list);
    [LibraryImport("kernel32", SetLastError = true)] private static partial SafeFileHandle CreateJobObjectW(void* secure, char* name);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int kind, void* information, int length);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, void* input, int inputSize, void* output, int outputSize, uint* back, void* overlapped);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32", SetLastError = true)] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateProcess(nint process, uint code);
}
