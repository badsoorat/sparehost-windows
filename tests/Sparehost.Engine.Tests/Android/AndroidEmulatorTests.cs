using Sparehost.Engine.Android;
using Xunit;

namespace Sparehost.Engine.Tests.Android;

public class AndroidEmulatorTests
{
    static readonly Uri ImagesFolder = new(AndroidEmulator.Repository, "sys-img/google_apis_playstore/");
    static AndroidVersion Fourteen(bool arm64 = false) =>
        AndroidEmulator.Versions(AndroidEmulator.Parse(GooglesLists.Images(GooglesLists.Image("34", abi: AndroidEmulator.Abi(arm64))), ImagesFolder, arm64), arm64)[0];

    [Fact]
    public void ReadsGooglesListForThisComputer()
    {
        var list = AndroidEmulator.Parse(GooglesLists.Tools, AndroidEmulator.Repository, arm64: false);
        var emulator = Assert.Single(list.All);   // not the preview one, not the file on another site, not the one without a checksum
        Assert.Equal("emulator", emulator.Path);
        Assert.Equal("37.3.10", emulator.Revision);
        Assert.Equal("android-sdk-license", emulator.License);
        Assert.Equal(new(new("https://dl.google.com/android/repository/emulator-linux_x64-16970787.zip"), 350_068_887, "5f7314368fc6c05c937f6991bb4106214dc389e7"), emulator.File);
        Assert.Equal("Terms one.", list.Licenses["android-sdk-license"].Trim());
    }

    [Fact]
    public void GoogleHasNoEmulatorForArmComputersWithLinux() =>
        Assert.Null(AndroidEmulator.Parse(GooglesLists.Tools, AndroidEmulator.Repository, arm64: true).Find("emulator"));

    [Fact]
    public void AListThatIsNoListIsSaid() => Assert.Throws<Failure>(() => AndroidEmulator.Parse("<html><p>Sign in", AndroidEmulator.Repository, false));

    [Theory]
    [InlineData("https://dl.google.com/android/x.zip", true)]
    [InlineData("http://dl.google.com/android/x.zip", false)]
    [InlineData("https://dl.google.com:444/x.zip", false)]
    [InlineData("https://dl.google.com.example.com/x.zip", false)]
    public void OnlyGooglesServerIsUsed(string address, bool allowed) => Assert.Equal(allowed, AndroidEmulator.IsGoogles(new(address)));

    [Theory]
    [InlineData(false, "x86_64")]
    [InlineData(true, "arm64-v8a")]
    public void VersionsAreFinalOnesWithGooglePlayNewestFirst(bool arm64, string abi)
    {
        var xml = GooglesLists.Images(new[] { "28", "34", "36", "36.1", "37.0", "37.2", "32", "31", "34-ext8", "CANARY", "35-ps16k", "34" }.Select(api => GooglesLists.Image(api, abi: abi))
            .Append(GooglesLists.Image("35", tag: "google_apis", abi: abi)).Append(GooglesLists.Image("38", channel: "channel-3", abi: abi)).Append(GooglesLists.Image("33", abi: "x86")));
        var all = AndroidEmulator.Versions(AndroidEmulator.Parse(xml, ImagesFolder, arm64), arm64, package => package.Path.Contains("android-34;"));
        Assert.Equal(["37.2", "37", "36.1", "36", "34", "32", "31"], all.Select(one => one.Api));
        Assert.Equal(["Android 17.2", "Android 17", "Android 16.1", "Android 16", "Android 14", "Android 12L", "Android 12"], all.Select(one => one.Title));
        Assert.Equal(["14"], all.Where(one => one.Installed).Select(one => one.Name));
        var (main, older) = AndroidEmulator.Split(all);
        Assert.Equal(["37.2", "36.1", "34", "32"], main.Select(one => one.Api));
        Assert.Equal(["37", "36", "31"], older.Select(one => one.Api));
        Assert.Equal($"system-images/android-34/google_apis_playstore/{abi}", all[4].Package.Folder);
        Assert.Equal(abi, all[4].Package.Top);
        Assert.Equal($"https://dl.google.com/android/repository/sys-img/google_apis_playstore/{abi}-34.zip", all[4].Package.File.Address.AbsoluteUri);

        Assert.Equal("34", AndroidEmulator.Pick(all, null)!.Api);
        Assert.Equal("36.1", AndroidEmulator.Pick(all, "16.1")!.Api);
        Assert.Equal("31", AndroidEmulator.Pick(all, "31")!.Api);
        Assert.Null(AndroidEmulator.Pick(all, "9"));
        Assert.Equal("37.2", AndroidEmulator.Pick(all.Where(one => one.Api != "34").ToList(), null)!.Api);
    }

