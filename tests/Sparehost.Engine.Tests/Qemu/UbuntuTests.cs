using System.Text;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

public class UbuntuTests
{
    [Fact]
    public void ReleasesComeFromCanonicalForThisComputer()
    {
        Assert.Equal("26.04", UbuntuRelease.Named(null).Version);
        Assert.Equal("https://cloud-images.ubuntu.com/releases/24.04/release/ubuntu-24.04-server-cloudimg-arm64.img", UbuntuRelease.Named("24.04").Image(arm64: true).AbsoluteUri);
        Assert.Equal("https://cloud-images.ubuntu.com/releases/26.04/release/ubuntu-26.04-server-cloudimg-amd64.img", UbuntuRelease.Named("26.04").Image(arm64: false).AbsoluteUri);
        Assert.Equal("Sparehost makes Ubuntu 26.04 or 24.04, not 22.04.", Assert.Throws<Failure>(() => UbuntuRelease.Named("22.04")).Message);
        Assert.True(UbuntuRelease.IsCanonicals(new Uri("https://cloud-images.ubuntu.com/releases/resolute/release/x.img")));
        foreach (var bad in new[] { "http://cloud-images.ubuntu.com/x.img", "https://cloud-images.ubuntu.com.example.org/x.img", "https://cloud-images.ubuntu.com:8443/x.img" })
            Assert.False(UbuntuRelease.IsCanonicals(new Uri(bad)));
    }

    [Fact]
    public void SumsAreReadFromCanonicalsList()
    {
        const string arm = "7fd0f52ad740e2ab1b174b3019eded655ed9334a5815098eb0e8c0056b9ee950", intel = "3deac6366b7ab3a2f0c60e96292362ec707ea245c8a5d3cbdff02f5afaa6f1c0";
        var list = $"{arm} *ubuntu-26.04-server-cloudimg-arm64.img\n{intel} *ubuntu-26.04-server-cloudimg-amd64.img\nshort *x.img\n";
        Assert.Equal(arm, UbuntuRelease.Checksum("ubuntu-26.04-server-cloudimg-arm64.img", list));
        Assert.Equal(intel, UbuntuRelease.Checksum(UbuntuRelease.Newest.FileName(arm64: false), list));
        Assert.Null(UbuntuRelease.Checksum("ubuntu-26.04-server-cloudimg-amd64v3.img", list));
        Assert.Null(UbuntuRelease.Checksum("x.img", list));
        Assert.Equal("Ubuntu-26.04-7fd0f52ad740.qcow2", UbuntuRelease.Newest.CacheName(arm));
    }

    [Fact]
    public void NamesFollowTheMachine()
    {
        Assert.Equal("Ubuntu 26.04 LTS", UbuntuRelease.FullName("26.04"));
        Assert.Equal("Ubuntu 26.04.1 LTS", UbuntuRelease.FullName("26.04.1"));
        Assert.Equal("Ubuntu 25.10", UbuntuRelease.FullName("25.10"));
        Assert.Equal("Ubuntu", UbuntuRelease.FullName(null));
        foreach (var (title, account) in new[] { ("Ubuntu", "ubuntu"), ("My Box 2!", "my-box-2"), ("24 dev", "u24-dev"), ("root", "my-root"), ("Video", "my-video"),
                                                 ("No", "my-no"), ("Null", "my-null"), ("दफ़्तर", "u"), ("systemd-x", "my-systemd-x") })
            Assert.Equal(account, UbuntuSetup.AccountFor(title));
        Assert.True(UbuntuSetup.AccountFor(new string('a', 80)).Length <= 32);
    }

    [Fact]
    public void AnswersHoldNothingThatBreaksOutOfTheirLines()
    {
        var setup = new UbuntuSetup("ubuntu", "A \"quoted\"\nname: x", "ubuntu", "Asia/Kolkata; rm -rf /");
        var text = setup.UserData;
        Assert.StartsWith("#cloud-config\n", text);
        Assert.Contains("timezone: Etc/UTC\n", text);
        Assert.Contains("gecos: \"A quotedname x\"\n", text);
        // Beside the first start, not inside it: a snap installed inside it never finishes.
        Assert.Contains("\n  - [systemd-run, --no-block, --collect, --unit=sparehost-setup, /usr/local/sbin/sparehost-setup, \"ubuntu\"]\n", text);
        // Everything between write_files and runcmd is an entry's head or an indented (or empty) line of its text.
        var lines = text.Split('\n');
        var from = Array.IndexOf(lines, "write_files:") + 1;
        foreach (var line in lines[from..Array.IndexOf(lines, "runcmd:")])
            Assert.True(line.Length == 0 || line.StartsWith("      ") || line.StartsWith("  - path: /") || line.StartsWith("    permissions: '0") || line == "    content: |", line);
        Assert.DoesNotContain('\t', text);
        Assert.DoesNotContain('\r', text);
        Assert.Contains("      say \"READY $VERSION_ID\"\n", text);
        Assert.Contains("  - path: /usr/local/lib/sparehost/sparehost-agent.py\n", text);
        Assert.Contains("  - path: /usr/local/lib/sparehost/sparehost-clipboard.py\n", text);
        Assert.Contains("ExecStart=/usr/bin/python3 /usr/local/lib/sparehost/sparehost-agent.py\n", text);
        Assert.DoesNotContain("this Mac", text);

        var files = setup.Files("sparehost-1");
        Assert.Equal(["user-data", "meta-data"], files.Select(f => f.Path));
        Assert.Equal("instance-id: sparehost-1\nlocal-hostname: \"ubuntu\"\n", Encoding.UTF8.GetString(files[1].Data));
        Assert.Equal(34 * 1024 * 1024, FatImage.Make(files, UbuntuSetup.DiskLabel).Length);
    }

