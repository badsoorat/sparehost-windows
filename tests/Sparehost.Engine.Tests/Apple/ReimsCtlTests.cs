using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Xunit;

namespace Sparehost.Engine.Tests.Apple;

/// <summary>The tool's words, both ways: what Sparehost tells it and how its answers are read.</summary>
public sealed class ReimsCtlTests
{
    [Theory]
    [InlineData("reims-ctl 2026-12-28.5b25cbd (5b25cbd3506452db2c25e554fe6e84d7135b5726)", true)]
    [InlineData("reims-ctl 2027-02-01.0a1b2c3 (unknown)", true)]        // newer goes on
    [InlineData("reims-ctl 2026-12-28.fffffff (x-dirty)", true)]        // the same day's other build
    [InlineData("reims-ctl 2026-12-14.26fbaaa (x)", false)]
    [InlineData("reims-ctl 1.4.0", false)]
    [InlineData("some other program 2027-02-01.0a1b2c3", false)]
    public void AnOlderOrUnreadableVersionIsRefused(string line, bool goesOn)
    {
        var problem = ReimsCtl.VersionProblem(ReimsCtl.Version(["", line]));
        Assert.Equal(goesOn, problem is null);
        if (!goesOn) Assert.EndsWith("Sparehost was written for 2026-12-28.5b25cbd.", problem);
    }

    [Fact]
    public void TheRefusalNamesTheVersionThatWasFound()
    {
        Assert.Contains("(2026-12-14.26fbaaa)", ReimsCtl.VersionProblem("2026-12-14.26fbaaa"));
        Assert.Contains("(unknown)", ReimsCtl.VersionProblem(null));
    }

    [Fact]
    public void ItIsFoundWhereItsInstallerPutsItOnBothSystems()
    {
        Assert.Equal(@"C:\Users\you\reims-ctl\bin\reims-ctl.exe", ReimsCtl.Find(new PretendMacPc(@"C:\Users\you") { Files = { @"C:\Users\you\reims-ctl\bin\reims-ctl.exe" } }, windows: true));
        Assert.Equal("/home/you/reims-ctl/bin/reims-ctl", ReimsCtl.Find(new PretendMacPc("/home/you") { Files = { "/home/you/.local/bin/reims-ctl", "/home/you/reims-ctl/bin/reims-ctl" } }, windows: false));
        Assert.Equal("/home/you/.local/bin/reims-ctl", ReimsCtl.Find(new PretendMacPc("/home/you") { Files = { "/home/you/.local/bin/reims-ctl" } }, windows: false));
        Assert.Equal("/opt/bin/reims-ctl", ReimsCtl.Find(new PretendMacPc("/home/you") { OnPath = { ["reims-ctl"] = "/opt/bin/reims-ctl" } }, windows: false));
        Assert.Null(ReimsCtl.Find(new PretendMacPc("/home/you"), windows: false));
    }

    [Fact]
    public void APathThePersonSetIsTheOnlyOneUsed()
    {
        var pc = new PretendMacPc("/home/you") { Files = { "/home/you/reims-ctl/bin/reims-ctl", "/opt/mine" }, Variables = { [ReimsCtl.Override] = "/opt/mine" } };
        Assert.Equal("/opt/mine", ReimsCtl.Find(pc, windows: false));
        pc.Files.Remove("/opt/mine");
        Assert.Null(ReimsCtl.Find(pc, windows: false));
    }

    [Fact]
    public void TheCreateLineIsTheAgreedOne()
    {
        Assert.Equal("create sparehost-mac --dir /m/reims --macos sequoia --cpus 4 --memory 8G --disk-size 128G",
            string.Join(' ', ReimsCtl.Create("sparehost-mac", "/m/reims", ReimsCtl.Release("15"), 4, 8, 128, plainGraphics: false)));
        Assert.EndsWith(" --disk-size 128G --graphics vmware-svga",
            string.Join(' ', ReimsCtl.Create("sparehost-mac", "/m/reims", ReimsCtl.Release(null), 4, 8, 128, plainGraphics: true)));
        // A folder with a space stays one argument.
        Assert.Contains(@"C:\Users\you\my tools\reims", ReimsCtl.Create("x", @"C:\Users\you\my tools\reims", ReimsCtl.Release(null), 2, 4, 64, false));
    }

    [Theory]
    [InlineData(null, "tahoe")]
    [InlineData("26", "tahoe")]
    [InlineData("Sonoma", "sonoma")]
    [InlineData("macOS 15", "sequoia")]
    [InlineData("macOS Sequoia 15", "sequoia")]
    public void AReleaseGoesByNameOrNumber(string? asked, string word) => Assert.Equal(word, ReimsCtl.Release(asked).Word);

