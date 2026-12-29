using System.Text;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// The answers that let Windows install itself with no questions, on a small disk: Windows Setup reads autounattend.xml and runs
/// install.cmd, which prepares the disk and copies Windows itself; Windows' first start reads unattend.xml and runs ready.cmd.
/// The scripts leave their notes on that disk, and Sparehost reads them there. The Mac app's files, for Arm and for x64.
/// </summary>
/// <param name="Arm64">Which processor the disc is for: the answers name it.</param>
/// <param name="ImageIndex">The edition's number on the disc (WindowsImage).</param>
/// <param name="HasChip">The machine has a security chip and Secure Boot; without them Windows Setup is told not to ask.</param>
/// <param name="Account">The account made inside: an administrator with no password, which signs in by itself.</param>
public sealed record WindowsSetup(bool Arm64, int ImageIndex, string Language, string Account, string ComputerName, string TimeZone, bool HasChip = true)
{
    public const string DiskLabel = "SPAREHOST";
    const string Copied = "SPAREHOST-COPIED", Ready = "SPAREHOST-READY", Failed = "SPAREHOST-FAILED";
    /// <summary>Microsoft's public key for choosing Windows 11 Pro at setup. It doesn't activate anything: the person's own licence does.</summary>
    const string ProKey = "VK7JG-NPHTM-C97JM-9MPGT-3V66T";

    /// <summary>Every file of the answer disk. <paramref name="drivers"/>: "NetKVM/netkvm.inf" and the rest (WindowsDrivers).</summary>
    public IReadOnlyList<FatFile> Files(IEnumerable<FatFile> drivers) =>
    [
        Text("autounattend.xml", SetupAnswers), Text("sparehost/install.cmd", InstallScript), Text("sparehost/diskpart.txt", Diskpart),
        Text("sparehost/unattend.xml", FirstStartAnswers), Text("sparehost/ready.cmd", ReadyScript),
        .. drivers.Select(file => file with { Path = "drivers/" + file.Path }),
        .. WindowsCompanionDisk.Files,
    ];

    /// <summary>Windows' own tools want Windows' line ends.</summary>
    internal static FatFile Text(string path, string content) => new(path, Encoding.UTF8.GetBytes(content.ReplaceLineEndings("\r\n")));

    // MARK: Notes the scripts leave

    public enum Note { None, Copied, Ready, Failed }

    /// <summary>The scripts' last note in the raw answer disk, and the step that failed.</summary>
    public static (Note Note, string Step) ReadNote(ReadOnlySpan<byte> image) =>
        StepAfter(image, Failed + ":") is { } step ? (Note.Failed, step)
            : Has(image, Ready) ? (Note.Ready, "") : Has(image, Copied) ? (Note.Copied, "") : (Note.None, "");

    internal static bool Has(ReadOnlySpan<byte> image, string word) => image.IndexOf(Encoding.ASCII.GetBytes(word)) >= 0;

    /// <summary>The words behind a mark, up to the end of the line; null when the mark isn't there.</summary>
    internal static string? StepAfter(ReadOnlySpan<byte> image, string mark)
    {
        var at = image.IndexOf(Encoding.ASCII.GetBytes(mark));
        if (at < 0) return null;
        var rest = image[(at + mark.Length)..];
        var length = 0;
        while (length < Math.Min(60, rest.Length) && rest[length] is >= 0x20 and < 0x7F) length++;
        return Encoding.ASCII.GetString(rest[..length]).Trim();
    }

    // MARK: The files

    const string Drives = "C D E F G H I J K L M N O P Q R T U V Y Z";

    static string Find(string file) => $"cmd.exe /c \"for %d in ({Drives}) do if exist %d:\\sparehost\\{file} call %d:\\sparehost\\{file} %d:\"";

    const string Open = """
        <?xml version="1.0" encoding="utf-8"?>
        <unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">

        """;

    string Component(string name, string body) =>
        $"<component name=\"{name}\" processorArchitecture=\"{(Arm64 ? "arm64" : "amd64")}\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\">\n{body}\n</component>\n";