    [Fact]
    public void AgreementIsKeptByTheTextItself()
    {
        var mark = AndroidEmulator.LicenseMark("\nTerms one.\n");
        Assert.Equal(mark, AndroidEmulator.LicenseMark("Terms one."));
        Assert.True(AndroidEmulator.Agreed("Terms one.", $"\nabc\n{mark}"));
        Assert.False(AndroidEmulator.Agreed("Terms two.", mark));   // new terms are asked about again
        Assert.False(AndroidEmulator.Agreed("Terms one.", ""));
    }

    [Fact]
    public void PhonesAreFoundByIdAndName()
    {
        Assert.Equal("pixel_8", AndroidEmulator.Device("Pixel 8")!.Id);
        Assert.Equal("Pixel Tablet", AndroidEmulator.Device("PIXEL_TABLET")!.Name);
        Assert.Null(AndroidEmulator.Device("iPhone"));
        Assert.Null(AndroidEmulator.Device(null));
    }

    [Fact]
    public void SettingsFileOfAPhone()
    {
        var text = AndroidEmulator.Config(AndroidEmulator.Devices[0], Fourteen(), false, 3, 4, 32, "host");
        foreach (var line in new[] { "PlayStore.enabled=yes", "image.sysdir.1=system-images/android-34/google_apis_playstore/x86_64/", "abi.type=x86_64", "hw.cpu.arch=x86_64",
            "hw.lcd.width=1080", "hw.ramSize=3072", "hw.cpu.ncore=4", "disk.dataPartition.size=32G", "hw.keyboard=yes", "hw.gpu.mode=host", "hw.initialOrientation=portrait", "target=android-34" })
            Assert.Contains(line + "\n", text);
        var arm = AndroidEmulator.Values(AndroidEmulator.Config(AndroidEmulator.Devices[2], Fourteen(arm64: true), true, 3, 4, 32, "swiftshader"));
        Assert.Equal(("arm64-v8a", "arm64", "landscape"), (arm["abi.type"], arm["hw.cpu.arch"], arm["hw.initialOrientation"]));
    }

    [Fact]
    public void ChangingKeepsWhatTheEmulatorAdded()
    {
        Assert.Equal(new Dictionary<string, string> { ["grpc.token"] = "a=b", ["grpc.port"] = "59459" }, AndroidEmulator.Values("grpc.token=a=b\n grpc.port = 59459\nnothing\n"));
        var changed = AndroidEmulator.Changing("hw.ramSize = 3072\nadded.by=emulator\n", new Dictionary<string, string> { ["hw.ramSize"] = "4096", ["new.key"] = "1" });
        Assert.Equal("hw.ramSize=4096\nadded.by=emulator\nnew.key=1\n", changed);
    }

    [Fact]
    public void SoundMicrophoneAndCamera()
    {
        string[] webcam = ["-camera-back", "webcam0", "-camera-front", "webcam0"];
        IReadOnlyList<string> Arguments(bool sound, bool microphone, bool camera) => AndroidEmulator.Media(sound, microphone, camera).Arguments;
        Assert.Empty(Arguments(true, false, false));
        Assert.Equal(["-no-audio"], Arguments(false, false, false));
        Assert.Equal(["-allow-host-audio"], Arguments(true, true, false));
        Assert.Equal(["-no-audio"], Arguments(false, true, false));   // no microphone without sound
        Assert.Equal(["-allow-host-audio", .. webcam], Arguments(true, true, true));

        // Turned on and off again, the file is as it was, and it never names the computer's camera.
        var old = AndroidEmulator.Config(AndroidEmulator.Devices[0], Fourteen(), false, 3, 4, 32, "host");
        var on = AndroidEmulator.Changing(old, AndroidEmulator.Media(true, true, true).Config);
        Assert.Equal("yes", AndroidEmulator.Values(on)["hw.audioInput"]);
        Assert.Equal("emulated", AndroidEmulator.Values(on)["hw.camera.back"]);
        Assert.Equal(old, AndroidEmulator.Changing(on, AndroidEmulator.Media(true, false, false).Config));
    }

    [Fact]
    public void CommandLineHasNoWindowAndAPasswordOnTheControlLine()
    {
        var quiet = AndroidEmulator.Media(false, false, false);
        Assert.Equal("-avd sparehost -ports 5556,5557 -no-window -no-snapshot -gpu host -grpc 41000 -grpc-use-token -no-metrics -no-location-ui -crash-report-mode never -no-audio",
            string.Join(' ', AndroidEmulator.Arguments(5556, 41000, "host", quiet, null)));
        Assert.Equal(["-no-audio", "-sdcard", "/home/a b/storage.img"], AndroidEmulator.Arguments(5554, 41000, "swiftshader", quiet, "/home/a b/storage.img").TakeLast(3));
    }

