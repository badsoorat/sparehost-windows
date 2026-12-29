using System.Runtime.CompilerServices;
using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Sparehost.Engine.Tests.Core;
using Xunit;

namespace Sparehost.Engine.Tests.Apple;

/// <summary>The same with real processes: tests/standins/reims-ctl, a script that answers like the tool, one for Linux and one for Windows.</summary>
public sealed class MacStandInTests
{
    static string StandIn([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "standins", "reims-ctl", OperatingSystem.IsWindows() ? "reims-ctl.cmd" : "reims-ctl"));
    /// <summary>PowerShell takes its time to start, and every command of the stand-in for Windows starts one.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 120 : 20);

    [Fact]
    public async Task FromNewToDelete()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        AppleNotice.Agree(home.Store);
        var host = home.Services() with { Info = new(false, OperatingSystem.IsLinux(), OperatingSystem.IsWindows(), 34_000_000_000, 8) };
        var kind = new MacKind(new ProcessToolRunner(), new PretendMacPc("/home/you") { Files = { StandIn() }, Variables = { [ReimsCtl.Override] = StandIn() } }, () => null) { Every = TimeSpan.FromMilliseconds(100) };
        var said = new List<string>();
        await kind.CreateAsync(new("mac", GuestOS.MacOS), host, said.Add, default);
        Assert.Contains("Downloading the macOS Tahoe 26 recovery image: 37% of 850 MB, about 2 min left", said);
        Assert.True(Directory.Exists(Path.Combine(home.Store.Directory("mac"), "reims")));

        await using (var machine = kind.Open(home.Store.Load("mac"), host))
        {
            // The machine keeps the tool's output open for as long as it is on; that must not hold Sparehost up.
            await machine.StartAsync().WaitAsync(Patience);
            Assert.Equal(RunState.Running, machine.State);
            await machine.RequestStopAsync();
            await machine.Stopped.WaitAsync(Patience);
        }
        await kind.DeleteAsync(host, "mac");
        Assert.False(Directory.Exists(Path.Combine(home.Store.Directory("mac"), "reims")));
    }
}
