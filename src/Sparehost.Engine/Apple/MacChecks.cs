using System.Runtime.InteropServices;

namespace Sparehost.Engine.Apple;

/// <summary>What a macOS machine asks of this PC. The rules are plain functions: what was measured is passed in.</summary>
public static class MacChecks
{
    public const int LeastMemoryGiB = 8, GoodMemoryGiB = 16;
    /// <summary>What must be free to make one.</summary>
    public const long LeastFreeBytes = 80_000_000_000;

    /// <param name="KernelRelease">Linux: "7.0.0-14-generic".</param>
    /// <param name="Accelerator">Why this PC can't run virtual machines at all now (KVM, Windows Hypervisor Platform); null when it can.</param>
    public sealed record Facts(bool IsLinux, long MemoryBytes, long FreeBytes, string? KernelRelease, string? Accelerator);

    /// <summary>The first thing that stops a macOS machine from being made here; null when nothing does.</summary>
    public static string? Problem(Facts facts) =>
        facts.Accelerator
        ?? (ResourcePlan.HostGiB(facts.MemoryBytes) < LeastMemoryGiB ? $"macOS machines need a PC with {LeastMemoryGiB} GB of memory or more. This PC has {ResourcePlan.HostGiB(facts.MemoryBytes)} GB."
        : facts.FreeBytes < LeastFreeBytes ? $"Not enough disk space for a macOS machine: it needs {LeastFreeBytes / 1_000_000_000} GB, and {Math.Max(0, facts.FreeBytes) / 1_000_000_000} GB is free."
        : null);

    /// <summary>What a person should know and that stops nothing.</summary>
    public static IReadOnlyList<string> Warnings(Facts facts)
    {
        var all = new List<string>();
        if (ResourcePlan.HostGiB(facts.MemoryBytes) < GoodMemoryGiB)
            all.Add($"This PC has {ResourcePlan.HostGiB(facts.MemoryBytes)} GB of memory. macOS machines work better on one with {GoodMemoryGiB} GB or more.");
        if (NeedsPlainGraphics(facts))
            all.Add($"This PC's Linux ({(Kernel(facts.KernelRelease) is { } kernel ? kernel.ToString() : "unknown version")}) is older than 7.2, so macOS runs without graphics acceleration. It will be slow.");
        return all;
    }

    /// <summary>
    /// reims-ctl doesn't start a machine with its own graphics driver on a Linux older than 7.2. One whose version can't be read
    /// counts as old: the plain graphics start on every Linux.
    /// </summary>
    public static bool NeedsPlainGraphics(Facts facts) => facts.IsLinux && (Kernel(facts.KernelRelease) is not { } kernel || kernel < new Version(7, 2));

    /// <summary>7.0 from "7.0.0-14-generic".</summary>
    static Version? Kernel(string? release) =>
        release?.Split('.', '-', '+') is [var major, var minor, ..] && int.TryParse(major, out var first) && int.TryParse(minor, out var second) ? new(first, second) : null;

    // MARK: Asking this PC

    /// <summary>KVM on Linux, Windows Hypervisor Platform on Windows; null when it can be used.</summary>
    public static string? AcceleratorProblem() =>
        OperatingSystem.IsWindows() ? WindowsProblem(IsHypervisorRunning())
        : OperatingSystem.IsLinux() ? Qemu.LinuxHost.KvmProblem(File.Exists("/dev/kvm"), MayUseKvm())
        : null;

    internal static string? WindowsProblem(bool running) => running ? null
        : "This computer can't run virtual machines yet: the Windows feature “Windows Hypervisor Platform” is off or isn't running. Turn it on, then restart.";

    static bool MayUseKvm()
    {
        try { using var kvm = File.Open("/dev/kvm", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Windows' own answer, with no special rights: is its hypervisor there for programs?</summary>
    static unsafe bool IsHypervisorRunning()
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
}
