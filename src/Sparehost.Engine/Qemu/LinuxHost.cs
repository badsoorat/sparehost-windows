using System.Diagnostics;

namespace Sparehost.Engine.Qemu;

/// <summary>The firmware a machine starts with: its program (never changed) and a blank copy of its notes (null: none came with it, BlankNotes).</summary>
public sealed record Firmware(string Code, string? Notes);

/// <summary>
/// What a Linux computer has for QEMU: the programs and firmware from Ubuntu's own packages, KVM, a folder for sockets, the
/// sound server. Everything here is about Linux; another host gets a class of its own like this one.
/// </summary>
public static class LinuxHost
{
    /// <summary>Null when QEMU machines can run here; else one sentence with what to do. <paramref name="what"/>: "Ubuntu".</summary>
    public static string? Problem(string what, HostInfo host)
    {
        if (!host.IsLinux) return $"{what} machines can't be made on this computer yet.";
        if (Find(QemuCommand.Program(host.IsArm64)) == null || Find("qemu-img") == null || FindFirmware(host.IsArm64) == null)
            return $"{what} machines need QEMU. Install it with: sudo apt install {string.Join(' ', Packages(host.IsArm64))}";
        return KvmProblem(File.Exists("/dev/kvm"), MayUseKvm());
    }

    /// <summary>Ubuntu's packages with the program, its sound drivers, the disk tool and the firmware.</summary>
    public static IReadOnlyList<string> Packages(bool arm64) =>
        [arm64 ? "qemu-system-arm" : "qemu-system-x86", "qemu-system-gui", "qemu-utils", arm64 ? "qemu-efi-aarch64" : "ovmf"];

    internal static string? KvmProblem(bool isThere, bool mayUse) =>
        !isThere ? "This computer can't run virtual machines now: Linux has no KVM (/dev/kvm). Turn on virtualization in the computer's firmware settings (Intel VT-x, AMD-V or SVM), then restart."
        : !mayUse ? "Your account may not run virtual machines on this computer. Run sudo usermod -aG kvm $USER in a terminal, then restart the computer."
        : null;

