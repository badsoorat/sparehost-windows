namespace Sparehost.Engine;

/// <summary>Every kind of machine Sparehost knows, in the order the app shows them.</summary>
public static class Kinds
{
    public static readonly IReadOnlyList<IMachineKind> All =
    [
        new Qemu.UbuntuKind(),
        new Qemu.WindowsKind(),
        new Android.AndroidKind(),
        new AppleKind(GuestOS.MacOS),
        new AppleKind(GuestOS.IOS),
    ];

    public static IMachineKind For(GuestOS os) => All.First(kind => kind.Os == os);
}

/// <summary>macOS and iOS: Apple's own systems run only on a Mac, so here they can be named but not made.</summary>
public sealed class AppleKind(GuestOS os) : IMachineKind
{
    public GuestOS Os => os;
    public string? Unavailable(HostInfo host) => os == GuestOS.IOS
        ? "An iPhone or iPad needs Apple's iOS Simulator, which runs only on a Mac. Use Sparehost for Mac for these."
        : "macOS runs only on a Mac: Apple's license allows it on Apple hardware only. Use Sparehost for Mac for these.";
    public Task CreateAsync(CreateRequest request, HostServices host, Action<string> say, CancellationToken cancel) => throw new Failure(Unavailable(host.Info)!);
    public IRunningMachine Open(Machine machine, HostServices host) => throw new Failure(Unavailable(host.Info)!);
}
