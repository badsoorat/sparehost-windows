using System.Runtime.CompilerServices;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

/// <summary>
/// Every test works in a folder of its own. While the tests run, the data folder of anything that wasn't told one is a trap: a
/// folder nobody may make. So a mistake can't reach this person's real machines and settings, and it is seen.
/// </summary>
static class Trap
{
    const string Set = "SPAREHOST_TEST_TRAP";
    public static string Folder { get; private set; } = "";
    /// <summary>The real one, and whether it was there before.</summary>
    public static (string Path, bool WasThere) Real { get; private set; }

    [ModuleInitializer]
    internal static void Lay()
    {
        // A program the tests start (FakeProgram) was given its folder by them, or has the trap already.
        if (Environment.GetEnvironmentVariable(Set) != null) return;
        Environment.SetEnvironmentVariable("SPAREHOST_HOME", null);
        var real = new Store().Root;
        Real = (real, Directory.Exists(real));
        Folder = Path.Combine(Path.GetTempPath(), $"sparehost-trap-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(Set, Folder);
        Environment.SetEnvironmentVariable("SPAREHOST_HOME", Folder);
    }
}

/// <summary>xunit runs what may not run beside others after all the rest.</summary>
[CollectionDefinition("after the others", DisableParallelization = true)]
public sealed class AfterTheOthers;

[Collection("after the others")]
public sealed class OwnFolderTests
{
    [Fact]
    public void NoTestWroteOutsideItsOwnFolder()
    {
        Assert.Equal(Trap.Folder, new Store().Root);
        var caught = Directory.Exists(Trap.Folder) ? Directory.GetFileSystemEntries(Trap.Folder, "*", SearchOption.AllDirectories) : null;
        try { Assert.True(caught == null, $"A test used the usual data folder, not its own: {string.Join(", ", caught ?? [])}"); }
        finally { if (caught != null) Files.DeleteFolder(Trap.Folder); }
        Assert.True(Trap.Real.WasThere || !Directory.Exists(Trap.Real.Path), $"A test made {Trap.Real.Path}");
    }
}

/// <summary>What is remembered about Windows is one for the whole program, so no other test may ask meanwhile.</summary>
[Collection("after the others")]
public sealed class RememberedStateTests
{
    [Fact]
    public void ACheckRemembersNothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        PcHost.Forget();
        var truth = PcHost.State;
        // As right before the person turned the feature on (or off).
        PcHost.Remember(on: truth == PcHost.Hypervisor.FeatureOff);
        if (truth is PcHost.Hypervisor.FeatureOff or PcHost.Hypervisor.NotRunning or PcHost.Hypervisor.RestartDue) Assert.NotEqual(truth, PcHost.State);
        HostCheck.Run();
        Assert.Equal(truth, PcHost.State);
    }
}
