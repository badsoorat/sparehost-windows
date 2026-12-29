using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// What QEMU machines need from the computer they run on, whichever system it has: LinuxHost answers on Linux, PcHost on
/// Windows. The machines themselves only ask here.
/// </summary>
public static partial class QemuHost
{
    /// <summary>Null when QEMU machines can run here; else one sentence with what to do. <paramref name="what"/>: "Ubuntu".</summary>
    public static string? Problem(string what, HostInfo host) =>
        host.IsWindows && OperatingSystem.IsWindows() ? PcHost.Problem(what, host.IsArm64) : LinuxHost.Problem(what, host);

    /// <summary>Where one of QEMU's programs is ("qemu-img"), or null.</summary>
    public static string? Find(string program) => OperatingSystem.IsWindows() ? PcHost.Find(program) : LinuxHost.Find(program);

    /// <summary>
    /// The firmware a machine starts with. <paramref name="secure"/>: with Microsoft's keys and Secure Boot, which only Linux has
    /// (PcHost says why); on Windows the answer is then the plain one.
    /// </summary>
    public static Firmware? FindFirmware(bool arm64, bool secure = false) => OperatingSystem.IsWindows() ? PcHost.FindFirmware(arm64) : LinuxHost.FindFirmware(arm64, secure);

    /// <summary>
    /// A new folder for one running machine's sockets, open to this person only: on Windows in the data folder the machine is in
    /// (<paramref name="store"/>), on Linux in the session's own folder in memory.
    /// </summary>
    public static string NewSocketFolder(Store store) => OperatingSystem.IsWindows() ? PcHost.NewSocketFolder(store.Root) : LinuxHost.NewSocketFolder();

    /// <summary>QEMU's name for how sound reaches this computer, or null when it can't now.</summary>
    public static string? SoundDriver() => OperatingSystem.IsWindows() ? PcHost.SoundDriver() : LinuxHost.SoundDriver();

    /// <summary>False when this computer is known to have no microphone. On Linux the sound server gives silence then, so it isn't asked.</summary>
    public static bool HasMicrophone => !OperatingSystem.IsWindows() || PcHost.HasMicrophone;

    /// <summary>
    /// What of the switches Sound and Microphone a machine that starts now gets. What this computer doesn't have is left out, and
    /// said once in <paramref name="log"/>: the machine starts all the same.
    /// </summary>
    internal static (string? Driver, bool Microphone) SoundFor(bool sound, bool microphone, string? driver, bool hasMicrophone, bool windows, Action<string> log)
    {
        if (!sound) return (null, microphone);
        if (driver == null && windows)
        {
            // The microphone is a part of the sound card, and there is none then.
            log("sound: this computer has no speakers, so the machine starts without sound" + (microphone ? ", and its microphone is off because of that" : ""));
            return (null, false);
        }
        if (driver == null) log("sound: this session has no sound server, so the machine starts without sound");
        if (microphone && !hasMicrophone) { log("microphone: this computer has no microphone, so the machine starts without one"); microphone = false; }
        return (driver, microphone);
    }

    /// <summary>This computer is a virtual machine itself, and its processor is lent on to ours. (Windows lends none on Arm.)</summary>
    public static bool IsNested => !OperatingSystem.IsWindows() && LinuxHost.IsVirtual;

    /// <summary>What runs the machine's processors: this computer's own ("kvm", "whpx") or, for tests on Windows, a program ("tcg").</summary>
    public static string Accelerator => OperatingSystem.IsWindows() ? PcHost.Accelerator : "kvm";

    /// <summary>This computer's time zone as Linux names it ("Asia/Kolkata"), for an Ubuntu inside.</summary>
    public static string LinuxTimeZone => OperatingSystem.IsWindows() ? PcHost.LinuxTimeZone(TimeZoneInfo.Local.Id) : TimeZoneInfo.Local.Id;
    /// <summary>...and as Windows names it ("India Standard Time"), for a Windows inside.</summary>
    public static string WindowsTimeZone => OperatingSystem.IsWindows() ? PcHost.PlainTimeZone(TimeZoneInfo.Local.Id) : WindowsSetup.TimeZoneFor(TimeZoneInfo.Local.Id);

    /// <summary>
    /// Starts QEMU in the machine's folder with its messages in <paramref name="log"/> (a file there), so that it ends when its
    /// owner does. On Linux the owner is the calling thread, which must stay for as long as it runs; on Windows this process.
    /// </summary>
    internal static Process Start(string program, IReadOnlyList<string> arguments, string folder, string log)
    {
        if (OperatingSystem.IsWindows()) return PcProcess.Start(program, PcHost.Plain(arguments, folder), folder, Path.Combine(folder, log));
        var process = new Process { StartInfo = LinuxHost.Launch(program, arguments, folder, log, deaf: true) };
        process.Start();
        return process;
    }

    /// <summary>Runs the disk tool to its end; <paramref name="failure"/> starts the sentence when it can't do what it was asked.</summary>
    internal static async Task RunDiskToolAsync(IReadOnlyList<string> arguments, string failure, CancellationToken cancel)
    {
        const string noTool = "The disk tool (qemu-img) didn't start.";
        // On Windows it runs in the disk's own folder (PcHost.Plain). Linux finds it by its name, as before.
        var folder = OperatingSystem.IsWindows() ? Path.GetDirectoryName(arguments.First(Path.IsPathFullyQualified))! : "";
        if (OperatingSystem.IsWindows()) arguments = PcHost.Plain(arguments, folder);
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? PcHost.Find("qemu-img") ?? throw new Failure(PcHost.NoQemu("Virtual")) : "qemu-img", arguments)
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
        };
        Process process;
        try { process = Process.Start(start) ?? throw new Failure(noTool); }
        catch (Win32Exception) when (OperatingSystem.IsWindows()) { throw new Failure(noTool); }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancel);
            var words = await process.StandardError.ReadToEndAsync(cancel);
            await output;
            await process.WaitForExitAsync(cancel);
            if (process.ExitCode != 0) throw new Failure(failure + ToolName().Replace(words.Trim(), ""));
        }
    }

    /// <summary>"qemu-img: " before its words; on Windows "C:\Program Files\qemu\qemu-img.exe: ".</summary>
    [GeneratedRegex(@"^(.*\\)?qemu-img(\.exe)?: ", RegexOptions.Multiline)] private static partial Regex ToolName();
}