    [Fact]
    public void EachPhoneKeepsItsPort()
    {
        var none = new HashSet<int>();
        Assert.Equal(5554, AndroidEmulator.Port(null, none, _ => true));
        Assert.Equal(5558, AndroidEmulator.Port(5558, new HashSet<int> { 5554 }, _ => true));
        Assert.Equal(5556, AndroidEmulator.Port(null, new HashSet<int> { 5554 }, _ => true));   // another phone keeps 5554, even while it is off
        Assert.Equal(5556, AndroidEmulator.Port(5554, none, port => port != 5554));
        Assert.Null(AndroidEmulator.Port(null, none, _ => false));
        Assert.Equal("emulator-5554", AndroidEmulator.Serial(5554));
    }

    [Fact]
    public void TheEmulatorsOwnReason()
    {
        const string log = "INFO         | starting\nERROR: ld.so: object 'libStubXlib.so' cannot be preloaded\nFATAL        | Broken AVD system path.\nINFO         | bye\n";
        Assert.Equal("Broken AVD system path.", AndroidEmulator.LastWords(log));
        Assert.Equal("", AndroidEmulator.LastWords("ERROR: ld.so: harmless\n"));
    }

    [Theory]
    [InlineData("i915", "host,swiftshader")]
    [InlineData("amdgpu", "host,swiftshader")]
    [InlineData("nvidia", "host,swiftshader")]
    [InlineData("virtio-pci", "swiftshader")]
    [InlineData("vmwgfx", "swiftshader")]
    [InlineData("", "swiftshader")]
    public void OnlyARealGraphicsChipDraws(string driver, string expected) => Assert.Equal(expected, string.Join(',', AndroidHost.Graphics([driver])));

    [Fact]
    public void WhyAndroidCantRunHere()
    {
        HostInfo Host(bool arm64, bool linux = true) => new(arm64, linux, !linux, 16_000_000_000, 8);
        string? Problem(HostInfo host, bool own = false, bool adb = true, string? kvm = null) => AndroidKind.Problem(host, own, () => adb, () => kvm);
        Assert.Null(Problem(Host(false)));
        Assert.Null(Problem(Host(true), own: true));
        Assert.Contains("Google does not offer", Problem(Host(true)));
        Assert.Contains("apt install adb", Problem(Host(false), adb: false));
        Assert.Equal("no kvm", Problem(Host(false), kvm: "no kvm"));
        // The same on a Windows PC, where the setup brings adb along; and nowhere else.
        Assert.Null(Problem(Host(false, linux: false), adb: false));
        Assert.Equal("no hypervisor", Problem(Host(false, linux: false), kvm: "no hypervisor"));
        Assert.Contains("Google does not offer", Problem(Host(true, linux: false)));
        Assert.NotNull(Problem(new(false, false, false, 16_000_000_000, 8)));
    }

    [Fact]
    public void KeysAndText()
    {
        Assert.Equal(["GoHome", "GoBack", "AppSwitch", "Power"], new[] { KeyNames.Home, KeyNames.Back, KeyNames.Recents, KeyNames.Power }.Select(AndroidScreen.NameOf));
        Assert.Null(AndroidScreen.NameOf(30));   // a letter goes by its number
        Assert.True(AndroidScreen.IsTypeable("Hello, world!\n"));
        Assert.False(AndroidScreen.IsTypeable("héllo"));
        Assert.False(AndroidScreen.IsTypeable(new string('a', 1001)));
        Assert.Equal("input text 'two%swords' && input keyevent 66 && input text 'x'", AndroidScreen.TypingCommand("two words\nx"));
        // Nothing in a text can end the quotes and become a command of its own.
        Assert.Equal("input text 'a'\\'';%sreboot%s'\\''$(b)'", AndroidScreen.TypingCommand("a'; reboot '$(b)"));
        Assert.Equal("input text '5%' && input text 's'", AndroidScreen.TypingCommand("5%s"));
    }

    [Fact]
    public void APictureLeftBehindGoes()
    {
        var folder = Directory.CreateTempSubdirectory("sparehost-test").FullName;
        try
        {
            foreach (var name in new[] { "sparehost-1-emulator-5554.screen", "sparehost-1-emulator-5556.screen", "other" }) File.WriteAllText(Path.Combine(folder, name), "");
            Assert.EndsWith("-emulator-5554.screen", AndroidHost.PictureFile("emulator-5554", folder));
            Assert.Equal(["other", "sparehost-1-emulator-5556.screen"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void PicturesAreTurnedBlueFirst()
    {
        var from = Enumerable.Range(0, 24).Select(n => (byte)n).ToArray();
        var to = new byte[24];
        AndroidScreen.ToBlueFirst(from, to);
        for (var i = 0; i < 24; i += 4) Assert.Equal([from[i + 2], from[i + 1], from[i], from[i + 3]], to[i..(i + 4)]);
    }
}
