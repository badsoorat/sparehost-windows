namespace Sparehost.Engine;

/// <summary>Every kind of machine Sparehost knows, in the order the app shows them.</summary>
public static class Kinds
{
    public static readonly IReadOnlyList<IMachineKind> All =
    [
        new Qemu.UbuntuKind(),
        new Qemu.WindowsKind(),
        new Android.AndroidKind(),
        OperatingSystem.IsWindows() ? new Apple.MacKind(new Apple.ProcessToolRunner(), new Apple.RealAppleHost(), Qemu.PcHost.HypervisorProblem) : new Apple.MacKind(),
        new Apple.IPhoneKind(),
    ];

    public static IMachineKind For(GuestOS os) => All.First(kind => kind.Os == os);

    // MARK: Machines that are off
    // macOS and iPhone machines are kept by a tool of someone else's, so not everything about them is in Sparehost's own files.

    /// <summary>
    /// The machine is off and is about to be deleted: takes it away from the tool that keeps it. Its folder is still whole. Throws
    /// Failure if it can't be deleted, and then nothing may be.
    /// </summary>
    public static Task DeletingAsync(IMachineKind kind, Machine machine, HostServices host, CancellationToken cancel = default) => kind switch
    {
        Apple.MacKind mac => mac.DeleteAsync(host, machine.Name, cancel),
        Apple.IPhoneKind phone => phone.DeletingAsync(machine, host, cancel),
        _ => Task.CompletedTask,
    };

    /// <summary>`sparehost ask NAME ACTION` for one that is off. One that is on is asked itself (IRunningMachine.AskAsync).</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> AskWhileOffAsync(IMachineKind kind, Machine machine, HostServices host, string action) => (kind, action) switch
    {
        (Apple.MacKind mac, "finish-install") => new Dictionary<string, string>
        {
            ["name"] = machine.Name, ["installer"] = "finished", ["note"] = await mac.FinishInstallAsync(host, machine.Name),
        },
        _ => throw new Failure($"“{machine.Name}” is off. Start it first: sparehost start {machine.Name}"),
    };
}
