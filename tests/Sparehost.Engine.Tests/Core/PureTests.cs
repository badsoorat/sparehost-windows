using System.Buffers.Binary;
using System.IO.Compression;
using Sparehost.Engine;
using Xunit;

namespace Sparehost.Engine.Tests.Core;

public sealed class NameTests
{
    [Fact]
    public void Titles()
    {
        Assert.Equal("Ubuntu", new Machine { Name = "u", Os = GuestOS.Ubuntu }.Title);
        Assert.Equal("Windows 11", new Machine { Name = "w", Os = GuestOS.Windows }.Title);
        Assert.Equal("Android phone", new Machine { Name = "a", Os = GuestOS.Android, Device = "pixel_8" }.Title);
        Assert.Equal("Android tablet", new Machine { Name = "a", Os = GuestOS.Android, Device = "pixel_tablet" }.Title);
        Assert.Equal("Work", new Machine { Name = "u", Os = GuestOS.Ubuntu, DisplayName = "Work" }.Title);
        Assert.Equal("Ubuntu 26.04 LTS", new Machine { Name = "u", Os = GuestOS.Ubuntu, OsVersion = "26.04" }.VersionTitle);
        Assert.Equal("Android 14", new Machine { Name = "a", Os = GuestOS.Android, OsVersion = "14" }.VersionTitle);
        Assert.Equal("Windows 11 26H2", new Machine { Name = "w", Os = GuestOS.Windows, OsBuild = "26300.9457" }.VersionTitle);
        Assert.Null(new Machine { Name = "u", Os = GuestOS.Ubuntu }.VersionTitle);
        Assert.Equal("Ubuntu 25.10", UbuntuName.Full("25.10"));
        Assert.Equal("Ubuntu 25.04", UbuntuName.Full("25.04"));
        Assert.Equal("Ubuntu 26.04.1 LTS", UbuntuName.Full("26.04.1"));
        Assert.Equal("Windows 11", WindowsName.Full("99999.1"));
    }

    [Fact]
    public void NamesCountUp()
    {
        Assert.Equal("Ubuntu", NameMaker.Unique("Ubuntu", new HashSet<string>()));
        Assert.Equal("Ubuntu 2", NameMaker.Unique("Ubuntu", new HashSet<string> { "Ubuntu", "Ubuntu 3" }));
        Assert.Equal("Ubuntu 3", NameMaker.Unique("Ubuntu", new HashSet<string> { "Ubuntu", "Ubuntu 2" }));
        Assert.Equal("work-pc", NameMaker.Id("Work PC", new HashSet<string>()));
        Assert.Equal("work-pc-2", NameMaker.Id("Work PC!", new HashSet<string> { "work-pc" }));
        Assert.Equal("machine", NameMaker.Id("你好", new HashSet<string>()));
        Store.ValidateName(NameMaker.Id(new string('x', 90), new HashSet<string>()));
    }

    [Fact]
    public void RecentFirstThenNewestMade()
    {
        var now = DateTimeOffset.Now;
        HomeOrder.Entry[] entries =
        [
            new("a", "Alpha", now.AddHours(-1), null), new("b", "Beta", now, null), new("c", "Gamma", null, now.AddMinutes(-1)),
            new("e", "Echo", null, null), new("d", "Delta", null, null),
        ];
        Assert.Equal(["b", "c", "a", "d", "e"], HomeOrder.Sorted(entries).Select(entry => entry.Name));
    }

    [Fact]
    public void SummaryLine()
    {
        Assert.Equal("8 virtual machines · 152 GB · 149 GB free on this computer", HomeSummary.Line(8, 152_000_000_000, 149_400_000_000));
        Assert.Equal("1 virtual machine · 22 GB · 90 GB free on this computer", HomeSummary.Line(1, 22_000_000_000, 90_000_000_000));
        Assert.Equal("90 GB free on this computer", HomeSummary.Line(0, 0, 90_000_000_000));
        Assert.Equal("15 virtual machines · 282 GB · 2 running · 158 GB free on this computer", HomeSummary.Line(15, 282_000_000_000, 158_000_000_000, 2));
        Assert.Equal(["0.4 GB", "5 MB", "1 MB", "0 GB"], new long[] { 400_000_000, 5_200_000, 20_000, 0 }.Select(HomeSummary.Gb));
    }

