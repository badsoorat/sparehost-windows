using Microsoft.UI.Xaml;
using Sparehost.Demo;
using Sparehost.Engine;

namespace Sparehost;

/// <summary>The running app: one process and one window for a data folder. Starting Sparehost again brings that window to the front.</summary>
public partial class App : Application
{
    AppServices? services;
    AppControl? control;
    MainWindow? window;

    public App()
    {
        // For pictures: the app in dark or light whatever Windows is set to.
        switch (Environment.GetEnvironmentVariable("SPAREHOST_THEME"))
        {
            case "dark": RequestedTheme = ApplicationTheme.Dark; break;
            case "light": RequestedTheme = ApplicationTheme.Light; break;
        }
        InitializeComponent();
        // One broken handler must not take running machines down with it.
        UnhandledException += (_, e) => { Log(e.Exception); e.Handled = true; };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Ui.Begin();
        try
        {
            if (!Connect()) { Exit(); return; }
            window = new MainWindow(services!);
            window.Closed += (_, _) => Quit();
            window.Activate();
            if (control is not null) UpdateService.CheckIfDue();
        }
        catch (Exception e)
        {
            // Without a window nothing could be seen or closed.
            Log(e);
            Quit();
            Environment.Exit(1);
        }
    }

    /// <summary>The engine. False when another copy of the app has this data folder: that one was asked to come forward.</summary>
    bool Connect()
    {
        if (DemoOptions.Wanted is { } demo) { services = AppServices.ForDemo(demo); return true; }
        var store = new Store();
        if (AppControl.IsRunning(store) && BringForward(store)) return false;
        services = AppServices.ForThisComputer(store);
        control = AppControl.Claim(store, services.Library, name => Ui.Post(() => Come(name)), Updates);
        if (control is not null) return true;
        BringForward(store);
        services.Dispose();
        return false;
    }

    /// <summary>What `sparehost updates` says while the app runs; with --check it looks first.</summary>
    static async Task<AppUpdates> Updates(bool check)
    {
        if (check) await UpdateService.CheckNowAsync();
        using var settings = new Sparehost.Engine.AppSettings(new Store());
        var (ready, found) = (UpdateService.ReadyVersion, settings.UpdateFound);
        var stage = ready is not null ? UpdateStage.Ready : found is not null ? UpdateStage.Available : settings.LastCheck is null ? UpdateStage.NotChecked : UpdateStage.UpToDate;
        return new AppUpdates(stage, UpdateService.Status, ready ?? found);
    }

    /// <summary>False when nobody answered: the other copy may have just quit.</summary>
    static bool BringForward(Store store)
    {
        WinSession.LetOthersComeForward();
        // On another thread: awaits come back to this one, and this one waits.
        try { Task.Run(() => AppControl.ActivateAsync(store)).GetAwaiter().GetResult(); return true; }
        catch (Exception e) when (e is Failure or IOException or UnauthorizedAccessException) { return AppControl.IsRunning(store); }
    }

    /// <summary>Another start of Sparehost, or `sparehost start NAME`, asked for the window, or for a machine's tab.</summary>
    void Come(string? machine)
    {
        window?.ComeForward();
        if (machine is not null) window?.Open(machine);
    }

    /// <summary>The window is gone and nothing is on any more.</summary>
    void Quit()
    {
        var ours = control;
        control = null;
        try { if (ours is not null) Task.Run(async () => await ours.DisposeAsync()).Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException e) { Log(e); }
        services?.Dispose();
        // Only the copy that owned the window installs; a waiting update goes in now that everything is closed.
        if (ours is not null) UpdateService.ApplyAtQuit();
    }

    static readonly HashSet<string> logged = [];
    /// <summary>For what can fail many times a second: only the first of its kind is written down.</summary>
    internal static void LogOnce(string where, Exception e)
    {
        lock (logged) if (!logged.Add($"{where} {e.GetType()}")) return;
        Log(e);
    }

    /// <summary>Errors go to crash.txt in the data folder, so they can be read without a debugger.</summary>
    internal static void Log(Exception e)
    {
        try
        {
            var folder = (DemoOptions.Wanted is null ? new Store() : DemoOptions.Store).Root;
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "crash.txt"), $"{DateTime.Now:s} {e}\n\n");
        }
        catch (Exception) { }   // nowhere left to say it
    }
}
