using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// What a new Ubuntu machine is told at its first start, so it sets itself up with no window and nobody clicking. The Mac
/// app's own, word for word where Linux isn't different.
///
/// How it goes:
///  1. Canonical's ready-made disk starts. Its own first-start tool (cloud-init) finds Sparehost's small answer disk, named
///     CIDATA, and reads `user-data` on it: the account to make, Sparehost's helpers, and one script to run.
///  2. The script adds Ubuntu's desktop from Ubuntu's own package servers, signs the account in by itself with no password,
///     keeps the screen awake, and hands the network to the desktop's own network settings.
///  3. It says READY on the machine's console and turns the machine off. Sparehost reads that console: it is how the
///     progress bar moves, and how a failure gets its reason.
/// </summary>
/// <param name="Account">The account made inside: lower-case letters, digits and hyphens, starting with a letter.</param>
/// <param name="FullName">The name shown on its sign-in and in its settings.</param>
/// <param name="TimeZone">"Asia/Kolkata", as this computer names it.</param>
public sealed partial record UbuntuSetup(string Account, string FullName, string Hostname, string TimeZone)
{
    /// <summary>cloud-init looks for a disk with this name.</summary>
    public const string DiskLabel = "CIDATA";
    const string Step = "SPAREHOST-STEP ", Ready = "SPAREHOST-READY", Failed = "SPAREHOST-FAILED:";
    const string HelperFolder = "/usr/local/lib/sparehost";

    // MARK: Names

    static readonly HashSet<string> ReservedAccounts =
    [
        "root", "daemon", "bin", "sys", "sync", "games", "man", "lp", "mail", "news", "uucp", "proxy",
        "backup", "list", "irc", "nobody", "admin", "adm", "sudo", "staff", "users", "gdm", "syslog", "messagebus", "systemd",
        // Ubuntu's own groups and service accounts: an account can't be made under a name a group already has.
        "audio", "video", "input", "render", "plugdev", "netdev", "tty", "disk", "kvm", "lxd", "sshd", "landscape", "dialout", "cdrom",
        "floppy", "tape", "fax", "voice", "kmem", "shadow", "utmp", "src", "operator", "dip", "www-data", "sasl", "nogroup", "crontab",
        "ssh", "uuidd", "tcpdump", "tss", "polkitd", "rtkit", "colord", "avahi", "pipewire", "geoclue", "sgx", "wheel", "ubuntu-desktop",
        "lpadmin", "scanner", "saned", "usbmux", "dnsmasq", "kernoops", "whoopsie", "speech-dispatcher", "fwupd-refresh", "cups-pk-helper",
        "cups-browsed", "hplip", "sssd", "nm-openvpn", "gnome-initial-setup", "gnome-remote-desktop", "snapd-range-524288-root", "snap-daemon",
        // Words YAML reads as yes, no or nothing (the name is also written in quotes).
        "yes", "no", "on", "off", "true", "false", "null", "y", "n",
    ];