    [Fact]
    public void UsedSpaceCountsWhatIsOnDisk()
    {
        using var home = new TestHome();
        File.WriteAllBytes(Path.Combine(home.Store.Root, "a.bin"), new byte[1_000_000]);
        using (var disk = File.Create(Path.Combine(home.Store.Root, "disk.img"))) { if (OperatingSystem.IsWindows()) Sparehost.Engine.Qemu.PcProcess.MakeSparse(disk.SafeFileHandle); disk.SetLength(1_000_000_000); }   // long, but empty
        Assert.InRange(DiskSpace.Used(home.Store.Root), 1_000_000, 100_000_000);
        Assert.True(DiskSpace.Free(Path.Combine(home.Store.Root, "not/there/yet")) > 0);
        Assert.Equal(0, DiskSpace.Used(Path.Combine(home.Store.Root, "nothing")));
    }
}

public sealed class ResourcePlanTests
{
    const long GiB = ResourcePlan.BytesPerGiB;
    static ResourcePlan Plan(ResourcePlan.Needs? needs = null, long host = 32, int cores = 10, int others = 0, long free = 500, long download = 0) =>
        new(needs ?? ResourcePlan.Ubuntu, host * GiB, cores, free * GiB, download * GiB, others);

    [Fact]
    public void StartingSizes()
    {
        var ubuntu = Plan();
        Assert.Equal((4, 4, 64, ResourcePlan.MemoryStatus.Ok), (ubuntu.MemoryGiB, ubuntu.Cores, ubuntu.DiskGiB, ubuntu.Memory));
        var windows = Plan(ResourcePlan.Windows);
        Assert.Equal((8, 4), (windows.MemoryGiB, windows.Cores));
        Assert.Equal(2, Plan(cores: 4).Cores);
        Assert.Equal(2, Plan(cores: 2).Cores);
        Assert.Equal(4, Plan(cores: 16).Cores);
    }

    [Fact]
    public void AllMachinesTogetherStayWithinTheirShare()
    {
        // 16 GB: all machines together get at most 9.6.
        var tight = Plan(ResourcePlan.Windows, host: 16, others: 4);
        Assert.Equal((5, ResourcePlan.MemoryStatus.Tight), (tight.MemoryGiB, tight.Memory));
        Assert.Equal("Memory is tight: it gets 5 GB so this computer keeps enough.", tight.MemoryWarning);
        var over = Plan(host: 16, others: 6);
        Assert.Equal((4, ResourcePlan.MemoryStatus.OverBudget), (over.MemoryGiB, over.Memory));
        Assert.Equal(ResourcePlan.MemoryStatus.NotEnoughMemory, Plan(host: 4).Memory);
        Assert.Null(Plan(host: 16, others: 4).MemoryWarning);
    }

    [Fact]
    public void Disk()
    {
        // Ubuntu wants 10 GB beside its download, 20 to be comfortable.
        Assert.Equal((ResourcePlan.DiskStatus.Ok, 0L), (Plan(free: 35, download: 15).Disk, Plan(free: 35, download: 15).MissingBytes));
        var low = Plan(free: 30, download: 15);
        Assert.Equal((ResourcePlan.DiskStatus.Low, 5 * GiB), (low.Disk, low.MissingBytes));
        Assert.Equal("Free about 6 GB more to be comfortable.", low.DiskWarning);
        Assert.Equal("Low", low.SpaceWord);
        var no = Plan(free: 20, download: 15);
        Assert.Equal((ResourcePlan.DiskStatus.NotEnough, 5 * GiB), (no.Disk, no.MissingBytes));
        Assert.Equal("Free at least 6 GB more to make it.", no.DiskWarning);
        var host = new HostInfo(false, true, false, 16 * GiB, 8);
        Assert.Null(ResourcePlan.DiskRefusal(GuestOS.Ubuntu, host, 10 * GiB, 0));
        Assert.Equal("Not enough disk space for another virtual machine: 9 GB free; free at least 2 GB more.", ResourcePlan.DiskRefusal(GuestOS.Ubuntu, host, 9 * GiB, 0));
    }

