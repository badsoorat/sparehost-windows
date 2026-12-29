using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// What a Windows computer has for QEMU: QEMU's own Windows build with the firmware in its share folder, Windows Hypervisor
/// Platform, a folder for sockets, DirectSound. The Windows side of LinuxHost; QemuHost picks between the two.
/// </summary>
public static partial class PcHost
{
    /// <summary>Null when QEMU machines can run here; else one sentence. <paramref name="what"/>: "Ubuntu". HostCheck offers the way out.</summary>
    [SupportedOSPlatform("windows")]
    public static string? Problem(string what, bool arm64) =>
        Problem(what, Find(QemuCommand.Program(arm64)) != null && Find("qemu-img") != null, FindFirmware(arm64) != null,
            Accelerator == Slow ? null : HypervisorProblem());

    internal static string? Problem(string what, bool hasQemu, bool hasFirmware, string? hypervisor) =>
        !hasQemu ? NoQemu(what)
        : !hasFirmware ? $"{what} machines need the firmware files that come with QEMU, and this QEMU has none. Install QEMU again."
        : hypervisor;

    internal static string NoQemu(string what) => $"{what} machines need QEMU, which isn't on this computer yet.";

    // MARK: Programs and firmware

    /// <summary>
    /// The folders QEMU may be in, first come first served: SPAREHOST_QEMU, its installer's own, then PATH. Only whole paths: a
    /// "." in PATH would let whatever lies in the current folder run.
    /// </summary>
    static IEnumerable<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("SPAREHOST_QEMU") is { Length: > 0 } own) yield return Path.GetFullPath(own);
        if (Environment.GetEnvironmentVariable("ProgramW6432") is { Length: > 0 } real) yield return Path.Combine(real, "qemu");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu");
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (folder.Trim().Trim('"') is { Length: > 0 } clean && Path.IsPathFullyQualified(clean)) yield return clean;
    }

    /// <summary>Where one of QEMU's programs is, or null.</summary>
    public static string? Find(string program) => Find(program, Folders(), File.Exists);
    internal static string? Find(string program, IEnumerable<string> folders, Func<string, bool> isThere) =>
        folders.Select(folder => Path.Combine(folder, program + ".exe")).FirstOrDefault(isThere);

    /// <summary>
    /// The firmware that comes with QEMU, beside the program that will run it. There is one pair for a processor, without Secure
    /// Boot: QEMU's Secure Boot build for x64 needs the processor's guarded mode (SMM), which Windows Hypervisor Platform doesn't
    /// lend ("System Management Mode not supported by this hypervisor", QEMU 11.2, x86_machine_is_smm_enabled), and QEMU has none for Arm.
    /// </summary>
    public static Firmware? FindFirmware(bool arm64) =>
        Find(QemuCommand.Program(arm64)) is { } program ? FirmwareFiles(arm64, Path.GetDirectoryName(program)!).FirstOrDefault(f => File.Exists(f.Code) && (f.Notes is null ? new FileInfo(f.Code).Length == BlankNotes.CodeSize : File.Exists(f.Notes))) : null;

    /// <summary>
    /// QEMU before 11.2 had the blank notes for Arm under another name. For x64, 11.2 forgot them (its own list still names
    /// edk2-i386-vars.fd, which isn't there), so Sparehost makes them (null; BlankNotes).
    /// </summary>
    internal static IReadOnlyList<Firmware> FirmwareFiles(bool arm64, string folder)
    {
        string At(string name) => Path.Combine(folder, "share", name);
        return arm64
            ? [new(At("edk2-aarch64-code.fd"), At("edk2-aarch64-vars.fd")), new(At("edk2-aarch64-code.fd"), At("edk2-arm-vars.fd"))]
            : [new(At("edk2-x86_64-code.fd"), At("edk2-i386-vars.fd")), new(At("edk2-x86_64-code.fd"), null)];
    }

    // MARK: Speed

    const string Slow = "tcg";
    /// <summary>
    /// "whpx": Windows Hypervisor Platform. SPAREHOST_QEMU_ACCEL=tcg makes QEMU play the processor itself: far too slow for a
    /// person, but it works in a virtual machine, for tests.
    /// </summary>
    public static string Accelerator => Environment.GetEnvironmentVariable("SPAREHOST_QEMU_ACCEL") == Slow ? Slow : "whpx";

    internal enum Hypervisor
    {
        /// <summary>Virtual machines can run at full speed.</summary>
        Ready,
        /// <summary>The Windows feature "Windows Hypervisor Platform" is off.</summary>
        FeatureOff,
        /// <summary>The feature is on, and Windows waits for a restart to finish turning parts of itself on.</summary>
        RestartDue,
        /// <summary>The feature is on and no restart is due, but Windows' hypervisor isn't running: the firmware or the boot settings keep it off.</summary>
        NotRunning,
        /// <summary>This Windows is older than QEMU can use.</summary>
        OldWindows,
    }

    /// <summary>
    /// What to do when the hypervisor is on but didn't start. Only an administrator may read the boot settings, so this is the
    /// likely cause, not a known one, and it doesn't send the person round in circles with restarts.
    /// </summary>
    internal const string BootSettings = "If you have restarted since, Windows' boot settings most likely keep it off: run “bcdedit /set hypervisorlaunchtype auto” in Terminal (Admin), then restart.";

    [SupportedOSPlatform("windows")]
    internal static string? HypervisorProblem() => HypervisorProblem(State, IsVirtual, HostInfo.Current.IsArm64 || FirmwareAllows);

    /// <param name="firmwareAllows">False only when the firmware is known to keep virtualization off.</param>
    internal static string? HypervisorProblem(Hypervisor state, bool isVirtual, bool firmwareAllows) => state switch
    {
        Hypervisor.Ready => null,
        Hypervisor.OldWindows => "This computer's Windows is too old to run virtual machines. Install its updates, then try again.",
        // Some virtual machines are lent the processor's virtualization, and nothing in Windows says so beforehand.
        Hypervisor.FeatureOff when isVirtual => "This computer is a virtual machine itself, and may not be able to run others inside it. To try, turn on the Windows feature “Windows Hypervisor Platform”, then restart.",
        Hypervisor.RestartDue when isVirtual => "This computer is a virtual machine itself, and may not be able to run others inside it. A restart shows it: Windows is still turning on “Windows Hypervisor Platform”.",
        _ when isVirtual => "This computer is a virtual machine itself, and can't run others inside it now: the computer it runs on has to allow that.",
        Hypervisor.FeatureOff => "This computer can't run virtual machines yet: the Windows feature “Windows Hypervisor Platform” is off. Turn it on, then restart.",
        Hypervisor.RestartDue => "This computer can run virtual machines after a restart: Windows is still turning on “Windows Hypervisor Platform”.",
        _ when !firmwareAllows => "This computer can't run virtual machines now: virtualization is off. Turn it on in its firmware settings (Intel VT-x, AMD-V or SVM).",
        _ => "This computer can't run virtual machines now: “Windows Hypervisor Platform” is on, but isn't running. " + BootSettings,
    };

    /// <summary>
    /// Asks Windows itself, with no special rights. First the hypervisor: when it answers, everything is there. Only when it
    /// doesn't, why (a second's work, so the answer is kept for a minute, or until HostCheck.Run asks everything anew).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static Hypervisor State
    {
        get
        {
            if (!IsNewEnough(RuntimeInformation.OSArchitecture == Architecture.Arm64, Environment.OSVersion.Version.Build, UpdateRevision)) return Hypervisor.OldWindows;
            if (IsLent()) return Hypervisor.Ready;
            var (on, at) = feature;
            if (at == 0 || Environment.TickCount64 - at > 60_000) feature = (on, _) = (IsFeatureOn(), Environment.TickCount64);
            return !on ? Hypervisor.FeatureOff : IsRestartDue ? Hypervisor.RestartDue : Hypervisor.NotRunning;
        }
    }
    static (bool On, long At) feature;

    /// <summary>The feature may have been turned on since it was last asked for.</summary>
    internal static void Forget() => feature = default;
    /// <summary>For tests: as if Windows had just said so.</summary>
    internal static void Remember(bool on) => feature = (on, Environment.TickCount64);

    /// <summary>Windows' own mark that turning a part on or off (or an update) ends with the next restart; that takes it away.</summary>
    [SupportedOSPlatform("windows")]
    static bool IsRestartDue
    {
        get
        {
            try { using var mark = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"); return mark != null; }
            catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>The same question QEMU asks first. (Its library is a part of every Windows 11, with the feature on or off.)</summary>
    static unsafe bool IsLent()
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "WinHvPlatform.dll"), out var library)) return false;
        try
        {
            int present = 0;
            uint written = 0;
            // WHvCapabilityCodeHypervisorPresent is 0; the answer a BOOL.
            return NativeLibrary.TryGetExport(library, "WHvGetCapability", out var ask)
                && ((delegate* unmanaged<int, void*, uint, uint*, int>)ask)(0, &present, sizeof(int), &written) >= 0 && present != 0;
        }
        finally { NativeLibrary.Free(library); }
    }

    /// <summary>Whether the feature is turned on, from Windows' own list of its parts (WMI). dism would say it too, but only to an administrator.</summary>
    [SupportedOSPlatform("windows")]
    static bool IsFeatureOn()
    {
        try
        {
            static object? Do(object on, string name, System.Reflection.BindingFlags how, params object[] with) => on.GetType().InvokeMember(name, how, null, on, with);
            const System.Reflection.BindingFlags call = System.Reflection.BindingFlags.InvokeMethod, get = System.Reflection.BindingFlags.GetProperty;
            var locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!)!;
            var service = Do(locator, "ConnectServer", call, ".", @"root\cimv2")!;
            var found = Do(service, "ExecQuery", call, "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='HypervisorPlatform'")!;
            foreach (var one in (System.Collections.IEnumerable)found)
                return Convert.ToInt32(Do(Do(Do(one, "Properties_", get)!, "Item", call, "InstallState")!, "Value", get)) == 1;
        }
        catch (Exception e) when (e is COMException or System.Reflection.TargetInvocationException or InvalidCastException or FormatException or MissingMemberException) { }
        return false;
    }

    /// <summary>
    /// QEMU's own minimum (its page "Windows Hypervisor Platform"): on x64 Windows 10 version 2004, on Arm Windows 11 24H2 with
    /// the updates of May 2025, because earlier ones had an unfinished hypervisor.
    /// </summary>
    internal static bool IsNewEnough(bool arm64, int build, int revision) => arm64 ? build > 26100 || build == 26100 && revision >= 4061 : build >= 19041;

    [SupportedOSPlatform("windows")]
    static int UpdateRevision => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", 0) is int revision ? revision : 0;

    /// <summary>What the maker wrote in the firmware tells a virtual machine from a real computer.</summary>
    [SupportedOSPlatform("windows")]
    internal static bool IsVirtual
    {
        get
        {
            const string bios = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS";
            string Said(string name) => Registry.GetValue(bios, name, "") as string ?? "";
            return LooksVirtual(Said("SystemManufacturer"), Said("SystemProductName"));
        }
    }

    internal static bool LooksVirtual(string maker, string product) =>
        ((string[])["QEMU", "VMware", "innotek", "Parallels", "Xen", "Bochs", "Red Hat", "UTM"]).Any(word => maker.Contains(word, StringComparison.OrdinalIgnoreCase))
        || ((string[])["Virtual Machine", "VirtualBox", "VMware", "KVM", "Virtualization"]).Any(word => product.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The processor's virtualization is on in the firmware, as far as Windows can say. It says no while a hypervisor uses it, so
    /// that is asked too (Windows runs one under itself for its security features). Intel and AMD only: on Arm neither question exists.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool FirmwareAllows => IsProcessorFeaturePresent(21) || X86Base.IsSupported && (X86Base.CpuId(1, 0).Ecx & 1 << 31) != 0;
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsProcessorFeaturePresent(uint feature);

    /// <summary>The processor's parts Windows 11 24H2 asks for, in Linux's words (WindowsHost.Problem reads both).</summary>
    [SupportedOSPlatform("windows")]
    internal static string ProcessorFeatures => $"windows {(IsProcessorFeaturePresent(38) ? "sse4_2" : "")} {(IsProcessorFeaturePresent(34) ? "atomics" : "")}";

    // MARK: Time

    /// <summary>With "Adjust for daylight saving time automatically" off, .NET adds a mark to the name.</summary>
    internal static string PlainTimeZone(string zone) => zone.EndsWith("_dstoff", StringComparison.Ordinal) ? zone[..^"_dstoff".Length] : zone;

    /// <summary>
    /// "India Standard Time" is "Asia/Kolkata" to Linux. Windows' own library of the world's names knows (icu.dll, a part of Windows
    /// since 10 version 1903); .NET would ask the same one, but not in a program that leaves languages out, as Sparehost does.
    /// </summary>
    internal static string LinuxTimeZone(string zone)
    {
        zone = PlainTimeZone(zone);
        if (zone.Contains('/')) return zone;
        try
        {
            unsafe
            {
                var name = stackalloc char[128];
                var status = 0;
                fixed (char* from = zone)
                {
                    var length = ucal_getTimeZoneIDForWindowsID(from, zone.Length, null, name, 128, &status);
                    if (status <= 0 && length is > 0 and < 128) return new string(name, 0, length);
                }
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return "Etc/UTC";
    }
    [LibraryImport("icu")] private static unsafe partial int ucal_getTimeZoneIDForWindowsID(char* zone, int length, byte* region, char* name, int room, int* status);

    // MARK: Paths

    /// <summary>
    /// QEMU for Windows opens nothing whose path has more than plain letters, not even an accent of the computer's own language
    /// (tried with QEMU 11.2), and a person's name in C:\Users may have one. QEMU runs in the machine's folder, so
    /// such a path is written from there ("..\..\run\…"), which leaves the part above, with the person's name, out.
    /// </summary>
    internal static IReadOnlyList<string> Plain(IReadOnlyList<string> arguments, string folder) => [.. arguments.Select(word => Plain(word, folder))];

    internal static string Plain(string word, string folder)
    {
        if (System.Text.Ascii.IsValid(word)) return word;
        // The nearest folder above that both have.
        var up = "";
        for (var above = folder; !string.IsNullOrEmpty(above) && !System.Text.Ascii.IsValid(above); above = above.LastIndexOf('\\') is > 0 and var at ? above[..at] : "", up += @"..\")
        {
            var there = above.Replace(",", ",,") + '\\';   // as QEMU's options write a comma
            if (!word.Contains(there, StringComparison.OrdinalIgnoreCase)) there = above + '\\';
            if (!word.Contains(there, StringComparison.OrdinalIgnoreCase)) continue;
            word = word.Replace(there, up, StringComparison.OrdinalIgnoreCase);
            break;
        }
        // What is left is a folder elsewhere, or the file's own name.
        return System.Text.Ascii.IsValid(word) ? word : throw new Failure($"QEMU can't open files with these letters in their path: {word}. Move them to a folder with plain letters.");
    }

    /// <summary>
    /// The path of a file of the person's own as QEMU can take it: as it is, or by its short name ("FILMS~1"), which Windows keeps on
    /// some drives. When neither works, a Failure says so before anything starts.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static string ForQemu(string file, string folder)
    {
        try { Plain(file, folder); return file; }
        catch (Failure) { }
        return ShortName(file) is { } name && System.Text.Ascii.IsValid(name) ? name
            : throw new Failure($"QEMU can't open {file}, because of the letters in its path. Move the file to a folder with plain letters (A to Z), and give it such a name.");
    }

    [SupportedOSPlatform("windows")]
    static unsafe string? ShortName(string file)
    {
        var name = new char[1024];
        fixed (char* to = name) return GetShortPathNameW(file, to, (uint)name.Length) is > 0 and < 1024 and var length ? new string(name, 0, (int)length) : null;
    }
    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial uint GetShortPathNameW(string file, char* into, uint room);

    // MARK: Sockets

    /// <summary>
    /// A new folder for one running machine's sockets. Windows has unix sockets too: files, no network, no ports. Who may open one
    /// is who may write to its file, so the folder is this person's alone (and Windows' own), whatever its parent allows.
    /// </summary>
    /// <param name="dataFolder">Store.Root of the machine: its sockets are there too, in "run".</param>
    [SupportedOSPlatform("windows")]
    public static string NewSocketFolder(string dataFolder) => NewSocketFolder(dataFolder, Path.GetTempPath());

    [SupportedOSPlatform("windows")]
    internal static string NewSocketFolder(string dataFolder, string temporary)
    {
        // Among the machines, else in the person's own temporary folder if that path is too long for a socket.
        foreach (var root in (string[])[Path.Combine(dataFolder, "run"), Path.Combine(temporary, "sparehost")])
        {
            var folder = Path.Combine(root, $"{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}");
            if (!UnixSocket.Fits(Path.Combine(folder, "clipboard"))) continue;
            Clean(root);
            Mine().CreateDirectory(folder);
            return folder;
        }
        throw new Failure("The folder for this session's sockets has too long a name.");
    }

    /// <summary>Left by a Sparehost that was ended: its number is no longer a running process.</summary>
    static void Clean(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var left in Directory.GetDirectories(root))
        {
            if (!int.TryParse(Path.GetFileName(left).Split('-')[0], out var owner) || IsRunning(owner)) continue;
            try { Directory.Delete(left, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static bool IsRunning(int process)
    {
        try { using var there = Process.GetProcessById(process); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>For this person and Windows itself, nobody else, and nothing taken over from the folder above.</summary>
    [SupportedOSPlatform("windows")]
    static DirectorySecurity Mine()
    {
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in new IdentityReference[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            rules.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return rules;
    }

    // MARK: Sound

    /// <summary>
    /// SDL, a part of QEMU for Windows. It opens a microphone (the one chosen in Windows) only for a machine with the two-way sound
    /// card, so only with the switch Microphone on; then from the machine's start. QEMU's other driver, DirectSound, opens speaker and microphone as QEMU starts, whatever the machine has, and
    /// stops QEMU on a computer without a microphone (audio/dsoundaudio.c, audio_dsound_realize, QEMU 11.2).
    /// </summary>
    public const string Sdl = "sdl";

    /// <summary>Null when this computer has no speakers. Counts them, opens nothing.</summary>
    [SupportedOSPlatform("windows")]
    public static string? SoundDriver() => waveOutGetNumDevs() > 0 ? Sdl : null;

    /// <summary>Counts the microphones Windows would offer, opens nothing.</summary>
    [SupportedOSPlatform("windows")]
    public static bool HasMicrophone => waveInGetNumDevs() > 0;

    [LibraryImport("winmm")] private static partial uint waveOutGetNumDevs();
    [LibraryImport("winmm")] private static partial uint waveInGetNumDevs();
}
