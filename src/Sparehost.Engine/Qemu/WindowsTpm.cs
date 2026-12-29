using System.ComponentModel;
using System.Diagnostics;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// A machine's security chip (TPM 2.0), which Windows 11 asks for: Ubuntu's swtpm, one for each running machine, joined to QEMU by
/// a socket. What it keeps (keys) stays in the machine's folder, in tpm/.
///
/// Its socket is in the machine's folder too, not with the others: Ubuntu's security rules (AppArmor) let swtpm write only in
/// the person's home folder and in /tmp. Both programs run in that folder, so the socket's path is one short name.
/// </summary>
sealed class WindowsTpm : IDisposable
{
    public const string Folder = "tpm", Socket = "tpm.sock";

    readonly Process process;
    WindowsTpm(Process process) => this.process = process;

    /// <summary>
    /// It ends when QEMU lets go of the socket ("terminate"), however QEMU ends, so none stays behind.
    /// </summary>
    internal static IReadOnlyList<string> Arguments =>
        ["socket", "--tpm2", "--tpmstate", $"dir={Folder},mode=0600", "--ctrl", $"type=unixio,path={Socket},mode=0600", "--terminate"];

    /// <summary>Starts it in a machine's folder, and returns once QEMU can connect.</summary>
    public static async Task<WindowsTpm> StartAsync(string folder, CancellationToken cancel)
    {
        Private.Folder(Path.Combine(folder, Folder));
        var socket = Path.Combine(folder, Socket);
        File.Delete(socket);   // left by a crash
        var program = LinuxHost.Find("swtpm") ?? throw new Failure(WindowsHost.NoTpm);
        var start = new ProcessStartInfo(program, Arguments) { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true };
        Process process;
        try { process = Process.Start(start) ?? throw new Win32Exception(); }
        catch (Win32Exception e) { throw new Failure("Windows' security chip (swtpm) didn't start: " + e.Message); }
        var tpm = new WindowsTpm(process);
        var words = "";
        process.ErrorDataReceived += (_, line) => { if (!string.IsNullOrWhiteSpace(line.Data)) words = line.Data; };
        process.OutputDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        try
        {
            for (var attempt = 0; attempt < 200 && !process.HasExited; attempt++)
            {
                if (File.Exists(socket)) return tpm;
                await Task.Delay(25, cancel);
            }
            await Task.Delay(50, cancel);   // its last words arrive
            throw new Failure($"Windows' security chip (swtpm) didn't start{(words.Length > 0 ? ": " + words : ".")}{(InHome(folder) ? "" : " Ubuntu lets it work only inside your home folder, and this machine is outside it.")}");
        }
        catch { tpm.Dispose(); throw; }
    }

    static bool InHome(string folder) =>
        Path.GetFullPath(folder).StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/", StringComparison.Ordinal);

    /// <summary>After QEMU ended: waits for it to put its keys away and end. One that QEMU never reached is ended.</summary>
    public void Dispose()
    {
        try { if (!process.WaitForExit(2000)) { process.Kill(); process.WaitForExit(2000); } }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        process.Dispose();
    }
}

/// <summary>What a computer needs for Windows 11 besides what every QEMU machine needs (QemuHost).</summary>
static class WindowsHost
{
    internal const string NoTpm = "Windows machines need swtpm, the security chip Windows 11 asks for. Install it with: sudo apt install swtpm";

    /// <summary>
    /// This computer can give a machine a security chip and Secure Boot. Linux can (swtpm, Ubuntu's firmware). Windows can't:
    /// QEMU's chip is left out of its Windows build ("TPM emulation only available on POSIX systems", QEMU's meson.build), swtpm
    /// has no Windows build, and Secure Boot needs what Windows Hypervisor Platform doesn't lend (PcHost.FindFirmware). There
    /// Windows' own setup is told not to ask for them (WindowsSetup), and the person is told before (Notice).
    /// </summary>
    public static bool HasTpm => !OperatingSystem.IsWindows();

    /// <summary>What a person should know before making a Windows here; null when there is nothing to say.</summary>
    public static string? Notice(bool hasTpm) => hasTpm ? null
        : "A Windows made on this computer has no security chip (TPM) and no Secure Boot. Windows 11 works without them, but Microsoft doesn't support it, may hold back some updates, and a few apps and games won't start.";

    /// <summary>Null when a Windows 11 can run here; else one sentence.</summary>
    public static string? Problem(HostInfo host) => !HasTpm
        ? QemuHost.Problem("Windows", host) ?? Problem(host.IsArm64, hasTpm: true, hasFirmware: true, processorFeatures.Value)
        : LinuxHost.Problem("Windows", host) ?? Problem(host.IsArm64, LinuxHost.Find("swtpm") != null, LinuxHost.FindFirmware(host.IsArm64, secure: true) != null, processorFeatures.Value);

    /// <summary>Null when a new one fits in this computer's memory.</summary>
    public static string? TooLittleMemory(HostInfo host)
    {
        var needs = ResourcePlan.Windows;
        return new ResourcePlan(needs, host.MemoryBytes, host.Cores, 0).Memory == ResourcePlan.MemoryStatus.NotEnoughMemory
            ? $"Windows 11 needs {needs.MinimumMemoryGiB} GB of memory for itself, and this computer has {ResourcePlan.HostGiB(host.MemoryBytes)} GB in all: too little for both."
            : null;
    }

    static readonly Lazy<string> processorFeatures = new(() =>
    {
        if (OperatingSystem.IsWindows()) return PcHost.ProcessorFeatures;
        // "Features : fp asimd ... atomics" on Arm, "flags : fpu ... sse4_2" on x64.
        try { return File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("Features") || line.StartsWith("flags")) ?? ""; }
        catch (IOException) { return ""; }
    });

    internal static string? Problem(bool arm64, bool hasTpm, bool hasFirmware, string features)
    {
        if (!hasTpm) return NoTpm;
        if (!hasFirmware) return $"Windows machines need firmware with Secure Boot. Install it with: sudo apt install {(arm64 ? "qemu-efi-aarch64" : "ovmf")}";
        // Windows 11 24H2 and later stop at once on a processor without these (a Raspberry Pi 4, PCs from before 2009).
        var words = features.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && !words.Contains(arm64 ? "atomics" : "sse4_2") ? "This computer's processor is too old for Windows 11." : null;
    }
}