    [Fact]
    public void Words()
    {
        var plan = new ResourcePlan(ResourcePlan.Ubuntu, 16 * GiB, 8, 158_000_000_000, 18_000_000_000);
        Assert.Equal("4 GB memory, 4 cores, up to 64 GB disk. 158 GB free on this computer.", plan.Summary);
        // 18 GB to download and 10 GiB (10.7 GB) of room.
        Assert.Equal("Needs about 29 GB free to start · 158 GB free on this computer", plan.SpaceLine);
        Assert.Equal("Needs 29 GB · 158 GB available", plan.NeedLine);
        Assert.Equal("Enough", plan.SpaceWord);
        Assert.Null(plan.DiskWarning);
        Assert.Equal(28.7 / 158, plan.SpaceFraction, 2);
    }

    [Fact]
    public void ChangingMemoryLater()
    {
        Assert.Equal([4, 6, 8, 10, 12], ResourcePlan.MemoryChoices(GuestOS.Ubuntu, 16 * GiB, 4));
        Assert.Equal([4, 5, 6, 8, 10, 12], ResourcePlan.MemoryChoices(GuestOS.Ubuntu, 16 * GiB, 5));
        Assert.Equal([4], ResourcePlan.MemoryChoices(GuestOS.Ubuntu, 8 * GiB, 4));
        Assert.Equal((4, 32), ResourcePlan.MemoryRange(GuestOS.Windows, 36 * GiB));
        Assert.Equal((4, 12), ResourcePlan.MemoryRange(GuestOS.Ubuntu, 16_500_000_000));   // Linux on a 16 GB computer
        Assert.Equal((2, 8), ResourcePlan.MemoryRange(GuestOS.Android, 16 * GiB));
        var host = new HostInfo(false, true, false, 16 * GiB, 8);
        Assert.Equal(8, ResourcePlan.RecommendedMemory(GuestOS.Windows, host));
        Assert.Equal(3, ResourcePlan.RecommendedMemory(GuestOS.Android, host));
        Assert.Null(ResourcePlan.MemoryCaution(8, 16 * GiB));
        Assert.Equal("This computer keeps 4 GB for itself, so it may slow down while this runs.", ResourcePlan.MemoryCaution(12, 16 * GiB));
        Assert.Equal("“u” can have 4 to 12 GB on this computer, which keeps 4 GB for itself.", ResourcePlan.MemoryRefusal(new Machine { Name = "u", Os = GuestOS.Ubuntu }, 13, 16 * GiB));
    }

    [Fact]
    public void StorageOnlyGoesUp()
    {
        const long free = 200_000_000_000;
        Assert.Null(ResourcePlan.StorageRefusal(GuestOS.Ubuntu, 96, 64, free));
        Assert.Null(ResourcePlan.StorageRefusal(GuestOS.Ubuntu, 64, 64, 0));
        Assert.Equal("Its storage can't go below 64 GB, the size it has. For less, make a new one.", ResourcePlan.StorageRefusal(GuestOS.Ubuntu, 40, 64, free));
        Assert.Equal("Windows 11 needs at least 64 GB.", ResourcePlan.StorageRefusal(GuestOS.Windows, 40, 64, free));
        Assert.Equal("This computer doesn't have enough free disk space for that.", ResourcePlan.StorageRefusal(GuestOS.Ubuntu, 512, 64, free));
        Assert.Equal(64, ResourcePlan.RaisedSizes(GuestOS.Ubuntu, 64, free)[0]);
        Assert.Equal([64], ResourcePlan.RaisedSizes(GuestOS.Windows, 64, 1_000_000_000));
        Assert.Contains(64, ResourcePlan.NewSizes(GuestOS.Ubuntu, 1_000_000_000));
        Assert.DoesNotContain(32, ResourcePlan.NewSizes(GuestOS.Windows, free));
    }
}

