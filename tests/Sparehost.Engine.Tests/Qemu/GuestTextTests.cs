using System.Text;
using System.Text.Json.Nodes;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

/// <summary>Whatever runs inside a machine chooses these words; a terminal must find nothing in them to obey.</summary>
public class GuestTextTests
{
    const string Nasty = "ok\u001b]0;title\u0007\u001b[2J\u009b31m\u007f\r\nnext\u202Eline";

    [Fact]
    public void ASentenceIsOnePlainLine()
    {
        Assert.Equal("ok ]0;title  [2J 31m  next line", GuestText.Sentence(Nasty));
        Assert.Equal(300, GuestText.Sentence(new string('x', 9000)).Length);
        Assert.Equal(299, GuestText.Sentence(new string('x', 299) + "\U0001F600").Length);   // no half a character
        Assert.Equal("Zoë’s 電腦", GuestText.Sentence("Zoë’s 電腦"));
    }

    [Fact]
    public void AnAnswersValuesKeepOnlyTheirLines()
    {
        var ubuntu = GuestAgent.Values(new JsonObject { ["id"] = "1", ["steps"] = "OK|one\nOK|two\u001b[1m", ["na\u001bme"] = "x", ["number"] = 3, ["long"] = new string('y', 9000) });
        Assert.Equal("OK|one\nOK|two [1m", ubuntu["steps"]);
        Assert.Equal(["id", "steps", "na me", "long"], ubuntu.Keys);
        Assert.Equal(4000, ubuntu["long"].Length);

        var windows = WindowsCompanion.Answer(Encoding.UTF8.GetBytes(new JsonObject { ["id"] = "1", ["error"] = Nasty }.ToJsonString()))!;
        Assert.DoesNotContain(windows["error"], c => char.IsControl(c) && c != '\n');

        var many = new JsonObject();
        for (var i = 0; i < 500; i++) many[$"k{i}"] = "v";
        Assert.Equal(100, GuestAgent.Values(many).Count);
    }

    [Fact]
    public void TheConsolesFailureIsPlain()
    {
        var failed = UbuntuSetup.ReadConsole("SPAREHOST-FAILED: no \u001b[31mluck\u0007 h\u00e9re" + new string('z', 500) + "\r\n").Failure!;
        Assert.StartsWith("no [31mluck hrezz", failed);
        Assert.True(failed.Length <= 200);
        Assert.All(failed, c => Assert.InRange(c, ' ', '~'));
    }
}
