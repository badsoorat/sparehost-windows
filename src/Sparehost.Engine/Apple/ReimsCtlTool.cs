namespace Sparehost.Engine.Apple;

/// <summary>How long its commands may take. The tool itself waits up to 30 seconds for another of its commands, 70 for a start and 90 for a shutdown.</summary>
internal sealed record ReimsCtlTimes
{
    /// <summary>For a question or a setting.</summary>
    public TimeSpan Short { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>For a start, a stop, a bigger disk, a deletion.</summary>
    public TimeSpan Long { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Making a machine downloads from Apple, so it may take any time, but not say nothing for this long.</summary>
    public TimeSpan Silent { get; init; } = TimeSpan.FromMinutes(45);
}

/// <summary>The copy of reims-ctl on this PC, with Sparehost's own list of machines. Runs its commands; ReimsCtl knows their words.</summary>
internal sealed class ReimsCtlTool(IToolRunner runner, string program, string root, ReimsCtlTimes? times = null)
{
    readonly IReadOnlyDictionary<string, string?> environment = ReimsCtl.Environment(root);

    public string Program => program;

    readonly ReimsCtlTimes times = times ?? new();

    /// <summary>One command, with the time limit for its kind. Throws Failure when it can't be started or takes too long. The tool writes UTF-8 (Rust's own).</summary>
    public Task<ToolResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancel = default, Action<string>? line = null)
    {
        var making = arguments[0] == "create";
        var limit = making ? times.Silent : arguments[0] is "--version" or "doctor" or "list" or "set" ? times.Short : times.Long;
        return runner.RunAsync(new(program, arguments) { Environment = environment, IsUtf8 = true }, ReimsCtl.Name, limit, cancel, line, untilSilent: making);
    }

    /// <summary>"2026-12-28.5b25cbd"; null when it doesn't say one.</summary>
    public async Task<string?> VersionAsync(CancellationToken cancel) => ReimsCtl.Version((await RunAsync(ReimsCtl.AskVersion, cancel)).Output);

    /// <summary>Null when it gave no list this time (it may be busy).</summary>
    public async Task<IReadOnlyList<ReimsCtlEntry>?> ListAsync(CancellationToken cancel = default)
    {
        var result = await RunAsync(ReimsCtl.List, cancel);
        return result.ExitCode == 0 ? ReimsCtl.ParseList(string.Join('\n', result.Output)) : null;
    }

    /// <summary>This machine in its list, or null when it isn't there. Throws Failure when there is no list.</summary>
    public async Task<ReimsCtlEntry?> EntryAsync(string vm, CancellationToken cancel = default) =>
        (await ListAsync(cancel) ?? throw new Failure($"{ReimsCtl.Name} didn't say which machines it has. Try again.")).FirstOrDefault(one => one.Name == vm);

    /// <summary>False when it can't be started, doesn't answer in time, or twice gives no list.</summary>
    public async Task<bool> AnswersAsync(CancellationToken cancel = default)
    {
        try { return await ListAsync(cancel) is not null || await ListAsync(cancel) is not null; }
        catch (Failure) { return false; }
    }

    /// <summary>Turns the machine off and deletes it with its folder. Looks afterwards, because "deleted nothing" ends with 0 too.</summary>
    public async Task RemoveAsync(string vm, CancellationToken cancel = default)
    {
        if (await EntryAsync(vm, cancel) is null) return;
        await RunAsync(ReimsCtl.Stop(vm, force: true), cancel);
        var said = await RunAsync(ReimsCtl.Delete(vm), cancel);
        if (await EntryAsync(vm, cancel) is not null) throw new Failure($"{ReimsCtl.Name} couldn't delete it: {ReimsCtl.LastWords(said)}");
    }
}