public sealed class SettingsCatalogTests
{
    [Fact]
    public void EveryKindHasItsOwn()
    {
        Assert.Equal(["clipboard", "sound", "microphone", "passwordless", "awake", "memory", "storage"], SettingsCatalog.Of(GuestOS.Ubuntu).Select(setting => setting.Name));
        Assert.Equal(["clipboard", "sound", "microphone", "camera", "memory", "storage"], SettingsCatalog.Of(GuestOS.Android).Select(setting => setting.Name));
        Assert.Equal(["clipboard", "memory"], SettingsCatalog.Of(GuestOS.IOS).Select(setting => setting.Name));
        Assert.False(SettingsCatalog.Of(GuestOS.Ubuntu).Single(setting => setting.Name == "microphone").Fallback);
        Assert.False(SettingsCatalog.Of(GuestOS.Windows).Single(setting => setting.Name == "microphone").Fallback);
        Assert.Equal("androidCamera", SettingsCatalog.Of(GuestOS.Android).Single(setting => setting.Name == "camera").Key);
        Assert.Contains("only for a virtual Mac", SettingsCatalog.Refusal("mute", GuestOS.Windows));
    }

    [Fact]
    public void Words()
    {
        var (name, setting, value) = SettingsCatalog.ParseSet(["vm1", "Sound", "YES"]);
        Assert.Equal(("vm1", "sound", "on"), (name, setting.Name, value));
        Assert.Equal((null, "off"), (SettingsCatalog.ParseSet(["check-updates", "0"]).Machine, SettingsCatalog.ParseSet(["check-updates", "0"]).Value));
        Assert.Equal("8", SettingsCatalog.ParseSet(["vm1", "memory", "8 GB"]).Value);
        string Refused(params string[] words) => Assert.Throws<Failure>(() => SettingsCatalog.ParseSet(words)).Message;
        Assert.Equal("sound takes on or off", Refused("vm1", "sound", "loud"));
        Assert.Equal("memory takes a whole number of GB, such as 8", Refused("vm1", "memory", "-8"));
        Assert.StartsWith("Unknown setting 'colour'. Settings: clipboard", Refused("vm1", "colour", "on"));
        Assert.StartsWith("Unknown Sparehost setting 'sound'. Settings: toolbar", Refused("sound", "on"));
        Assert.StartsWith("Usage: sparehost set", Refused("sound"));
    }
}

public sealed class SetupProgressTests
{
    static CreateRequest Ubuntu => new("u", GuestOS.Ubuntu) { Version = "26.04" };

    [Fact]
    public void Download()
    {
        var progress = new SetupProgress(Ubuntu);
        Assert.Equal("Starting…", progress.State.Status);
        Assert.True(progress.Read(Say.Finding("Ubuntu 26.04")));
        Assert.Equal("Asking Canonical for Ubuntu 26.04 LTS…", progress.State.Status);
        Assert.True(progress.Read(Say.Downloading("Ubuntu", 500_000_000, 940_000_000)));
        Assert.Equal(new SetupState("Step 1 of 2: downloading Ubuntu 26.04 LTS from Canonical", 53, "0.5 GB of 0.9 GB · 53%", null, false), progress.State);
        Assert.False(progress.Read(Say.Downloading("Ubuntu", 500_000_000, 940_000_000)));
        Assert.True(progress.Read(Say.Checking("Ubuntu disk")));
        Assert.Equal("Checking the download…", progress.State.Status);
    }

