using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sparehost.Engine;

/// <summary>What the updater needs from the system it runs on. A Windows Sparehost needs one of its own (stage 3).</summary>
internal interface IUpdateInstaller
{
    /// <summary>Null when this copy can update itself; else one sentence.</summary>
    string? Refusal { get; }
    /// <summary>This computer's packages in the feed: "arm64" or "amd64".</summary>
    string Architecture { get; }
    /// <summary>What a downloaded package is called.</summary>
    string FileName(string version);
    /// <summary>Throws Failure unless the file is Sparehost in this version for this computer, signed with the update key.</summary>
    Task CheckAsync(string package, string signature, string version, CancellationToken cancel);
    /// <summary>
    /// Starts installing in a process that lives on when this one ends, and returns. What it says goes into <paramref name="log"/>;
    /// its last line is "exit CODE": 0 installed, 75 not now (Sparehost is still running somewhere), else it failed.
    /// </summary>
    void Start(string package, string signature, string log);
}

/// <summary>
/// Ubuntu: the .deb goes to /usr/libexec/sparehost/install-update, a root program that polkit lets the person at this computer
/// run without a password. It trusts nothing it is given and checks everything again (packaging/install-update).
/// </summary>
internal sealed class DebInstaller(string key = DebInstaller.KeyFile, string helper = DebInstaller.Helper) : IUpdateInstaller
{
    internal const string KeyFile = "/usr/share/sparehost/update-key.pem", Helper = "/usr/libexec/sparehost/install-update";

    public string? Refusal => File.Exists(key) && File.Exists(helper) && AppContext.BaseDirectory.StartsWith("/usr/lib/sparehost", StringComparison.Ordinal)
        ? null : "This copy of Sparehost wasn't installed from its .deb package, so it can't update itself.";

    public string Architecture => RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "amd64";
    public string FileName(string version) => $"sparehost_{version}_{Architecture}.deb";

    public async Task CheckAsync(string package, string signature, string version, CancellationToken cancel)
    {
        // .NET 10 has no Ed25519 of its own, so OpenSSL does it: the same command the root program runs.
        var (code, _) = await RunAsync("openssl", ["pkeyutl", "-verify", "-pubin", "-inkey", key, "-rawin", "-in", package, "-sigfile", signature], cancel);
        if (code != 0) throw new Failure("The downloaded update isn't signed by Sparehost's maker, so it was deleted.");
        (code, var fields) = await RunAsync("dpkg-deb", ["-f", package, "Package", "Version", "Architecture"], cancel);
        string[] wanted = ["Package: sparehost", $"Version: {version}", $"Architecture: {Architecture}"];
        if (code != 0 || !fields.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet().SetEquals(wanted))
            throw new Failure($"The downloaded update isn't Sparehost {version} for this computer, so it was deleted.");
    }

    static async Task<(int Code, string Output)> RunAsync(string program, string[] arguments, CancellationToken cancel)
    {
        var info = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["LC_ALL"] = "C";
        using var process = Start(info);
        process.StandardInput.Close();
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var output = await process.StandardOutput.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel);
        return (process.ExitCode, output);
    }

    static Process Start(ProcessStartInfo info)
    {
        try { return Process.Start(info)!; }
        catch (System.ComponentModel.Win32Exception) { throw new Failure($"Sparehost can't check updates here: {info.FileName} is missing."); }
    }

    // pkexec wants the process that called it to stay (it asks polkit about that one), so the shell waits for it.
    const string Wrapper = """log=$1; shift; /usr/bin/pkexec --disable-internal-agent "$@" </dev/null >"$log" 2>&1; echo "exit $?" >>"$log" """;

    public void Start(string package, string signature, string log)
    {
        // A unit of its own under the person's systemd: it goes on when the app has ended, however the app was started.
        var info = new ProcessStartInfo("systemd-run", ["--user", "--quiet", "--collect", "--expand-environment=no", "--unit=sparehost-update",
            "--description=Installing an update of Sparehost", "--", "/bin/sh", "-c", Wrapper, "sh", log, helper, package, signature])
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Start(info);
        process.StandardInput.Close();
        var said = process.StandardError.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new Failure($"The update couldn't be started: {(said.Length > 0 ? said : $"systemd-run ended with {process.ExitCode}")}");
    }
}
