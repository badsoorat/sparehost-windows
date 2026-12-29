using System.Diagnostics;
using Sparehost.Engine;

namespace Sparehost.Cli;

public static class Program
{
    /// <summary>
    /// `sparehost ...` in a terminal. The same program, started without a window, owns machines (`__run`) and makes them
    /// (`create`), also for the app. No clipboard: a machine's owner here has no desktop to share one with.
    /// </summary>
    public static int Main(string[] args) =>
        args.Length == 0 && OpenApp() ? 0 : CommandLine.RunAsync(args).GetAwaiter().GetResult();

    /// <summary>`sparehost` alone opens the app; false when it isn't beside this program (then the help is shown).</summary>
    static bool OpenApp()
    {
        var app = Path.Combine(AppContext.BaseDirectory, "Sparehost.exe");
        if (!File.Exists(app)) return false;
        // Through the shell, so the app holds nothing of this terminal's.
        using var started = Process.Start(new ProcessStartInfo(app) { UseShellExecute = true });
        return true;
    }
}