    [Fact]
    public void InstallAndEnd()
    {
        var progress = new SetupProgress(Ubuntu);
        progress.Read("Installing Ubuntu 26.04 in “u”: 4 cores, 4 GB memory.");
        Assert.Equal(("Step 2 of 2: adding Ubuntu's desktop", (int?)0), (progress.State.Status, progress.State.Percent));
        progress.Read(Say.Installing("Ubuntu", 41));
        Assert.Equal((41, "41% done"), (progress.State.Percent, progress.State.Amount));
        progress.Read(Say.Installed("Ubuntu"));
        Assert.Equal("Ubuntu 26.04 LTS is installed. Starting it…", progress.State.Status);
        progress.Finish(null);
        Assert.True(progress.State.Finished);
        Assert.False(progress.Read("sparehost: It broke."));
        Assert.Equal("It broke.", progress.LastError);
        Assert.False(progress.Read("something else"));
    }

    [Fact]
    public void OtherSystems()
    {
        var windows = new SetupProgress(new CreateRequest("w", GuestOS.Windows));
        windows.Read(Say.Installing("Windows", 12));
        Assert.Equal(("Step 2 of 2: installing Windows 11", "12% installed"), (windows.State.Status, windows.State.Amount));
        var android = new SetupProgress(new CreateRequest("a", GuestOS.Android) { Version = "14" });
        android.Read(Say.Downloading("Android", 1, 2));
        Assert.Equal("Step 1 of 2: downloading Android 14 from Google", android.State.Status);
        android.Read(Say.Installing("Android"));
        Assert.Equal(("Step 2 of 2: installing Android 14…", (int?)null), (android.State.Status, android.State.Percent));
    }
}

public sealed class KeyNameTests
{
    [Theory]
    [InlineData("return", new[] { 28 })]
    [InlineData("a", new[] { 30 })]
    [InlineData("M", new[] { 50 })]
    [InlineData("p", new[] { 25 })]
    [InlineData("0", new[] { 11 })]
    [InlineData("9", new[] { 10 })]
    [InlineData("f1", new[] { 59 })]
    [InlineData("f10", new[] { 68 })]
    [InlineData("f12", new[] { 88 })]
    [InlineData("super", new[] { 125 })]
    [InlineData("ctrl+alt+t", new[] { 29, 56, 20 })]
    [InlineData("cmd+shift+space", new[] { 125, 42, 57 })]
    [InlineData("ctrl+alt+delete", new[] { 29, 56, 111 })]
    [InlineData("backspace", new[] { 14 })]
    public void OnADesktop(string chord, int[] codes) => Assert.Equal(codes, KeyNames.Parse(chord, GuestOS.Ubuntu));

    [Fact]
    public void OnAPhone()
    {
        Assert.Equal([172], KeyNames.Parse("Home", GuestOS.Android));
        Assert.Equal([158], KeyNames.Parse("back", GuestOS.Android));
        Assert.Equal([14], KeyNames.Parse("delete", GuestOS.Android));
        Assert.Equal([102], KeyNames.Parse("home", GuestOS.Ubuntu));
        Assert.StartsWith("Unknown key: ctrl+a. Keys: ", Assert.Throws<Failure>(() => KeyNames.Parse("ctrl+a", GuestOS.Android)).Message);
    }

    [Fact]
    public void Refusals()
    {
        Assert.Equal("Unknown modifier: hyper", Assert.Throws<Failure>(() => KeyNames.Parse("hyper+a", GuestOS.Ubuntu)).Message);
        Assert.StartsWith("Unknown key: ctrl+nokey", Assert.Throws<Failure>(() => KeyNames.Parse("ctrl+nokey", GuestOS.Ubuntu)).Message);
        Assert.Throws<Failure>(() => KeyNames.Parse("", GuestOS.Ubuntu));
    }
}