    [Fact]
    public void AnUnknownReleaseIsRefusedWithTheOnesThereAre() =>
        Assert.Equal("No such macOS: 13. Versions: tahoe (26), sequoia (15), sonoma (14).", Assert.Throws<Failure>(() => ReimsCtl.Release("13")).Message);

    [Fact]
    public void ItsListIsReadWithEveryStateWord()
    {
        var words = new[] { "running", "paused", "suspending", "suspended", "stopped", "broken", "missing", "dreaming" };
        var list = ReimsCtl.ParseList("[" + string.Join(",", words.Select(word => $$"""{ "state": "{{word}}", "name": "{{word}}", "dir": "/m", "pid": null }""")) + "]")!;
        Assert.Equal(["running", "paused", "suspending"], list.Where(one => one.IsOn).Select(one => one.Name));
        Assert.Equal(["suspended", "stopped"], list.Where(one => one.IsOff).Select(one => one.Name));
        Assert.Equal(["broken", "missing"], list.Where(one => ReimsCtl.EntryProblem(one) is not null).Select(one => one.Name));
        Assert.NotNull(ReimsCtl.EntryProblem(null));

        var one = Assert.Single(ReimsCtl.ParseList("""[{"name":"a","dir":"/m/reims","state":"stopped","pid":4242,"why":"QEMU ended","headless":true,"new":[1]}]""")!);
        Assert.Equal(("/m/reims", 4242, "QEMU ended"), (one.Directory, one.Process, one.Why));
    }

    [Theory]
    [InlineData("")]
    [InlineData("updating the list")]
    [InlineData("{}")]
    [InlineData("[1]")]
    [InlineData("""[{"dir":"/m"}]""")]
    public void AnAnswerThatIsNoListIsNotTakenForAnEmptyOne(string text) => Assert.Null(ReimsCtl.ParseList(text));

    [Fact]
    public void ADownloadLineMovesTheAppsBar()
    {
        var progress = new SetupProgress(new CreateRequest("mac", GuestOS.MacOS) { Version = "26" });
        Assert.True(progress.Read(ReimsCtl.Progress("vm", "vm: downloading the macOS Tahoe 26 recovery image: 37% of 850 MB, about 2 min left")!));
        Assert.Equal((37d, "Downloading the macOS Tahoe 26 recovery image", "37% of 850 MB, about 2 min left"), (progress.State.Percent, progress.State.Status, progress.State.Amount));
        // The next step has a bar of its own.
        progress.Read(ReimsCtl.Progress("vm", "vm: making the startup disk")!);
        Assert.Equal((null, "Making the startup disk"), (progress.State.Percent, progress.State.Status));
    }

    [Theory]
    [InlineData("vm: making the startup disk", "Making the startup disk")]
    [InlineData("vm: downloading x: 120 MB", "Downloading x: 120 MB")]
    [InlineData("warning: this Linux is old", "Warning: this Linux is old")]
    [InlineData("vm: done", null)]
    [InlineData("created vm in /m", null)]
    [InlineData("other: making", null)]
    [InlineData("vm: ", null)]
    [InlineData("", null)]
    public void OtherLinesAreSaidWithoutTheMachinesName(string line, string? said) => Assert.Equal(said, ReimsCtl.Progress("vm", line));

    [Fact]
    public void OnlyTheDoctorsFailuresAreShown() => Assert.Equal(["kernel: 7.0 is older than 7.2", "vulkan: none"],
        ReimsCtl.DoctorProblems(["ok   host: Ubuntu", "FAIL kernel: 7.0 is older than 7.2", "     Ubuntu has one from 26.10 on", "FAIL vulkan: none", "FAILED"]));

    [Fact]
    public void TheToolsLastWordsAreItsErrors()
    {
        Assert.Equal("reims-ctl: x is busy", ReimsCtl.LastWords(new(1, ["x: something"], ["", "reims-ctl: x is busy", ""])));
        Assert.Equal("nothing to do", ReimsCtl.LastWords(new(1, ["nothing to do"], [])));
        Assert.Equal("reims-ctl ended with code 7 and said nothing.", ReimsCtl.LastWords(new(7, [], [])));
    }

    [Theory]
    [InlineData(0, ReimsCtlStop.ShutDown)]
    [InlineData(3, ReimsCtlStop.PoweredOff)]
    [InlineData(1, ReimsCtlStop.Failed)]
    [InlineData(2, ReimsCtlStop.Failed)]
    public void HowAStopEnded(int code, ReimsCtlStop outcome) => Assert.Equal(outcome, ReimsCtl.StopOutcome(code));
}