    static string Escaped(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    /// A US keyboard first: Sparehost types by key, and these are the keys it presses. The disc's own language keeps its
    /// keyboard as the second one.
    /// </summary>
    string Keyboards => Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "0409:00000409" : $"0409:00000409;{Escaped(Language)}";
    string Locales => $"<SystemLocale>{Escaped(Language)}</SystemLocale><UILanguage>{Escaped(Language)}</UILanguage><UserLocale>{Escaped(Language)}</UserLocale>";

    string SetupAnswers => Open + "<settings pass=\"windowsPE\">\n"
        + Component("Microsoft-Windows-International-Core-WinPE", $"""
            <SetupUILanguage><UILanguage>{Escaped(Language)}</UILanguage></SetupUILanguage>
            <InputLocale>0409:00000409</InputLocale>{Locales}
            """)
        + Component("Microsoft-Windows-Setup", $"""
            <RunSynchronous>{NoChecks}<RunSynchronousCommand wcm:action="add"><Order>{(HasChip ? 1 : 3)}</Order>
            <Path>{Escaped(Find("install.cmd"))}</Path>
            </RunSynchronousCommand></RunSynchronous>
            """)
        + "</settings>\n</unattend>\n";

    /// <summary>
    /// Windows Setup's own switches (LabConfig) that skip its checks for a security chip and Secure Boot, set before anything else
    /// runs. install.cmd copies Windows itself, so the checks may never come; if Setup does get that far, it doesn't stop.
    /// </summary>
    string NoChecks => HasChip ? "" : string.Concat(((string[])["BypassTPMCheck", "BypassSecureBootCheck"]).Select((name, at) =>
        $"<RunSynchronousCommand wcm:action=\"add\"><Order>{at + 1}</Order><Path>reg add HKLM\\SYSTEM\\Setup\\LabConfig /v {name} /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>\n"));

    string FirstStartAnswers => Open + "<settings pass=\"specialize\">\n"
        + Component("Microsoft-Windows-Shell-Setup", $"""
            <ComputerName>{Escaped(ComputerName)}</ComputerName>
            <ProductKey>{ProKey}</ProductKey>
            <TimeZone>{Escaped(TimeZone)}</TimeZone>
            """)
        + Component("Microsoft-Windows-Deployment", """
            <RunSynchronous><RunSynchronousCommand wcm:action="add"><Order>1</Order>
            <Path>reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f</Path>
            </RunSynchronousCommand></RunSynchronous>
            """)
        + "</settings>\n<settings pass=\"oobeSystem\">\n"
        + Component("Microsoft-Windows-International-Core", $"<InputLocale>{Keyboards}</InputLocale>{Locales}")
        + Component("Microsoft-Windows-Shell-Setup", $"""
            <OOBE>
            <HideEULAPage>true</HideEULAPage><HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
            <HideOnlineAccountScreens>true</HideOnlineAccountScreens><HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
            <ProtectYourPC>3</ProtectYourPC>
            </OOBE>
            <UserAccounts><LocalAccounts><LocalAccount wcm:action="add">
            <Name>{Escaped(Account)}</Name><Group>Administrators</Group><DisplayName>{Escaped(Account)}</DisplayName>
            <Password><Value></Value><PlainText>true</PlainText></Password>
            </LocalAccount></LocalAccounts></UserAccounts>
            <AutoLogon><Enabled>true</Enabled><Username>{Escaped(Account)}</Username><Password><Value></Value><PlainText>true</PlainText></Password><LogonCount>9999999</LogonCount></AutoLogon>
            <FirstLogonCommands><SynchronousCommand wcm:action="add"><Order>1</Order>
            <CommandLine>{Escaped(Find("ready.cmd"))}</CommandLine>
            </SynchronousCommand></FirstLogonCommands>
            """)
        + "</settings>\n</unattend>\n";

    const string Diskpart = """
        select disk 0
        clean
        convert gpt
        create partition efi size=260
        format quick fs=fat32 label=System
        assign letter=S
        create partition msr size=16
        create partition primary
        format quick fs=ntfs label=Windows
        assign letter=W
        exit

        """;

    /// <summary>Runs in Windows Setup. %1 is the answer disk's letter.</summary>
    string InstallScript => $"""
        @echo off
        set D=%1
        set L=%D%\sparehost\log.txt
        set N=SPAREHOST-
        echo started %date% %time% > %L%
        set WIM=
        for %%w in ({Drives}) do if exist %%w:\sources\install.wim set WIM=%%w:\sources\install.wim
        set STEP=finding Windows on its disc
        if "%WIM%"=="" goto failed
        set STEP=preparing the disk
        diskpart /s %D%\sparehost\diskpart.txt >> %L% 2>&1
        if errorlevel 1 goto failed
        set STEP=copying Windows
        dism /Apply-Image /ImageFile:%WIM% /Index:{ImageIndex} /ApplyDir:W:\ /Compact >> %L% 2>&1
        if errorlevel 1 goto failed
        set STEP=adding the drivers
        dism /Image:W:\ /Add-Driver /Driver:%D%\drivers /Recurse >> %L% 2>&1
        if errorlevel 1 goto failed
        set STEP=making it start
        if not exist W:\Windows\Panther mkdir W:\Windows\Panther
        copy /y %D%\sparehost\unattend.xml W:\Windows\Panther\unattend.xml >> %L%
        if errorlevel 1 goto failed
        bcdboot W:\Windows /s S: /f UEFI >> %L% 2>&1
        if errorlevel 1 goto failed
        echo %N%COPIED > %D%\sparehost\copied.txt
        goto end
        :failed
        echo %N%FAILED:%STEP% > %D%\sparehost\failed.txt
        :end
        wpeutil shutdown

        """;

    /// <summary>
    /// Runs once, as the new account first signs in. The screen and the machine stay awake (an agent may be using it), and
    /// no hibernation file takes this computer's disk space. Windows Update downloads by itself but installs only when asked:
    /// by default Windows restarts itself in the night, in the middle of an agent's work. The password never has to change (by
    /// default after 42 days, even an empty one). Last, Sparehost Companion; without it Windows is still ready, and Settings
    /// adds it later.
    /// </summary>
    const string ReadyScript = """
        @echo off
        set N=SPAREHOST-
        powercfg /change monitor-timeout-ac 0
        powercfg /change standby-timeout-ac 0
        powercfg /hibernate off
        set AU=HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU
        reg add %AU% /v NoAutoUpdate /t REG_DWORD /d 0 /f
        reg add %AU% /v AUOptions /t REG_DWORD /d 3 /f
        reg add %AU% /v NoAutoRebootWithLoggedOnUsers /t REG_DWORD /d 1 /f
        net accounts /maxpwage:unlimited
        if exist %1\companion\setup.cmd call %1\companion\setup.cmd %1
        set N=SPAREHOST-
        echo %N%READY > %1\sparehost\ready.txt
        shutdown /s /t 10

        """;

    // MARK: Names

    static readonly HashSet<string> ReservedAccounts = ["administrator", "guest", "defaultaccount", "wdagutilityaccount", "system", "localservice",
        "networkservice", "none", "con", "prn", "aux", "nul", "com1", "lpt1", "user", "users", "public", "default"];

    /// <summary>The account made inside, after the machine: "Windows 11" gives "windows11". 1 to 20 letters, digits and hyphens.</summary>
    public static string AccountFor(string title)
    {
        var letters = string.Concat(title.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
        var name = Cut(letters, 20).Trim('-');
        return name.Length == 0 ? "sparehost" : ReservedAccounts.Contains(name) ? "my" + Cut(name, 18) : name;
    }

    /// <summary>The computer's name on the network, never the account's (Windows refuses that): 15 characters at most.</summary>
    public static string ComputerNameFor(string title)
    {
        var account = AccountFor(title).ToUpperInvariant();
        var stem = Cut(account, 12).Trim('-');
        return stem + (account == stem + "-PC" ? "-VM" : "-PC");
    }

    static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    /// <summary>This computer's time zone in Windows' words; "UTC" for one not listed here (Windows then shows UTC until it is changed).</summary>
    public static string TimeZoneFor(string identifier) => TimeZones.GetValueOrDefault(identifier, "UTC");

    /// <summary>From Unicode's CLDR list (windowsZones.xml), the zones most computers are in. (.NET knows them only with ICU, which this app leaves out.)</summary>
    static readonly Dictionary<string, string> TimeZones = new()
    {
        ["Asia/Kolkata"] = "India Standard Time", ["Asia/Calcutta"] = "India Standard Time", ["Asia/Colombo"] = "Sri Lanka Standard Time",
        ["Asia/Dhaka"] = "Bangladesh Standard Time", ["Asia/Karachi"] = "Pakistan Standard Time", ["Asia/Kathmandu"] = "Nepal Standard Time",
        ["Asia/Dubai"] = "Arabian Standard Time", ["Asia/Riyadh"] = "Arab Standard Time", ["Asia/Tehran"] = "Iran Standard Time",
        ["Asia/Jerusalem"] = "Israel Standard Time", ["Asia/Singapore"] = "Singapore Standard Time", ["Asia/Kuala_Lumpur"] = "Singapore Standard Time",
        ["Asia/Manila"] = "Singapore Standard Time", ["Asia/Hong_Kong"] = "China Standard Time", ["Asia/Shanghai"] = "China Standard Time",
        ["Asia/Taipei"] = "Taipei Standard Time", ["Asia/Tokyo"] = "Tokyo Standard Time", ["Asia/Seoul"] = "Korea Standard Time",
        ["Asia/Bangkok"] = "SE Asia Standard Time", ["Asia/Jakarta"] = "SE Asia Standard Time", ["Asia/Ho_Chi_Minh"] = "SE Asia Standard Time",
        ["Europe/London"] = "GMT Standard Time", ["Europe/Dublin"] = "GMT Standard Time", ["Europe/Lisbon"] = "GMT Standard Time",
        ["Europe/Paris"] = "Romance Standard Time", ["Europe/Madrid"] = "Romance Standard Time", ["Europe/Brussels"] = "Romance Standard Time",
        ["Europe/Copenhagen"] = "Romance Standard Time", ["Europe/Berlin"] = "W. Europe Standard Time", ["Europe/Amsterdam"] = "W. Europe Standard Time",
        ["Europe/Rome"] = "W. Europe Standard Time", ["Europe/Zurich"] = "W. Europe Standard Time", ["Europe/Vienna"] = "W. Europe Standard Time",
        ["Europe/Stockholm"] = "W. Europe Standard Time", ["Europe/Oslo"] = "W. Europe Standard Time", ["Europe/Warsaw"] = "Central European Standard Time",
        ["Europe/Prague"] = "Central Europe Standard Time", ["Europe/Budapest"] = "Central Europe Standard Time", ["Europe/Athens"] = "GTB Standard Time",
        ["Europe/Bucharest"] = "GTB Standard Time", ["Europe/Helsinki"] = "FLE Standard Time", ["Europe/Kiev"] = "FLE Standard Time",
        ["Europe/Kyiv"] = "FLE Standard Time", ["Europe/Istanbul"] = "Turkey Standard Time", ["Europe/Moscow"] = "Russian Standard Time",
        ["Africa/Cairo"] = "Egypt Standard Time", ["Africa/Johannesburg"] = "South Africa Standard Time", ["Africa/Lagos"] = "W. Central Africa Standard Time",
        ["Africa/Nairobi"] = "E. Africa Standard Time", ["America/New_York"] = "Eastern Standard Time", ["America/Toronto"] = "Eastern Standard Time",
        ["America/Detroit"] = "Eastern Standard Time", ["America/Chicago"] = "Central Standard Time", ["America/Denver"] = "Mountain Standard Time",
        ["America/Phoenix"] = "US Mountain Standard Time", ["America/Los_Angeles"] = "Pacific Standard Time", ["America/Vancouver"] = "Pacific Standard Time",
        ["America/Anchorage"] = "Alaskan Standard Time", ["Pacific/Honolulu"] = "Hawaiian Standard Time", ["America/Halifax"] = "Atlantic Standard Time",
        ["America/Mexico_City"] = "Central Standard Time (Mexico)", ["America/Bogota"] = "SA Pacific Standard Time", ["America/Lima"] = "SA Pacific Standard Time",
        ["America/Sao_Paulo"] = "E. South America Standard Time", ["America/Santiago"] = "Pacific SA Standard Time",
        ["America/Argentina/Buenos_Aires"] = "Argentina Standard Time", ["Australia/Sydney"] = "AUS Eastern Standard Time",
        ["Australia/Melbourne"] = "AUS Eastern Standard Time", ["Australia/Brisbane"] = "E. Australia Standard Time",
        ["Australia/Adelaide"] = "Cen. Australia Standard Time", ["Australia/Perth"] = "W. Australia Standard Time",
        ["Pacific/Auckland"] = "New Zealand Standard Time", ["GMT"] = "UTC", ["UTC"] = "UTC", ["Etc/UTC"] = "UTC",
    };
}