public sealed class PngTests
{
    /// <summary>A small PNG reader for what Png writes: 8-bit red, green, blue with row filters None, Sub and Up.</summary>
    internal static (int Width, int Height, byte[] Rgb) Decode(byte[] file)
    {
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10], file[..8]);
        int width = 0, height = 0;
        var packed = new MemoryStream();
        for (var at = 8; at < file.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            var kind = System.Text.Encoding.ASCII.GetString(file, at + 4, 4);
            var data = file.AsSpan(at + 8, length);
            Assert.Equal(Crc(file.AsSpan(at + 4, length + 4)), BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at + 8 + length)));
            if (kind == "IHDR") { width = BinaryPrimitives.ReadInt32BigEndian(data); height = BinaryPrimitives.ReadInt32BigEndian(data[4..]); Assert.Equal([8, 2, 0, 0, 0], data[8..].ToArray()); }
            if (kind == "IDAT") packed.Write(data);
            at += 12 + length;
        }
        packed.Position = 0;
        using var zip = new ZLibStream(packed, CompressionMode.Decompress);
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            var filter = zip.ReadByte();
            var row = rgb.AsSpan(y * width * 3, width * 3);
            zip.ReadExactly(row);
            for (var i = 0; i < row.Length; i++)
                row[i] += filter switch { 1 => i < 3 ? (byte)0 : row[i - 3], 2 => y == 0 ? (byte)0 : rgb[(y - 1) * width * 3 + i], 0 => 0, _ => throw new Exception("filter") };
        }
        Assert.Equal(-1, zip.ReadByte());
        return (width, height, rgb);
    }

    /// <summary>Bit by bit, not with the table under test.</summary>
    static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data) { crc ^= value; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1; }
        return ~crc;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 5)]
    [InlineData(300, 200)]
    public void RoundTrip(int width, int height)
    {
        var picture = FakeScreen.Picture(width, height);
        var (wide, high, rgb) = Decode(Png.Encode(picture, width, height));
        Assert.Equal((width, height), (wide, high));
        for (var i = 0; i < width * height; i++) Assert.Equal((picture[i * 4 + 2], picture[i * 4 + 1], picture[i * 4]), (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]));
    }

    [Fact]
    public void Shrinking()
    {
        var (small, width, height) = Png.Shrink(FakeScreen.Picture(1000, 600), 1000, 600, 640);
        Assert.Equal((640, 384, 640 * 384 * 4), (width, height, small.Length));
        byte[] two = [10, 20, 30, 0, 30, 40, 50, 0];
        Assert.Equal([20, 30, 40, 0], Png.Shrink(two, 2, 1, 1).Picture);
        Assert.Equal(two, Png.Shrink(two, 2, 1, 640).Picture);
        Assert.Throws<ArgumentException>(() => Png.Encode(two, 3, 1));
    }
}

public sealed class DriveTests
{
    static readonly Machine Ubuntu = new() { Name = "u", Os = GuestOS.Ubuntu }, Phone = new() { Name = "a", Os = GuestOS.Android };

    static async Task<List<string>> Do(Machine machine, string verb, params (string, string)[] arguments)
    {
        var calls = new List<string>();
        await GuestDrive.RunAsync(verb, arguments.ToDictionary(pair => pair.Item1, pair => pair.Item2), new FakeScreen(machine.IsPhone, calls.Add), machine, "");
        return calls;
    }

    [Fact]
    public void Notches() => Assert.Equal([0, 1, -1, 1, 2, -8, 25], new[] { 0, 1, -1, 40, 60, -300, 1000 }.Select(GuestDrive.Notches));

    [Fact]
    public async Task Clicks()
    {
        Assert.Equal(["pointer 5 6 None", "pointer 5 6 Left", "pointer 5 6 None"], await Do(Ubuntu, "click", ("x", "5"), ("y", "6")));
        Assert.Equal(2, (await Do(Ubuntu, "click", ("x", "5"), ("y", "6"), ("double", "true"), ("button", "right"))).Count(call => call.EndsWith("Right")));
        Assert.Equal(["pointer 5 6 Left", "pointer 5 6 None"], await Do(Phone, "click", ("x", "5"), ("y", "6")));
        Assert.Equal("Invalid x; expected 0...999", (await Assert.ThrowsAsync<Failure>(() => Do(Ubuntu, "click", ("x", "1000"), ("y", "6")))).Message);
        await Assert.ThrowsAsync<Failure>(() => Do(Phone, "move", ("x", "5"), ("y", "6")));
    }

