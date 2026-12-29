using Sparehost.Engine;
using Sparehost.Engine.Apple;

namespace Sparehost;

/// <summary>What New virtual machine found out about the tool that makes and runs a macOS or an iPhone machine, and about this PC.</summary>
/// <param name="Page">The address of the project's own page.</param>
/// <param name="Problem">One sentence that stops Create; null when a machine can be made.</param>
/// <param name="Warnings">Shown; they stop nothing.</param>
/// <param name="Phones">iPhone: the tool's finished phones.</param>
public sealed record AppleLook(string Tool, string Page, bool Found, string? Version, string? Problem, IReadOnlyList<string> Warnings, IReadOnlyList<PhoneEntry> Phones)
{
    /// <summary>iPhone: why no new phone can be made now, though one that exists could be linked; null when it can.</summary>
    public string? MakingProblem { get; init; }
}

/// <summary>macOS and iPhone: machines that a tool of someone else's runs, in that tool's own window.</summary>
public interface IAppleDesk
{
    /// <summary>The person has agreed to Apple's notice, once for both.</summary>
    bool Agreed { get; }
    void Agree();
    /// <summary>Looks for the tool and checks this PC. Takes some seconds.</summary>
    Task<AppleLook> LookAsync(GuestOS os, CancellationToken cancel = default);
    /// <summary>What the person has to do inside macOS now, one line each.</summary>
    IReadOnlyList<string> ToDo(Machine machine, IRunningMachine? running);
    /// <summary>macOS: Apple's installer still has to be gone through.</summary>
    bool InstallPending(Machine machine);
    /// <summary>"macOS is installed". Returns the tool's answer.</summary>
    Task<string> FinishInstallAsync(string name);
    /// <summary>iPhone: it is in the machine's folder, so it goes when its machine is deleted. A linked one stays.</summary>
    bool IsInside(Machine machine);
}

/// <summary>The engine's answers.</summary>
sealed class EngineApple(HostServices host) : IAppleDesk
{
    static MacKind Mac => (MacKind)Kinds.For(GuestOS.MacOS);
    static IPhoneKind Phone => (IPhoneKind)Kinds.For(GuestOS.IOS);

    public bool Agreed => AppleNotice.IsAgreed(host.Store);
    public void Agree() => AppleNotice.Agree(host.Store);

    // Off the window's thread: this reads folders and runs the tool.
    public Task<AppleLook> LookAsync(GuestOS os, CancellationToken cancel = default) => Task.Run(() => os == GuestOS.MacOS ? MacAsync(cancel) : PhoneAsync(cancel), cancel);

    async Task<AppleLook> MacAsync(CancellationToken cancel)
    {
        var offer = await Mac.OfferAsync(host, cancel);
        return new(MacOffer.Tool, MacOffer.Page, offer.IsToolFound, offer.Version, offer.Problem, offer.Warnings, []);
    }

    async Task<AppleLook> PhoneAsync(CancellationToken cancel)
    {
        var tool = await Phone.ToolAsync(host.Info, cancel);
        var look = new AppleLook(tool.Name, tool.Page, tool.Found, tool.Version, tool.Problem, [], []);
        if (!tool.Found) return look;
        var warnings = await Phone.WarningsAsync(host.Info, cancel);
        return look with
        {
            Problem = tool.Problem ?? Phone.Refusal(host, making: false),
            MakingProblem = Phone.Refusal(host, making: true),
            Warnings = tool.Warning is { } own ? [own, .. warnings] : warnings,
            Phones = Phone.Phones(host),
        };
    }

    public IReadOnlyList<string> ToDo(Machine machine, IRunningMachine? running) =>
        running is MacMachine mac ? mac.Notes : machine.Guest == GuestOS.MacOS ? MacKind.ToDo(host.Store, machine.Name) : [];
    public bool InstallPending(Machine machine) => machine.Guest == GuestOS.MacOS && MacKind.IsInstallPending(host.Store, machine.Name);
    public Task<string> FinishInstallAsync(string name) => Task.Run(() => Mac.FinishInstallAsync(host, name));
    public bool IsInside(Machine machine) => IPhoneKind.IsInside(host.Store, machine);
}
