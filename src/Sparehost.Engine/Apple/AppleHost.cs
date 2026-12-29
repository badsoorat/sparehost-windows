using System.Diagnostics;

namespace Sparehost.Engine.Apple;

/// <summary>What this PC is and has, as far as the Apple machines ask. Tests give a pretend one.</summary>
public interface IAppleHost
{
    string? Environment(string name);
    string HomeDirectory { get; }
    bool FileExists(string path);
    bool DirectoryExists(string path);
    /// <summary>Null when it is missing or can't be read.</summary>
    string? ReadText(string path);
    /// <summary>Full paths of the folders in it; empty when it is missing.</summary>
    IReadOnlyList<string> Directories(string path);
    /// <summary>Full paths of the files in it; empty when it is missing.</summary>
    IReadOnlyList<string> Files(string path) => [];
    /// <summary>Where a link leads in the end; the path itself when it is no link.</summary>
    string ResolveLink(string path) => path;
    /// <summary>The program's full path, or null. On Windows .exe and .cmd are tried too.</summary>
    string? FindOnPath(string program);
    /// <summary>A text under HKEY_CURRENT_USER; null when missing, and on any other system.</summary>
    string? RegistryValue(string key, string name);
    long FreeBytes(string path);
    /// <summary>That process lives, and its program's name contains this text (a number is given out again later).</summary>
    bool ProcessAlive(int pid, string nameContains);
    void Kill(int pid);
    /// <summary>Linux: "7.0.0-14-generic"; else null.</summary>
    string? KernelRelease { get; }
    /// <summary>Linux: a value of /etc/os-release, such as VERSION_ID "26.04"; else null.</summary>
    string? OsRelease(string key);
}

public sealed class RealAppleHost : IAppleHost
{
    public string? Environment(string name) => System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
    public string HomeDirectory => System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
    public bool FileExists(string path) => File.Exists(path);
    public bool DirectoryExists(string path) => Directory.Exists(path);

    public string? ReadText(string path)
    {
        try
        {
            // Shared, because the tool may be writing it.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(file).ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public IReadOnlyList<string> Directories(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path).Order(StringComparer.Ordinal).ToList() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public IReadOnlyList<string> Files(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetFiles(path).Order(StringComparer.Ordinal).ToList() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public string ResolveLink(string path)
    {
        try { return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return path; }
    }

    public string? FindOnPath(string program)
    {
        string[] names = OperatingSystem.IsWindows() ? [program, program + ".exe", program + ".cmd"] : [program];
        foreach (var folder in (Environment("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var name in names)
                if (Path.IsPathRooted(folder) && Path.Combine(folder, name) is var file && IsProgram(file)) return file;
        return null;
    }

    static bool IsProgram(string file)
    {
        if (!File.Exists(file)) return false;
        if (OperatingSystem.IsWindows()) return Path.HasExtension(file);
        try { return (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public string? RegistryValue(string key, string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var found = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
            return found?.GetValue(name) as string;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    public long FreeBytes(string path) => DiskSpace.Free(path);

    public bool ProcessAlive(int pid, string nameContains)
    {
        if (pid <= 1) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Contains(nameContains, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public void Kill(int pid)
    {
        if (pid <= 1) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }   // gone already, or not ours to end
    }

    public string? KernelRelease => OperatingSystem.IsLinux() ? ReadText("/proc/sys/kernel/osrelease")?.Trim() : null;

    public string? OsRelease(string key) => OperatingSystem.IsLinux() ? OsReleaseValue(ReadText("/etc/os-release") ?? "", key) : null;

    internal static string? OsReleaseValue(string text, string key) =>
        text.Split('\n').Where(line => line.StartsWith(key + "=", StringComparison.Ordinal)).Select(line => line[(key.Length + 1)..].Trim().Trim('"', '\'')).FirstOrDefault();
}
