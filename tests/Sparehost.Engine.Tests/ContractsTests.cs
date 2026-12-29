using System.Text.Json;
using Xunit;

namespace Sparehost.Engine.Tests;

public class ContractsTests
{
    [Fact]
    public void MachineJsonUsesTheMacAppsKeysAndLeavesOutNulls()
    {
        var machine = new Machine { Name = "u1", Cpu = 4, MemoryGiB = 4, DiskGiB = 64, Width = 1440, Height = 900, Installed = true, Os = GuestOS.Ubuntu, OsVersion = "26.04" };
        var text = JsonSerializer.Serialize(machine, EngineJson.Options);
        Assert.Contains("\"os\":\"ubuntu\"", text);
        Assert.Contains("\"memoryGiB\":4", text);
        Assert.DoesNotContain("displayName", text);
        var back = JsonSerializer.Deserialize<Machine>(text, EngineJson.Options)!;
        Assert.Equal(GuestOS.Ubuntu, back.Guest);
    }

    [Fact]
    public void AMachineFileWithNoOsIsAMac() =>
        Assert.Equal(GuestOS.MacOS, JsonSerializer.Deserialize<Machine>("{\"name\":\"default\",\"cpu\":4,\"memoryGiB\":8,\"diskGiB\":64,\"width\":1280,\"height\":800,\"network\":true,\"installed\":true}", EngineJson.Options)!.Guest);

    [Theory]
    [InlineData("vm1", true)] [InlineData("a_b-c", true)] [InlineData("-x", false)] [InlineData("", false)] [InlineData("a b", false)] [InlineData("../x", false)]
    public void NamesFollowTheMacAppsRule(string name, bool allowed)
    {
        if (allowed) Store.ValidateName(name); else Assert.Throws<Failure>(() => Store.ValidateName(name));
    }

    [Fact]
    public void DownloadLinesHaveTheShapeTheAppReads() =>
        Assert.Equal("Downloading Ubuntu: 53% (0.5 / 0.9 GB)", Say.Downloading("Ubuntu", 500_000_000, 940_000_000));
}
