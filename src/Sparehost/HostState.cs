using System.ComponentModel;
using System.Diagnostics;
using Sparehost.Engine;

namespace Sparehost;

/// <summary>
/// What the engine found missing on this computer, kept for the screens. A fix runs only when the person pressed its button;
/// Windows itself asks for an administrator when one is needed.
/// </summary>
public sealed class HostState(Func<IReadOnlyList<HostFinding>> look, Func<HostFix, Task<bool>> run)
{
    /// <summary>Only what isn't right.</summary>
    public IReadOnlyList<HostFinding> Trouble { get; private set; } = [];
    /// <summary>What keeps this computer from running any machine, whatever else is missing.</summary>
    public HostFinding? Blocker => Trouble.FirstOrDefault(Blocks);
    internal static bool Blocks(HostFinding finding) => finding.Id is "windows" or "virtualization";
    /// <summary>A fix is running now: its finding's Id.</summary>
    public string? Fixing { get; private set; }
    /// <summary>A fix went in that works only after the computer has restarted.</summary>
    public bool RestartNeeded { get; private set; }
    /// <summary>Raised on the window's thread.</summary>
    public event Action? Changed;
    bool looking;

    /// <summary>
    /// One thing at a time: a program to install means nothing on a computer that can't run machines at all. That Google has no
    /// phones for this processor is no fault to put right; New virtual machine says it where it matters.
    /// </summary>
    static List<HostFinding> ToSay(IReadOnlyList<HostFinding> all)
    {
        var wrong = all.Where(finding => !finding.Ok && (finding.Id != "android" || finding.Fix is not null)).ToList();
        return wrong.FirstOrDefault(Blocks) is { } first ? [first] : wrong;
    }

    /// <summary>Looks again, off the window's thread.</summary>
    public async Task CheckAsync()
    {
        if (looking) return;
        looking = true;
        try
        {
            var found = await Task.Run(() => ToSay(look()));
            if (found.SequenceEqual(Trouble)) return;
            Trouble = found;
            Changed?.Invoke();
        }
        catch (Exception error) { App.Log(error); }
        finally { looking = false; }
    }

    /// <summary>Runs a finding's fix and looks again. Throws Failure with words for the person.</summary>
    public async Task FixAsync(HostFinding finding)
    {
        if (finding.Fix is not { } fix || Fixing is not null) return;
        Fixing = finding.Id;
        Changed?.Invoke();
        try { if (await run(fix) && fix.NeedsRestart) RestartNeeded = true; }
        finally
        {
            Fixing = null;
            await CheckAsync();
            Changed?.Invoke();
        }
    }

    /// <summary>True when it was done; false when the person said no to Windows' question, or a page opened where they do it.</summary>
    public static async Task<bool> RunFix(HostFix fix)
    {
        var info = new ProcessStartInfo(fix.Program, fix.Arguments) { UseShellExecute = true };
        if (fix.NeedsAdmin) info.Verb = "runas";
        try
        {
            using var process = Process.Start(info);
            if (process is null || fix.Program.Contains("://") || fix.Program.StartsWith("ms-", StringComparison.Ordinal)) return false;
            await process.WaitForExitAsync();
            // 3010: done, and it needs a restart, as Windows' own installers say it.
            return process.ExitCode is 0 or 3010 ? true : throw new Failure($"That didn't work: {Path.GetFileName(fix.Program)} ended with {process.ExitCode}.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return false; }   // "No" in Windows' question
        catch (Win32Exception error) { throw new Failure($"{Path.GetFileName(fix.Program)} couldn't be started: {error.Message}"); }
    }
}
