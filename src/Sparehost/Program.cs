using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Sparehost.Engine;
using Velopack;

namespace Sparehost;

public static class Program
{
    /// <summary>
    /// No arguments: the app. Anything else is the command line, as in Sparehost for Ubuntu, so Sparehost.exe answers too when its
    /// output is read by a program. In a terminal it is sparehost.com, beside this file, that answers to "sparehost".
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // Must come first: the installer starts this program to run the two hooks, and then it ends here.
        // A downloaded update is installed when Sparehost quits (UpdateService), never when it starts.
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => CommandFolder.Add())
            .OnBeforeUninstallFastCallback(_ => CommandFolder.Remove())
            .Run();
        // No clipboard, as in the Ubuntu app: a machine's owner (`__run`) has no window.
        if (args.Length > 0) return CommandLine.RunAsync(args).GetAwaiter().GetResult();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
        return 0;
    }
}

/// <summary>
/// Puts the folder with sparehost.com on this person's own PATH, and takes it off again. The rest of PATH stays as it is, letter
/// for letter: names in it such as %USERPROFILE% are not filled in, and its kind of registry value is kept. A PATH that can't be
/// read as text is left alone.
/// </summary>
internal static partial class CommandFolder
{
    // ...\Sparehost.App\current. An update replaces what is in it; the folder's name stays the same.
    static string Folder => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static void Add() => Change(path => With(path, Folder));
    public static void Remove() => Change(path => Without(path, Folder));

    internal static string With(string path, string folder)
    {
        path = Without(path, folder);
        return path.Length == 0 ? folder : path.EndsWith(';') ? $"{path}{folder};" : $"{path};{folder}";
    }

    internal static string Without(string path, string folder) =>
        string.Join(';', path.Split(';').Where(part => !string.Equals(Path.TrimEndingDirectorySeparator(part.Trim()), folder, StringComparison.OrdinalIgnoreCase)));

    static void Change(Func<string, string> change)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey("Environment");
            if (!Change(key, change)) return;
            // Tells Explorer, so a terminal opened from now on has it. A window that doesn't answer is not waited for.
            SendMessageTimeout(0xFFFF, 0x1A, 0, "Environment", 2, 2000, out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }   // Sparehost works without it
    }

    /// <summary>True if PATH was changed.</summary>
    internal static bool Change(RegistryKey key, Func<string, string> change)
    {
        var kind = RegistryValueKind.ExpandString;   // for someone who has no PATH of their own yet
        var before = "";
        if (key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase))
        {
            kind = key.GetValueKind("Path");
            if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)) return false;
            if (key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string text) return false;
            before = text;
        }
        var after = change(before);
        if (after == before) return false;
        if (after.Length == 0) key.DeleteValue("Path");
        else key.SetValue("Path", after, kind);
        return true;
    }

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeout(nint window, uint message, nint first, string second, uint flags, uint milliseconds, out nint answer);
}