    /// <summary>The account made inside, after the machine: "Ubuntu" gives "ubuntu", "My Box 2" gives "my-box-2". 1 to 32 characters.</summary>
    public static string AccountFor(string title)
    {
        var name = string.Concat(title.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        name = Hyphens().Replace(name, "-").Trim('-');
        if (name.Length == 0 || !char.IsAsciiLetter(name[0])) name = "u" + name;
        name = Cut(name, 32).Trim('-');
        return ReservedAccounts.Contains(name) || name.StartsWith("systemd-") ? "my-" + Cut(name, 29) : name;
    }

    /// <summary>The computer's name on the network: the account's, at most 63 characters.</summary>
    public static string HostnameFor(string title) => Cut(AccountFor(title), 63);

    static string Cut(string text, int length) => text.Length <= length ? text : text[..length];
    [GeneratedRegex("-{2,}")] private static partial Regex Hyphens();

    /// <summary>A time zone's name is letters, digits and "/_+-" only; anything else becomes UTC (it goes into a script).</summary>
    internal static string SafeTimeZone(string zone) =>
        zone.Length is >= 1 and <= 64 && zone.All(c => char.IsAsciiLetterOrDigit(c) || "/_+-".Contains(c)) ? zone : "Etc/UTC";

    /// <summary>The full name with nothing that could end a quoted line.</summary>
    internal static string SafeFullName(string name)
    {
        var text = string.Concat(name.Where(c => char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark || " .-_".Contains(c))).Trim();
        return text.Length == 0 ? "Ubuntu" : Cut(text, 60);
    }

    // MARK: The answer disk

    /// <summary><c>user-data</c> and <c>meta-data</c>; <paramref name="instance"/> is new for every machine (cloud-init runs once for each).</summary>
    public IReadOnlyList<FatFile> Files(string instance) =>
    [
        // Linux's line ends, whatever this program was built on: a script that starts with "#!/bin/sh\r" doesn't run.
        new("user-data", Encoding.UTF8.GetBytes(UserData.Replace("\r\n", "\n"))),
        new("meta-data", Encoding.UTF8.GetBytes($"instance-id: {instance}\nlocal-hostname: \"{Hostname}\"\n")),
    ];

    public string UserData =>
        $"""
        #cloud-config
        hostname: "{Hostname}"
        timezone: {SafeTimeZone(TimeZone)}
        users:
          - name: "{Account}"
            gecos: "{SafeFullName(FullName)}"
            lock_passwd: false
            groups: [adm, sudo, audio, video, plugdev]
            shell: /bin/bash
        write_files:
        {Written("/usr/local/sbin/sparehost-setup", SetupScript, "0755")}
        {Written("/usr/local/sbin/sparehost-grow", GrowScript, "0755")}
        {Written("/etc/systemd/system/sparehost-grow.service", GrowUnit)}
        {Written("/etc/systemd/system/sparehost-agent.service", AgentUnit)}
        {Written($"{HelperFolder}/{GuestFiles.AgentName}", GuestFiles.Agent, "0755")}
        {Written($"{HelperFolder}/{GuestFiles.ClipboardName}", GuestFiles.Clipboard, "0755")}
        runcmd:
          - [systemd-run, --no-block, --collect, --unit=sparehost-setup, /usr/local/sbin/sparehost-setup, "{Account}"]

        """;

    /// <summary>One file for cloud-init to write: its text as a YAML block, every line indented.</summary>
    static string Written(string path, string text, string mode = "0644") =>
        $"  - path: {path}\n    permissions: '{mode}'\n    content: |\n"
        + string.Join('\n', text.TrimEnd('\n').Split('\n').Select(line => line.Length == 0 ? "" : "      " + line));

    /// <summary>The first-start script. Plain sh; every step says its name on the console first.</summary>
    internal const string SetupScript = """
        #!/bin/sh
        # Sparehost's first-start script: turns Canonical's ready-made disk into an Ubuntu desktop.
        ACCOUNT="$1"
        LOG=/var/log/sparehost-setup.log
        say() { echo "SPAREHOST-$*" > /dev/hvc0; }
        fail() { say "FAILED: $*"; exit 1; }
        export DEBIAN_FRONTEND=noninteractive
        export HOME=/root PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/snap/bin
        # Without its account nothing below would work, and it must not say "ready" for a machine nobody can use.
        getent passwd "$ACCOUNT" > /dev/null || fail "the account $ACCOUNT wasn't made"

        # It runs beside the first start, not inside it, and waits for that to end, as if a person had logged in and typed
        # these commands: Ubuntu's browser is a snap, installing one restarts snapd, and a snap installed while the first
        # start was still going was seen to stand still (2026-12-29; why wasn't proven).
        n=0
        while [ "$(systemctl is-system-running 2>/dev/null)" = starting ] && [ "$n" -lt 150 ]; do sleep 2; n=$((n + 1)); done
        snap wait system seed.loaded >> "$LOG" 2>&1

        say "STEP update"
        ok=""
        for try in 1 2 3 4 5 6; do
          if apt-get -o DPkg::Lock::Timeout=600 update -q >> "$LOG" 2>&1; then ok=1; break; fi
          sleep 10
        done
        [ -n "$ok" ] || fail "Ubuntu's package servers can't be reached. Check this computer's internet connection."

        say "STEP browser"
        # Ubuntu's browser and the parts it stands on are snaps, about 1.1 GB. apt would fetch them in the middle of its own
        # install and say nothing for minutes; fetched first, the size of snapd's folder tells this computer how far it is.
        : > /run/sparehost-snap
        ( while [ -e /run/sparehost-snap ]; do
            sleep 2
            echo "snapstatus:$(du -sk /var/lib/snapd/snaps 2>/dev/null | cut -f1)" > /dev/hvc0
          done ) &
        # A browser that didn't come isn't the end: apt asks for it once more below, and says so if it still can't.
        snap install firefox >> "$LOG" 2>&1 || { sleep 10; snap install firefox >> "$LOG" 2>&1; }
        rm -f /run/sparehost-snap; wait

        say "STEP desktop"
        # apt tells how far it is in a file; the newest line of it goes to this computer once a second. (apt writes hundreds of
        # lines a second, and each one written straight to the serial line holds a processor until this computer has taken it.)
        STATUS=/run/sparehost-apt-status
        : > "$STATUS"
        ( last=""
          while [ -e "$STATUS" ]; do
            sleep 1
            line=$(tail -n 1 "$STATUS" 2>/dev/null)
            if [ -n "$line" ] && [ "$line" != "$last" ]; then echo "$line" > /dev/hvc0; last="$line"; fi
          done ) &
        # Ubuntu 24.04's ready-made disk has a kernel without sound cards; the desktop's usual kernel package has them.
        KERNEL=""
        modinfo snd_hda_intel > /dev/null 2>&1 || KERNEL=linux-image-generic
        apt-get install -y -q -o DPkg::Lock::Timeout=600 -o APT::Status-Fd=3 -o Dpkg::Options::=--force-confold \
          ubuntu-desktop-minimal python3-gi gir1.2-gtk-3.0 $KERNEL 3>> "$STATUS" >> "$LOG" 2>&1
        result=$?
        sleep 2; rm -f "$STATUS"; wait
        [ "$result" = 0 ] || fail "Ubuntu's desktop couldn't be installed. Its log is /var/log/sparehost-setup.log inside it."

        say "STEP settings"
        # Signs in by itself, with no password (Sparehost's "Make it passwordless"; Settings can turn it off).
        passwd -d "$ACCOUNT" >> "$LOG" 2>&1
        # ...and admin commands don't ask either. A file of Sparehost's own, so its helper can take it away again when
        # the person gives the account a password. A rule sudo can't read would lock admin commands, so it is checked.
        echo "$ACCOUNT ALL=(ALL) NOPASSWD:ALL" > /run/sparehost-sudo
        if visudo -cf /run/sparehost-sudo >> "$LOG" 2>&1; then
          install -m 0440 /run/sparehost-sudo /etc/sudoers.d/90-sparehost-passwordless
        fi
        rm -f /run/sparehost-sudo
        mkdir -p /etc/gdm3
        printf '[daemon]\nAutomaticLoginEnable=true\nAutomaticLogin=%s\n' "$ACCOUNT" > /etc/gdm3/custom.conf
        # No "Welcome to Ubuntu" questions at the first sign-in.
        HOME_DIR=$(getent passwd "$ACCOUNT" | cut -d: -f6)
        install -d -o "$ACCOUNT" -g "$ACCOUNT" "$HOME_DIR/.config"
        echo yes > "$HOME_DIR/.config/gnome-initial-setup-done"
        # Ubuntu 26.04 asks a second time, as if this were an upgrade, unless its own mark for this version is there too.
        install -d -o "$ACCOUNT" -g "$ACCOUNT" "$HOME_DIR/.config/gnome-initial-setup"
        : > "$HOME_DIR/.config/gnome-initial-setup/upgrade-$(. /etc/os-release; echo "$VERSION_ID")-done"
        chown -R "$ACCOUNT:$ACCOUNT" "$HOME_DIR/.config/gnome-initial-setup-done" "$HOME_DIR/.config/gnome-initial-setup"
        # The screen and the machine stay awake (an agent may be using it); Settings can turn this off.
        mkdir -p /etc/dconf/profile /etc/dconf/db/local.d
        printf 'user-db:user\nsystem-db:local\n' > /etc/dconf/profile/user
        GNOME=org/gnome/desktop
        GNOME="${GNOME}/"
        cat > /etc/dconf/db/local.d/00-sparehost-awake <<EOF
        [${GNOME}session]
        idle-delay=uint32 0
        [${GNOME}screensaver]
        lock-enabled=false
        [org/gnome/settings-daemon/plugins/power]
        sleep-inactive-ac-type='nothing'
        EOF
        dconf update >> "$LOG" 2>&1
        # The desktop's own network settings take the network over from the server tool.
        printf 'network:\n  version: 2\n  renderer: NetworkManager\n' > /etc/netplan/01-network-manager-all.yaml
        chmod 600 /etc/netplan/01-network-manager-all.yaml
        rm -f /etc/netplan/50-cloud-init.yaml
        systemctl set-default graphical.target >> "$LOG" 2>&1
        # Sparehost's helpers (already in /usr/local/lib/sparehost): one for the system (its switches), one in the person's
        # session (Sync clipboard). Each has a line of its own to the host. The clipboard's may be opened by this person only,
        # the other one by the system only, which is how Linux makes it.
        mkdir -p /etc/sparehost
        echo "$ACCOUNT" > /etc/sparehost/account
        echo "SUBSYSTEM==\"virtio-ports\", ATTR{name}==\"io.sparehost.clipboard\", OWNER=\"$ACCOUNT\", MODE=\"0600\"" \
          > /etc/udev/rules.d/70-sparehost.rules
        cat > /etc/xdg/autostart/sparehost-clipboard.desktop <<'EOF'
        [Desktop Entry]
        Type=Application
        Name=Sparehost clipboard
        Exec=/usr/bin/python3 /usr/local/lib/sparehost/sparehost-clipboard.py
        NoDisplay=true
        EOF
        apt-get clean >> "$LOG" 2>&1
        systemctl enable sparehost-grow.service sparehost-agent.service >> "$LOG" 2>&1
        # This first-start tool has done its work: it stays off from now on.
        touch /etc/cloud/cloud-init.disabled

        . /etc/os-release
        say "READY $VERSION_ID"
        sync
        systemctl --no-block poweroff
        """;

    /// <summary>At every start: if its disk got longer (Settings, Storage), the system's own part takes the added room.</summary>
    internal const string GrowScript = """
        #!/bin/sh
        ROOT=$(findmnt -no SOURCE /) || exit 0
        NAME=$(basename "$ROOT")
        PARENT=$(lsblk -no PKNAME "$ROOT" 2>/dev/null) || exit 0
        NUMBER=$(cat "/sys/class/block/$NAME/partition" 2>/dev/null) || exit 0
        [ -n "$PARENT" ] && [ -n "$NUMBER" ] || exit 0
        growpart "/dev/$PARENT" "$NUMBER" > /dev/null 2>&1
        resize2fs "$ROOT" > /dev/null 2>&1
        exit 0
        """;

    const string GrowUnit = """
        [Unit]
        Description=Sparehost: use the whole disk
        After=local-fs.target
        [Service]
        Type=oneshot
        ExecStart=/usr/local/sbin/sparehost-grow
        [Install]
        WantedBy=multi-user.target
        """;

    const string AgentUnit = $"""
        [Unit]
        Description=Sparehost's helper
        [Service]
        ExecStart=/usr/bin/python3 {HelperFolder}/{GuestFiles.AgentName}
        Restart=always
        RestartSec=5
        [Install]
        WantedBy=multi-user.target
        """;

    // MARK: Reading the console

    /// <summary>How far the first start is.</summary>
    /// <param name="Percent">0 to 100 over the whole first start.</param>
    /// <param name="ReadyVersion">"26.04.1" once it said READY; empty when it said no version that makes sense.</param>
    public sealed record Progress(double Percent, string? ReadyVersion, string? Failure);

    /// <summary>Ubuntu's browser and its parts as snaps, in KB (26.04, 2026-12-29: 1,100,000); only for how far the first start is.</summary>
    const double TypicalSnapKB = 1_100_000;

    /// <summary>
    /// What the console says so far. The script reports "snapstatus:KB" while the browser downloads; apt reports
    /// "dlstatus:N:PERCENT:TEXT" while it downloads and "pmstatus:PACKAGE:PERCENT:TEXT" while it installs.
    /// </summary>
    public static Progress ReadConsole(string console)
    {
        double percent = 0;
        string? version = null, failure = null;
        void Reach(double value) => percent = Math.Max(percent, value);
        foreach (var raw in console.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            // The sign-in prompt shares the line: a marker may follow other text on it.
            // Anything inside may write there, and a failure's words reach a terminal: only plain printable characters stay.
            var plain = string.Concat(raw.Where(c => c is >= ' ' and <= '~'));
            var line = plain.IndexOf("SPAREHOST-", StringComparison.Ordinal) is >= 0 and var at ? plain[at..] : plain;
            if (line.StartsWith(Failed, StringComparison.Ordinal))
                failure = Cut(line[Failed.Length..], 200).Trim();
            else if (line.StartsWith(Ready, StringComparison.Ordinal))
            {
                var said = line[Ready.Length..].Trim();
                version = Version().IsMatch(said) ? said : "";
                percent = 100;
            }
            else if (line.StartsWith(Step, StringComparison.Ordinal))
                Reach(line[Step.Length..].Trim() switch { "update" => 1, "browser" => 2, "desktop" => 25, "settings" => 97, _ => 0 });
            else if (line.StartsWith("snapstatus:", StringComparison.Ordinal)
                     && double.TryParse(line["snapstatus:".Length..], CultureInfo.InvariantCulture, out var kilobytes) && kilobytes >= 0)
                Reach(2 + Math.Min(1, kilobytes / TypicalSnapKB) * 23);
            else if (line.StartsWith("dlstatus:", StringComparison.Ordinal) && AptPercent(line) is { } loaded) Reach(25 + loaded * 0.25);
            else if (line.StartsWith("pmstatus:", StringComparison.Ordinal) && AptPercent(line) is { } installed) Reach(50 + installed * 0.47);
        }
        return new Progress(percent, version, failure);
    }

    [GeneratedRegex(@"^\d+\.\d+(\.\d+)?$")] private static partial Regex Version();

    /// <summary>The third field of apt's status line, 0 to 100.</summary>
    static double? AptPercent(string line)
    {
        var fields = line.Split(':', 4);
        return fields.Length >= 3 && double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 100 ? value : null;
    }
}