    [Fact]
    public async Task ScrollsDownForNegative()
    {
        Assert.Equal(Enumerable.Repeat("scroll 0 1", 8), await Do(Ubuntu, "scroll", ("dy", "-300")));
        Assert.Equal(["pointer 9 9 None", "scroll 0 -1", "scroll -1 0", "scroll -1 0"], await Do(Ubuntu, "scroll", ("dy", "40"), ("dx", "80"), ("x", "9"), ("y", "9")));
        var swipe = await Do(Phone, "scroll", ("dy", "-100"));
        Assert.Equal(("pointer 500 300 Left", "pointer 500 100 None"), (swipe[0], swipe[^1]));
    }

    [Fact]
    public async Task DragsKeysAndText()
    {
        var drag = await Do(Ubuntu, "drag", ("x", "10"), ("y", "10"), ("x2", "100"), ("y2", "50"));
        Assert.Equal(("pointer 10 10 None", "pointer 10 10 Left", "pointer 100 50 Left", "pointer 100 50 None"), (drag[0], drag[1], drag[^2], drag[^1]));
        Assert.Equal(["key 29 down", "key 30 down", "key 30 up", "key 29 up"], await Do(Ubuntu, "key", ("key", "ctrl+a")));
        Assert.Equal(["type Hello"], await Do(Ubuntu, "type", ("text", "Hello")));
        Assert.Equal("Provide text (maximum 32 KiB)", (await Assert.ThrowsAsync<Failure>(() => Do(Ubuntu, "type", ("text", new string('é', 17000))))).Message);
    }
}

public sealed class CreateArgumentsTests
{
    static readonly HostInfo Host = new(false, true, false, 16 * ResourcePlan.BytesPerGiB, 8);

    [Fact]
    public void ThereAndBack()
    {
        CreateRequest[] all =
        [
            new("u", GuestOS.Ubuntu) { DisplayName = "Work PC", Version = "26.04", Cpus = 2, MemoryGiB = 6, DiskGiB = 96, Width = 1280, Height = 800, KeepInstaller = true },
            new("w", GuestOS.Windows) { IsoPath = Path.GetFullPath("/tmp/Windows 11.iso"), Offline = true },
            new("w2", GuestOS.Windows) { IsoUrl = "https://example.com/a.iso" },
            new("a", GuestOS.Android) { Device = "Pixel 8", Version = "14", MemoryGiB = 3, DiskGiB = 16 },
        ];
        foreach (var request in all) Assert.Equal(request, CreateArguments.Parse(CreateArguments.Of(request), Host));
    }

    [Fact]
    public void Refusals()
    {
        string Refused(params string[] words) => Assert.Throws<Failure>(() => CreateArguments.Parse(words, Host)).Message;
        Assert.Equal("Duplicate option: --memory", Refused("u", "--ubuntu", "--memory", "4", "--memory", "5"));
        Assert.Equal("Missing value for --memory", Refused("u", "--ubuntu", "--memory", "--disk", "5"));
        Assert.Equal("Unknown option: --offline", Refused("u", "--ubuntu", "--offline"));
        Assert.Equal("--memory must be in 4...16", Refused("u", "--ubuntu", "--memory", "2"));
        Assert.Equal("--disk must be in 64...2048", Refused("w", "--windows", "--iso", "x.iso", "--disk", "40"));
        Assert.Equal("Expected one VM name", Refused("u", "v", "--ubuntu"));
        Assert.StartsWith("Provide --iso", Refused("w", "--windows"));
        Assert.Equal(Kinds.For(GuestOS.IOS).Unavailable(Host with { IsArm64 = true }), Assert.Throws<Failure>(() => CreateArguments.Parse(["i", "--ios", "--device", "iPhone 17"], Host with { IsArm64 = true })).Message);
        Assert.Equal(Kinds.For(GuestOS.MacOS).Unavailable(Host with { IsArm64 = true }), Assert.Throws<Failure>(() => CreateArguments.Parse(["m", "--macos"], Host with { IsArm64 = true })).Message);
        Assert.StartsWith("Say which system the new machine gets: --ubuntu, --windows, --android, --macos or --ios.", Refused("m"));
    }
}
