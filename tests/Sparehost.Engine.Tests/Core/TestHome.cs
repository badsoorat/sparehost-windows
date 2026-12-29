using System.Text.Json.Nodes;
using Sparehost.Engine;
using Xunit;

namespace Sparehost.Engine.Tests.Core;

/// <summary>A home of its own for one test, and `sparehost ...` in it with fake machines. Whatever it left on is turned off at the end.</summary>
sealed class TestHome : IDisposable
{
    public Store Store { get; } = new(Path.Combine(Path.GetTempPath(), $"sparehost-test-{Guid.NewGuid():N}"));
    public HostServices Services(IHostClipboard? clipboard = null) => new(Store, new MachineSwitches(Store), clipboard ?? new NoClipboard());
    public static IMachineKind Kind(GuestOS os) => new FakeKind(os);
    public TestHome() => Store.Prepare();

    public async Task<(int Code, string Out, string Error)> RunAsync(params string[] words)
    {
        var (output, error) = (new StringWriter { NewLine = "\n" }, new StringWriter { NewLine = "\n" });
        var code = await CommandLine.RunAsync(words, null, new(Kind, FakeProgram.Command, output, error, Store.Root));
        return (code, output.ToString().TrimEnd(), error.ToString().TrimEnd());
    }

    /// <summary>The JSON a command printed; the test fails with its error if it had one.</summary>
    public async Task<JsonNode> JsonAsync(params string[] words)
    {
        var (code, output, error) = await RunAsync(words);
        Assert.True(code == 0, $"sparehost {string.Join(' ', words)}: {code} {error}");
        return JsonNode.Parse(output)!;
    }

    public async Task<string> RefusedAsync(params string[] words)
    {
        var (code, output, error) = await RunAsync(words);
        Assert.Equal(1, code);
        Assert.Equal("", output);
        var last = error.Split('\n')[^1];
        Assert.StartsWith("sparehost: ", last);
        return last["sparehost: ".Length..];
    }

    public Machine Add(string name, GuestOS os = GuestOS.Ubuntu, Action<Machine>? change = null)
    {
        var machine = new Machine { Name = name, Os = os, OsVersion = "26.04", Cpu = 2, MemoryGiB = 4, DiskGiB = 64, Width = 1000, Height = 600, Installed = true, Network = true };
        change?.Invoke(machine);
        Store.Save(machine);
        return machine;
    }

    public string[] Calls(string name) => Path.Combine(Store.Directory(name), "fake-calls.txt") is var file && File.Exists(file) ? System.Text.Encoding.UTF8.GetString(Files.Read(file)).Split('\n')[..^1] : [];

    public static async Task Until(Func<bool> done, string what, int seconds = 15)
    {
        for (var i = 0; i < seconds * 20; i++) { if (done()) return; await Task.Delay(50); }
        Assert.Fail($"Not in {seconds} seconds: {what}");
    }

    public void Dispose()
    {
        foreach (var machine in Store.All().Where(machine => Store.IsRunning(machine.Name))) RunAsync("stop", machine.Name, "--force").Wait();
        // A setup a failed test left behind would go on for ever, and `dotnet test` waits for what it started.
        foreach (var file in Directory.GetFiles(Store.Root, "setup-*.lock").Where(FileLock.IsHeld))
            if (SetupJob.Find(Store, Path.GetFileNameWithoutExtension(file)["setup-".Length..]) is { } left) { left.Cancel(); for (var i = 0; i < 100 && FileLock.IsHeld(file); i++) Thread.Sleep(100); }
        try { Files.DeleteFolder(Store.Root); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