    [Fact]
    public void OnlyThePersonMayOpenTheClipboardsLine() =>
        Assert.Contains("""echo "SUBSYSTEM==\"virtio-ports\", ATTR{name}==\"io.sparehost.clipboard\", OWNER=\"$ACCOUNT\", MODE=\"0600\"" """, UbuntuSetup.SetupScript);

    [Fact]
    public void TheEngineCarriesTheHelpersAsTheyAreInGuest()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Sparehost.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        foreach (var (name, text) in new[] { (GuestFiles.AgentName, GuestFiles.Agent), (GuestFiles.ClipboardName, GuestFiles.Clipboard) })
        {
            // Not the same: run tools/qemu-dev/embed-guest.py.
            Assert.Equal(File.ReadAllText(Path.Combine(root.FullName, "guest", name)).TrimEnd('\n'), text.TrimEnd('\n'));
            Assert.Contains($"\nBUILD = {GuestFiles.Build} ", text);
        }
    }

    [Fact]
    public void TheConsoleBecomesProgress()
    {
        static double At(string console) => Math.Round(UbuntuSetup.ReadConsole(console).Percent, 2);
        Assert.Equal(0, At(""));
        var console = "boot text\r\nSPAREHOST-STEP update\r\n";
        Assert.Equal(1, At(console));
        // The browser's snaps first: how full snapd's folder is, against their usual size.
        console += "SPAREHOST-STEP browser\r\n";
        Assert.Equal(2, At(console));
        console += "snapstatus:550000\r\n";
        Assert.Equal(13.5, At(console));
        Assert.Equal(25, At(console + "snapstatus:9000000\r\n"));
        console += "ubuntu login: SPAREHOST-STEP desktop\r\ndlstatus:276:50.0:Retrieving file 276 of 875\r\n";
        Assert.Equal(37.5, At(console));
        console += "pmstatus:gdm3:50.0000:Unpacking gdm3 (arm64)\r\n";
        Assert.Equal(73.5, At(console));
        // A lower number later never moves the bar back.
        console += "dlstatus:1:1.0:Retrieving\r\npmstatus:x:900:bad\r\npmstatus:x:abc:bad\r\nsnapstatus:x\r\n";
        Assert.Equal(73.5, At(console));
        Assert.Null(UbuntuSetup.ReadConsole(console).ReadyVersion);
        Assert.Equal(new UbuntuSetup.Progress(100, "26.04.1", null), UbuntuSetup.ReadConsole(console + "SPAREHOST-STEP settings\r\nSPAREHOST-READY 26.04.1\r\n"));
        Assert.Equal("", UbuntuSetup.ReadConsole("SPAREHOST-READY $(reboot)\n").ReadyVersion);
        var failed = UbuntuSetup.ReadConsole(console + "SPAREHOST-FAILED: Ubuntu's package servers can't be reached.\r\n");
        Assert.Equal("Ubuntu's package servers can't be reached.", failed.Failure);
        Assert.Null(failed.ReadyVersion);
    }

    [Fact]
    public void ANewMachineHasTheMacAppsSizes()
    {
        var host = new HostInfo(true, true, false, 16 * QemuImage.GiB, 8);
        var plain = UbuntuKind.Plan(new CreateRequest("box", GuestOS.Ubuntu), UbuntuRelease.Newest, host);
        Assert.Equal((4, 4, 64, 1440, 900), (plain.Cpu, plain.MemoryGiB, plain.DiskGiB, plain.Width, plain.Height));
        Assert.Equal((GuestOS.Ubuntu, "26.04", true, false), (plain.Guest, plain.OsVersion, plain.Network, plain.Installed));
        Assert.Equal(2, UbuntuKind.Plan(new CreateRequest("box", GuestOS.Ubuntu), UbuntuRelease.Newest, host with { Cores = 2 }).Cpu);
        Assert.Equal("--disk must be in 32...2048", Assert.Throws<Failure>(() => UbuntuKind.Plan(new CreateRequest("box", GuestOS.Ubuntu) { DiskGiB = 20 }, UbuntuRelease.Newest, host)).Message);
        Assert.Throws<Failure>(() => UbuntuKind.Plan(new CreateRequest("box", GuestOS.Ubuntu) { MemoryGiB = 17 }, UbuntuRelease.Newest, host));
        Assert.Throws<Failure>(() => UbuntuKind.Plan(new CreateRequest("no spaces", GuestOS.Ubuntu), UbuntuRelease.Newest, host));
    }

    [Fact]
    public void AFullDiskIsSaidBeforeAnythingStarts()
    {
        Assert.Null(UbuntuKind.DiskRefusal(12_000_000_000, 930_000_000));
        Assert.Equal("Not enough disk space for another virtual machine: 5 GB free; free at least 7 GB more.", UbuntuKind.DiskRefusal(5_000_000_000, 930_000_000));
    }

    // MARK: The answer disk

    [Fact]
    public void TheAnswerDiskIsReadableFat()
    {
        var big = Enumerable.Range(0, 700_000).Select(i => (byte)(i * 7)).ToArray();
        List<FatFile> files = [new("user-data", "hello"u8.ToArray()), new("META.TXT", []), new("drivers/NetKVM/a rather long name.inf", big), new("drivers/x.inf", "x"u8.ToArray()),
                               .. Enumerable.Range(0, 40).Select(i => new FatFile($"many/file number {i}.txt", Encoding.UTF8.GetBytes($"{i}")))];
        var read = Fat.Read(FatImage.Make(files, "cidata", 40));
        Assert.Equal("CIDATA     ", read.Label);
        Assert.Equal(files.Select(f => f.Path).Order(), read.Files.Keys.Order());
        foreach (var file in files) Assert.Equal(file.Data, read.Files[file.Path]);
    }

    [Fact]
    public void ShortNamesAreDifferent()
    {
        var taken = new HashSet<string>();
        string Short(string name) => Encoding.ASCII.GetString(FatImage.ShortName(name, taken));
        Assert.Equal("USER-D~1   ", Short("user-data"));
        Assert.Equal("USER-D~2   ", Short("user-data2"));
        Assert.Equal("A       TXT", Short("A.TXT"));
        Assert.Equal("A~1     TXT", Short("a .txt"));
    }

    /// <summary>A small FAT32 reader of the test's own, by the book: boot sector, FAT chain, long names.</summary>
    static class Fat
    {
        public static (string Label, Dictionary<string, byte[]> Files) Read(byte[] disk)
        {
            int U16(int at) => disk[at] | disk[at + 1] << 8;
            int U32(int at) => U16(at) | U16(at + 2) << 16;
            Assert.Equal(0xAA55, U16(510));
            int sector = U16(11), perCluster = disk[13], reserved = U16(14), fats = disk[16], fatSize = U32(36);
            var data = (reserved + fats * fatSize) * sector;
            byte[] Chain(int cluster)
            {
                var bytes = new List<byte>();
                for (; cluster is >= 2 and < 0x0FFF_FFF8; cluster = U32(reserved * sector + cluster * 4) & 0x0FFF_FFFF)
                    bytes.AddRange(disk.AsSpan(data + (cluster - 2) * sector * perCluster, sector * perCluster));
                return [.. bytes];
            }
            var label = "";
            var files = new Dictionary<string, byte[]>();
            void Folder(int cluster, string path)
            {
                var entries = Chain(cluster);
                var name = "";
                for (var at = 0; at < entries.Length && entries[at] != 0; at += 32)
                {
                    var e = entries.AsSpan(at, 32);
                    if (e[11] == 0x0F)
                    {
                        var part = new StringBuilder();
                        foreach (var place in new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 })
                        {
                            var c = (char)(e[place] | e[place + 1] << 8);
                            if (c is '\0' or '\uFFFF') break;
                            part.Append(c);
                        }
                        name = part + name;
                        continue;
                    }
                    var first = (e[20] | e[21] << 8) << 16 | e[26] | e[27] << 8;
                    var size = BitConverter.ToInt32(e[28..]);
                    if (e[11] == 0x08) label = Encoding.ASCII.GetString(e[..11]);
                    else if (e[0] != (byte)'.')
                    {
                        if ((e[11] & 0x10) != 0) Folder(first, path + name + "/");
                        else files[path + name] = Chain(first)[..size];
                    }
                    name = "";
                }
            }
            Folder(U32(44), "");
            return (label, files);
        }
    }
}