    static bool MayUseKvm()
    {
        try { using var kvm = File.Open("/dev/kvm", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static readonly Lazy<bool> isVirtual = new(() =>
    {
        if (Find("systemd-detect-virt") is not { } tool) return false;
        using var asked = Process.Start(new ProcessStartInfo(tool, ["--vm", "--quiet"]) { UseShellExecute = false });
        asked?.WaitForExit();
        return asked?.ExitCode == 0;
    });
    /// <summary>This computer is a virtual machine itself.</summary>
    public static bool IsVirtual => isVirtual.Value;

    /// <summary>Where a program is, or null.</summary>
    public static string? Find(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Concat(["/usr/bin", "/bin", "/usr/local/bin"])
            .Where(folder => folder.StartsWith('/')).Select(folder => Path.Combine(folder, program)).FirstOrDefault(File.Exists);

    /// <summary>
    /// The firmware files of Ubuntu's packages qemu-efi-aarch64 and ovmf, the same on 24.04 and 26.04. <paramref name="secure"/>:
    /// the pair with Microsoft's keys and Secure Boot, which Windows 11 asks for.
    /// </summary>
    public static Firmware? FindFirmware(bool arm64, bool secure = false) => FirmwareFiles(arm64, secure).FirstOrDefault(f => File.Exists(f.Code) && File.Exists(f.Notes));

    internal static IReadOnlyList<Firmware> FirmwareFiles(bool arm64, bool secure) => (arm64, secure) switch
    {
        (true, false) => [new("/usr/share/AAVMF/AAVMF_CODE.no-secboot.fd", "/usr/share/AAVMF/AAVMF_VARS.fd"), new("/usr/share/AAVMF/AAVMF_CODE.fd", "/usr/share/AAVMF/AAVMF_VARS.fd")],
        (true, true) => [new("/usr/share/AAVMF/AAVMF_CODE.ms.fd", "/usr/share/AAVMF/AAVMF_VARS.ms.fd")],
        (false, false) => [new("/usr/share/OVMF/OVMF_CODE_4M.fd", "/usr/share/OVMF/OVMF_VARS_4M.fd")],
        (false, true) => [new("/usr/share/OVMF/OVMF_CODE_4M.ms.fd", "/usr/share/OVMF/OVMF_VARS_4M.ms.fd")],
    };

    // MARK: Sockets

    /// <summary>The person's own folder in memory, emptied at every sign-out: sockets need a short path (UnixSocket.LongestPath).</summary>
    public static string RuntimeFolder =>
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } folder && Directory.Exists(folder)
            ? Path.Combine(folder, "sparehost") : $"/tmp/sparehost-{Environment.UserName}";

    /// <summary>A new folder for one running machine's sockets, open to this person only.</summary>
    public static string NewSocketFolder()
    {
        const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root = RuntimeFolder;
        Directory.CreateDirectory(root, mine);
        // In /tmp somebody else may have made it first; then nothing of ours goes in.
        if ((File.GetUnixFileMode(root) & ~mine) != 0) File.SetUnixFileMode(root, mine);
        foreach (var left in Directory.GetDirectories(root))
        {
            // Left by a Sparehost that was killed: its number is no longer a running process.
            if (int.TryParse(Path.GetFileName(left).Split('-')[0], out var owner) && !Directory.Exists($"/proc/{owner}"))
                try { Directory.Delete(left, recursive: true); } catch (IOException) { }
        }
        var folder = Path.Combine(root, $"{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(folder, mine);
        if (!UnixSocket.Fits(Path.Combine(folder, "clipboard"))) throw new Failure($"The folder for this session's sockets has too long a name: {root}");
        return folder;
    }

    // MARK: Sound

    /// <summary>QEMU's driver for this session's sound server, or null when there is none (over ssh with nobody signed in).</summary>
    public static string? SoundDriver()
    {
        var session = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(session)) return null;
        // The drivers are files of the package qemu-system-gui; QEMU refuses to start with one that isn't installed.
        bool Has(string driver) => Directory.Exists("/usr/lib") && Directory.GetDirectories("/usr/lib", "*-linux-gnu")
            .Any(folder => File.Exists(Path.Combine(folder, "qemu", $"audio-{driver}.so")));
        if (File.Exists(Path.Combine(session, "pipewire-0")) && Has("pipewire")) return "pipewire";
        return File.Exists(Path.Combine(session, "pulse", "native")) && Has("pa") ? "pa" : null;
    }

    // MARK: Programs

    /// <summary>
    /// How QEMU is started: its messages go straight into <paramref name="log"/> (a file in <paramref name="folder"/>), and it
    /// ends when the thread that started it does (setpriv, a part of every Linux), so a Sparehost that crashes leaves no
    /// machine running that nobody can reach. The caller must keep that thread for as long as QEMU runs.
    ///
    /// <paramref name="deaf"/>: the program doesn't hear "end" (TERM, HUP) itself. When a session ends, or systemd stops a
    /// unit, every process in it is told to end at once; a machine would lose power before Sparehost could ask it to shut
    /// down. A deaf QEMU still ends with the thread that started it (then with INT), and Sparehost ends it through its own line.
    /// </summary>
    public static ProcessStartInfo Launch(string program, IEnumerable<string> arguments, string folder, string log, bool deaf = false)
    {
        var run = deaf ? "exec env --block-signal=TERM --block-signal=HUP setpriv --pdeathsig INT -- " : "exec setpriv --pdeathsig TERM -- ";
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = folder, UseShellExecute = false };
        foreach (var word in (string[])["-c", "log=\"$1\"; shift; " + run + "\"$@\" > \"$log\" 2>&1 < /dev/null", "sh", log, program, .. arguments])
            start.ArgumentList.Add(word);
        return start;
    }
}
