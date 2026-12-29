using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Sparehost.Engine;

/// <summary>
/// Small files two processes read and write at the same moment. Linux lets anybody read, replace or delete a file another one
/// has open. Windows refuses unless each of them agreed, and virus scanners open new files for a moment too: so here files are
/// opened in the most agreeable way, and a refusal is tried again for a while before it counts. On Linux these are the plain calls.
/// </summary>
internal static partial class Files
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>The whole file, also while another process replaces it.</summary>
    public static byte[] Read(string path) => OperatingSystem.IsWindows() ? Again(() => ReadNow(path)) : File.ReadAllBytes(path);

    /// <summary>The same with one try, for who comes back soon anyway.</summary>
    public static byte[] ReadNow(string path)
    {
        if (!OperatingSystem.IsWindows()) return File.ReadAllBytes(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var all = new MemoryStream();
        file.CopyTo(all);
        return all.ToArray();
    }

    /// <summary>Puts a finished file in another one's place, in one step.</summary>
    public static void Put(string part, string file)
    {
        if (!OperatingSystem.IsWindows()) File.Move(part, file, overwrite: true);
        else Again(() => { File.Move(part, file, overwrite: true); return true; });
    }

    public static void Delete(string path)
    {
        if (!OperatingSystem.IsWindows()) File.Delete(path);
        else Again(() => { File.Delete(path); return true; });
    }

    /// <summary>
    /// Every file in a folder and below, ready to be deleted, the largest first: that is the disk, the one a program may still
    /// use, so when it can't go nothing else has gone yet. Folders that are links aren't followed.
    /// </summary>
    public static IReadOnlyList<string> ToDelete(string folder)
    {
        var found = new List<(string Path, long Length)>();
        var folders = new Queue<DirectoryInfo>([new(folder)]);
        while (folders.TryDequeue(out var next))
        {
            Loosen(next);
            foreach (var inside in next.EnumerateFileSystemInfos())
            {
                var link = inside.Attributes.HasFlag(FileAttributes.ReparsePoint);
                if (inside is FileInfo file) { found.Add((file.FullName, link ? 0 : file.Length)); if (!link) Loosen(file); }
                else if (!link) folders.Enqueue((DirectoryInfo)inside);
            }
        }
        return found.OrderByDescending(file => file.Length).Select(file => file.Path).ToList();
    }

    /// <summary>Takes a mark away that keeps something from being deleted: "read-only" on Windows; on Linux a folder its owner can't write to.</summary>
    static void Loosen(FileSystemInfo one)
    {
        const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (OperatingSystem.IsWindows()) { if (one.Attributes.HasFlag(FileAttributes.ReadOnly)) one.Attributes &= ~FileAttributes.ReadOnly; }
        else if (one is DirectoryInfo && (one.UnixFileMode & mine) != mine) one.UnixFileMode |= mine;
    }

    public static void DeleteFolder(string folder)
    {
        if (!OperatingSystem.IsWindows()) Directory.Delete(folder, recursive: true);
        else Again(() => { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); return true; });
    }

    [SupportedOSPlatform("windows")]
    static T Again<T>(Func<T> work)
    {
        for (var until = Environment.TickCount64 + (long)Patience.TotalMilliseconds; ; Thread.Sleep(15))
            try { return work(); }
            catch (Exception e) when (e is IOException and not (FileNotFoundException or DirectoryNotFoundException) or UnauthorizedAccessException && Environment.TickCount64 < until) { }
    }

    // MARK: Windows' own

    /// <summary>A new folder that only this person, the computer's administrators and Windows itself can open.</summary>
    [SupportedOSPlatform("windows")]
    public static void MakePrivateFolder(string folder)
    {
        if (Directory.Exists(folder)) return;
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var me = WindowsIdentity.GetCurrent();
        foreach (var who in new[] { me.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            rules.AddAccessRule(new(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).Create(rules);
    }

    /// <summary>Whether somebody besides this person, the administrators and Windows itself has rights in a folder. False when it isn't there.</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsOpenToOthers(string folder)
    {
        try
        {
            using var me = WindowsIdentity.GetCurrent();
            // Its maker (S-1-3), this sign-in (S-1-5-5) and store apps' own numbers (S-1-15) are nobody else.
            bool Known(string who) => who == me.User!.Value || who is "S-1-5-18" or "S-1-5-32-544"
                || who.StartsWith("S-1-3-", StringComparison.Ordinal) || who.StartsWith("S-1-5-5-", StringComparison.Ordinal) || who.StartsWith("S-1-15-", StringComparison.Ordinal);
            return new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow && !Known(rule.IdentityReference.Value));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// A log several processes add to: every write goes to its end, whoever wrote last. <paramref name="inherited"/>: a program
    /// started with it can write to it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SafeFileHandle OpenToAppend(string path, bool inherited = false) => Open(path, 0x4 | 0x80 | 0x100000 /* append, read attributes, synchronize */, 4 /* open, or make it */, inherited);

    /// <summary>Windows' nothing: reads as empty, and takes what is written to it.</summary>
    [SupportedOSPlatform("windows")]
    public static SafeFileHandle OpenNothing() => Open("NUL", 0x80000000 | 0x40000000, 3, inherited: true);

    static unsafe SafeFileHandle Open(string path, uint access, uint how, bool inherited)
    {
        var security = new SecurityAttributes { Length = sizeof(SecurityAttributes), Inherit = inherited ? 1 : 0 };
        var file = CreateFileW(path, access, 7 /* others may read, write and delete it */, &security, how, 0x80, 0);
        if (!file.IsInvalid) return file;
        var error = new Win32Exception();
        file.Dispose();
        throw new IOException($"{error.Message} ({path})");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes { public int Length; public nint Descriptor; public int Inherit; }

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial SafeFileHandle CreateFileW(string path, uint access, uint share, SecurityAttributes* security, uint how, uint flags, nint template);
}
