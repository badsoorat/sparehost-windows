namespace Sparehost.Engine;

/// <summary>
/// A lock two processes agree on: whoever has the file open "for itself" holds it, and it is released when that process
/// ends, however it ends. On Linux .NET does this with flock, on Windows with the file's own sharing rules, so the same
/// code works on both.
/// </summary>
public sealed class FileLock : IDisposable
{
    readonly FileStream file;
    FileLock(FileStream file) => this.file = file;

    /// <summary>The lock, or null if someone holds it now.</summary>
    public static FileLock? Attempt(string path)
    {
        // A moment's IsHeld by another process looks like a holder, so a few tries are made before believing it.
        for (var attempt = 0; ; attempt++)
        {
            if (new FileInfo(path).LinkTarget is not null) throw new Failure($"Cannot open lock: {path}");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                else options.Share = FileShare.Delete;   // still nobody else can open it, but its holder can delete it with its folder, as on Linux
                return new FileLock(new FileStream(path, options));
            }
            catch (DirectoryNotFoundException) { throw new Failure($"Cannot open lock: {path}"); }
            catch (UnauthorizedAccessException) { throw new Failure($"Cannot open lock: {path}"); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(10); }
            catch (IOException) { return null; }
        }
    }

    /// <summary>The lock; throws Failure if another Sparehost holds it.</summary>
    public static FileLock Take(string path) => Attempt(path)
        ?? throw new Failure($"Another Sparehost operation is already using {Path.GetFileName(path)}. Wait for it to finish, then retry.");

    /// <summary>True while someone holds the lock. A missing lock file is not held.</summary>
    public static bool IsHeld(string path)
    {
        try
        {
            // Shared, so two processes asking at the same time don't take each other for the holder.
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.Read);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return true; }
    }

    public void Dispose() => file.Dispose();
}

public sealed partial class Store
{
    /// <summary>Held by the process that runs this machine, while it is on.</summary>
    public string RuntimeLock(string name) => Path.Combine(Directory(name), "runtime.lock");
    /// <summary>Held by `sparehost create NAME` while it works.</summary>
    public string SetupLock(string name) { ValidateName(name); return Path.Combine(Root, $"setup-{name}.lock"); }
    /// <summary>That setup's progress lines, so an app that was closed and opened again can go on showing them.</summary>
    public string SetupLog(string name) { ValidateName(name); return Path.Combine(Root, $"setup-{name}.log"); }

    public bool IsRunning(string name) => FileLock.IsHeld(RuntimeLock(name));
    public bool IsSettingUp(string name) => FileLock.IsHeld(SetupLock(name));

    /// <summary>Makes the root and its folders, for this person only.</summary>
    public void Prepare() { Private(Root); Private(MachinesFolder); Private(CacheFolder); }

    /// <summary>A folder only this person can open.</summary>
    internal static void Private(string folder)
    {
        if (OperatingSystem.IsWindows()) Files.MakePrivateFolder(folder);
        else System.IO.Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
