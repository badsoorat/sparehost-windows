using Sparehost.Engine.Qemu;

namespace Sparehost.Engine;

/// <summary>
/// One thing machines need from this computer. <paramref name="Title"/> and <paramref name="Detail"/> are for the person;
/// <paramref name="FixLabel"/> names the button when Sparehost can put it right. Ids: "windows", "virtualization", "hypervisor",
/// "qemu", "android".
/// </summary>
public sealed record HostFinding(string Id, bool Ok, string Title, string Detail, string? FixLabel, HostFix? Fix);

/// <summary>
/// A program that puts a finding right. Run it only with the person's yes. NeedsAdmin: start it as an administrator ("runas"),
/// so Windows asks the person too. winget isn't: the installer it starts asks for itself.
/// </summary>
public sealed record HostFix(string Program, string Arguments, bool NeedsAdmin, bool NeedsRestart);

/// <summary>
/// Looks at this computer and says what stands in the way of running machines. It changes nothing, needs no admin rights and
/// opens no window. Empty on Linux, where one sentence with a command is enough (IMachineKind.Unavailable).
/// </summary>
public static class HostCheck
{
    public static IReadOnlyList<HostFinding> Run()
    {
        if (!OperatingSystem.IsWindows()) return [];
        // Asked for by the person, or right after a fix: nothing remembered counts.
        PcHost.Forget();
        var arm64 = HostInfo.Current.IsArm64;
        var qemu = PcHost.Find(QemuCommand.Program(arm64));
        return Findings(arm64, PcHost.State, PcHost.IsVirtual, PcHost.FirmwareAllows,
            qemu is null || PcHost.Find("qemu-img") is null ? null : Path.GetDirectoryName(qemu), PcHost.FindFirmware(arm64) is not null, Environment.SystemDirectory);
    }

    /// <param name="firmwareAllows">Means nothing on Arm.</param>
    /// <param name="qemu">The folder QEMU is in, or null.</param>
    internal static IReadOnlyList<HostFinding> Findings(bool arm64, PcHost.Hypervisor state, bool isVirtual, bool firmwareAllows, string? qemu, bool hasFirmware, string system)
    {
        var list = new List<HostFinding>();
        var ready = state == PcHost.Hypervisor.Ready;

        if (state == PcHost.Hypervisor.OldWindows)
            list.Add(new("windows", false, "Windows is too old", $"Virtual machines need {(arm64 ? "Windows 11 version 24H2 with the updates of May 2025" : "Windows 10 version 2004")} or later; install Windows' updates.",
                "Open Windows Update", new("ms-settings:windowsupdate", "", NeedsAdmin: false, NeedsRestart: true)));

        // Some virtual machines can run others inside them and some can't. Windows doesn't say which before its own part runs, so
        // until then the next finding is the one that counts; when it is on and doesn't run, nothing in here can help.
        if (!ready && isVirtual)
        {
            if (state == PcHost.Hypervisor.NotRunning)
                list.Add(new("virtualization", false, "This computer is a virtual machine", "It can't run other virtual machines inside it now; the computer it runs on has to allow that.", null, null));
        }
        else if (ready || firmwareAllows && !arm64)
            list.Add(new("virtualization", true, "Virtualization is on", "This computer's processor can run virtual machines at full speed.", null, null));
        // On Arm Windows can't say beforehand, and there is usually no such setting: the next finding shows it.
        else if (!arm64)
            list.Add(new("virtualization", false, "Virtualization seems to be off", "Turn it on in this computer's firmware settings (Intel VT-x, AMD-V or SVM), which open as it starts.", null, null));

        if (ready)
            list.Add(new("hypervisor", true, "Windows Hypervisor Platform is on", "The part of Windows that runs virtual machines is working.", null, null));
        else if (state != PcHost.Hypervisor.OldWindows && !(isVirtual && state == PcHost.Hypervisor.NotRunning))
            list.Add(state switch
            {
                PcHost.Hypervisor.FeatureOff => new("hypervisor", false, "Windows Hypervisor Platform is off", (isVirtual ? Inside : "") + "Sparehost can turn on this part of Windows; then restart this computer.", "Turn on",
                    new(Path.Combine(system, "dism.exe"), "/Online /Enable-Feature /FeatureName:HypervisorPlatform /All /NoRestart", NeedsAdmin: true, NeedsRestart: true)),
                PcHost.Hypervisor.RestartDue => new("hypervisor", false, "Restart to finish", (isVirtual ? Inside : "") + "Windows Hypervisor Platform is turned on, and starts when you restart this computer.", null, null),
                _ when !arm64 && !firmwareAllows => new("hypervisor", false, NotRunning, "It is turned on, but can't start while virtualization is off.", null, null),
                _ => new("hypervisor", false, NotRunning, "It is turned on. " + PcHost.BootSettings, null, null),
            });

        if (qemu is null || !hasFirmware)
            list.Add(new("qemu", false, qemu is null ? "QEMU isn't on this computer" : "QEMU isn't complete", "Ubuntu and Windows machines run on this free program; Sparehost can get it with winget, and Windows asks for your permission.", "Get QEMU",
                new("winget", $"{(qemu is null ? "install" : "install --force")} --id SoftwareFreedomConservancy.QEMU --exact --source winget --silent --disable-interactivity", NeedsAdmin: false, NeedsRestart: false)));
        else list.Add(new("qemu", true, "QEMU is here", $"It is in {qemu}.", null, null));

        if (arm64) list.Add(new("android", false, "No Android phones on this computer", AndroidArm, null, null));
        return list;
    }

    const string Inside = "This computer is a virtual machine, and may not be able to run others inside it. ";
    const string NotRunning = "Windows Hypervisor Platform isn't running";
    const string AndroidArm = "Google does not offer its Android Emulator for Arm computers running Windows yet; Ubuntu and Windows 11 for Arm can be made.";
}
