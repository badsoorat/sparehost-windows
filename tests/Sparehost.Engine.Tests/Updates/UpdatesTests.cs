using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sparehost.Engine;
using Xunit;

namespace Sparehost.Engine.Tests.Updates;

public class VersionTests
{
    [Theory]
    [InlineData("1.2.4", "1.2.3", 1)]
    [InlineData("1.2.3.4", "1.2.3", 1)]
    [InlineData("1.2.3.4", "1.2.4", -1)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("0.1.0", "0.1.0", 0)]
    [InlineData("0.1.0", "0.1.0.0", 0)]
    public void Compares(string a, string b, int expected)
    {
        Assert.Equal(expected, UpdateVersion.Compare(a, b));
        Assert.Equal(-expected, UpdateVersion.Compare(b, a));
    }

    [Theory]
    [InlineData("1.2")] [InlineData("1.2.3.4.5")] [InlineData("1.2.x")] [InlineData("1.2.3 ")] [InlineData("1.2.3\n")] [InlineData("01.2.3")] [InlineData("../1.2.3")] [InlineData("")] [InlineData(null)]
    public void RefusesOthers(string? text) => Assert.False(UpdateVersion.IsValid(text));

    [Fact] public void KnowsItsOwn() => Assert.True(UpdateVersion.IsValid(UpdateVersion.Running));
}

public class FeedTests
{
    static string Json(string version = "0.1.1", string url = "https://example.com/a.deb", long size = 10, string? sum = null, string? signature = null, int format = 1) =>
        JsonSerializer.Serialize(new { format, version, notes = new[] { "One" }, packages = new { arm64 = new { url, size, sha256 = sum ?? new string('A', 64), signature = signature ?? Convert.ToBase64String(new byte[64]) } } });

    [Fact]
    public void Reads()
    {
        var feed = UpdateFeed.Parse(Json());
        Assert.Equal(("0.1.1", "One"), (feed.Version, feed.Notes.Single()));
        Assert.Equal((10, new string('a', 64)), (feed.Packages["arm64"].Size, feed.Packages["arm64"].Sha256));
    }

    [Fact]
    public void RefusesWhatIsNotOne()
    {
        string[] bad = ["", "[]", "{}", "null", "<html>", Json(version: "1"), Json(url: "a.deb"), Json(size: 0), Json(size: UpdateFeed.MostBytes + 1), Json(sum: "ab"),
            Json(sum: new string('g', 64)), Json(signature: "AAAA"), Json(signature: Convert.ToBase64String(new byte[65])), Json(signature: "?"), Json(format: 2), """{"format":1,"version":"0.1.1","packages":{"arm64":null}}"""];
        foreach (var json in bad) Assert.Throws<Failure>(() => UpdateFeed.Parse(json));
    }

    [Theory]
    [InlineData("https://github.com/x", "https://elsewhere.example/a.deb", true)]
    [InlineData("https://github.com/x", "http://github.com/a.deb", false)]
    [InlineData("https://github.com/x", "http://127.0.0.1/a.deb", false)]
    [InlineData("https://github.com/x", "file:///etc/passwd", false)]
    [InlineData("http://127.0.0.1:8000/x", "http://127.0.0.1:8000/a.deb", true)]
    [InlineData("http://127.0.0.1:8000/x", "http://example.com/a.deb", false)]
    [InlineData("file:///tmp/x", "file:///tmp/a.deb", true)]
    public void OnlyHttpsUnlessTheFeedIsHere(string feed, string address, bool allowed) => Assert.Equal(allowed, new UpdateSource(feed).Allows(new Uri(address)));

    [Theory] [InlineData("http://example.com/update.json")] [InlineData("ftp://example.com/x")] [InlineData("update.json")]
    public void RefusesAPlainFeed(string feed) => Assert.Throws<Failure>(() => new UpdateSource(feed));
}

public sealed class UpdaterTests : IDisposable
{
    sealed class FakeInstaller : IUpdateInstaller
    {
        public string? Refusal { get; set; }
        public string Architecture => "arm64";
        public string FileName(string version) => $"sparehost_{version}_arm64.deb";
        public Failure? Bad;
        public List<string> Started = [];
        public Task CheckAsync(string package, string signature, string version, CancellationToken cancel)
        {
            Assert.Equal(64, new FileInfo(signature).Length);
            return Bad is { } bad ? Task.FromException(bad) : Task.CompletedTask;
        }
        public void Start(string package, string signature, string log) => Started.Add(Path.GetFileName(package));
    }

    readonly Store store = new(Path.Combine(Path.GetTempPath(), $"sparehost-test-{Guid.NewGuid():N}"));
    readonly string web;
    readonly AppSettings settings;
    readonly FakeInstaller installer = new();
    readonly Updater updater;
    readonly byte[] package = RandomNumberGenerator.GetBytes(300_000);
    string feed;

    public UpdaterTests()
    {
        store.Prepare();
        web = Directory.CreateDirectory(Path.Combine(store.Root, "web")).FullName;
        feed = new Uri(Path.Combine(web, "update.json")).AbsoluteUri;
        settings = new AppSettings(store);
        updater = Make("0.1.0");
    }
    public void Dispose() { updater.Dispose(); settings.Dispose(); Directory.Delete(store.Root, recursive: true); }

    Updater Make(string running) => new(store, settings, installer, () => new UpdateSource(feed), running);
    string Kept(string name) => Path.Combine(store.CacheFolder, "updates", name);

    void Publish(string version, byte[]? bytes = null, string? url = null, long? size = null)
    {
        var file = Path.Combine(web, $"{version}.deb");
        File.WriteAllBytes(file, bytes ?? package);
        File.WriteAllText(Path.Combine(web, "update.json"), JsonSerializer.Serialize(new
        {
            format = 1, version, notes = new[] { "First", "Second" },
            packages = new { arm64 = new { url = url ?? new Uri(file).AbsoluteUri, size = size ?? package.Length, sha256 = Convert.ToHexString(SHA256.HashData(package)), signature = Convert.ToBase64String(new byte[64]) } },
        }));
    }

    [Fact]
    public async Task DownloadsAndInstallsAtQuit()
    {
        Assert.Equal(UpdateStage.NotChecked, updater.State.Stage);
        Assert.NotNull(updater.InstallAtQuit());
        using var fresh = Make("0.1.0");
        Publish("0.1.1");
        var seen = new List<UpdateStage>();
        fresh.Changed += () => { lock (seen) seen.Add(fresh.State.Stage); };
        await fresh.CheckNowAsync();
        lock (seen) { Assert.Contains(UpdateStage.Checking, seen); Assert.Contains(UpdateStage.Downloading, seen); }
        Assert.Equal((UpdateStage.Ready, "0.1.1", "Version 0.1.1 will be installed when you quit Sparehost."), (fresh.State.Stage, fresh.State.Version, fresh.State.Text));
        Assert.Equal(["First", "Second"], fresh.Notes);
        Assert.Equal(package, File.ReadAllBytes(Kept("sparehost_0.1.1_arm64.deb")));
        Assert.Null(fresh.InstallAtQuit());
        Assert.Equal(["sparehost_0.1.1_arm64.deb"], installer.Started);

        // The new version starts: it tells once what is new, and has nothing waiting.
        using var after = Make("0.1.1");
        Assert.Equal(UpdateStage.UpToDate, after.State.Stage);
        Assert.Equal(("0.1.1", 2), after.TakeNews() is { } news ? (news.Version, news.Notes.Count) : default);
        Assert.Null(after.TakeNews());
        await after.CheckNowAsync();
        Assert.False(File.Exists(Kept("sparehost_0.1.1_arm64.deb")));
    }

    [Fact]
    public async Task SaysUpToDateForTheSameAndAnOlderVersion()
    {
        foreach (var version in new[] { "0.1.0", "0.0.9" })
        {
            Publish(version);
            await updater.CheckNowAsync();
            Assert.Equal(UpdateStage.UpToDate, updater.State.Stage);
            Assert.StartsWith("Sparehost 0.1.0 is the newest version. Last checked today at ", updater.Status);
        }
    }

    [Fact]
    public async Task OnlyOffersWhenItDoesNotInstallByItself()
    {
        settings.InstallUpdates = false;
        Publish("0.1.1");
        await updater.CheckAsync();
        Assert.False(updater.Checking);
        Assert.Equal((UpdateStage.Available, "Version 0.1.1 is available. Check again to get it."), (updater.State.Stage, updater.Status));
        Assert.False(File.Exists(Kept("sparehost_0.1.1_arm64.deb")));
        await updater.CheckAsync();
        Assert.Equal(UpdateStage.Ready, updater.State.Stage);
        Assert.Null(updater.InstallAtQuit());
    }

    [Fact]
    public async Task ADownloadedOneWaitsWhenTheSwitchIsTurnedOff()
    {
        Publish("0.1.1");
        await updater.CheckNowAsync();
        settings.InstallUpdates = false;
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        Assert.NotNull(updater.InstallAtQuit());
        Assert.Empty(installer.Started);
    }

    [Fact]
    public async Task ATakenBackVersionIsForgotten()
    {
        Publish("0.1.1");
        await updater.CheckNowAsync();
        Publish("0.1.0");
        await updater.CheckNowAsync();
        Assert.Equal(UpdateStage.UpToDate, updater.State.Stage);
        Assert.NotNull(updater.InstallAtQuit());
        Assert.False(File.Exists(Kept("sparehost_0.1.1_arm64.deb")));
    }

    [Fact]
    public async Task RefusesDamagedAndUnsigned()
    {
        var damaged = package.ToArray();
        damaged[1000] ^= 1;
        Publish("0.1.1", damaged);
        Assert.Contains("damaged", (await Assert.ThrowsAsync<Failure>(() => updater.CheckNowAsync())).Message);
        Assert.Equal(UpdateStage.Failed, updater.State.Stage);
        Publish("0.1.1", size: package.Length - 5);
        Assert.Contains("more than it should", (await Assert.ThrowsAsync<Failure>(() => updater.CheckNowAsync())).Message);
        Publish("0.1.1", package[..1000]);
        Assert.Contains("ended early", (await Assert.ThrowsAsync<Failure>(() => updater.CheckNowAsync())).Message);
        Publish("0.1.1");
        installer.Bad = new Failure("not signed.");
        await Assert.ThrowsAsync<Failure>(() => updater.CheckNowAsync());
        Assert.Equal("not signed.", updater.State.Text);
        Assert.Empty(Directory.GetFiles(Path.Combine(store.CacheFolder, "updates"), "sparehost*"));
        Assert.NotNull(updater.InstallAtQuit());
    }

    [Fact]
    public async Task WaitsWhileAMachineIsOnOrBeingMade()
    {
        Publish("0.1.1");
        await updater.CheckNowAsync();
        store.Save(new Machine { Name = "one", Installed = true });
        using (FileLock.Take(store.RuntimeLock("one"))) Assert.Contains("“one” is on", updater.InstallAtQuit());
        using (FileLock.Take(store.SetupLock("two"))) Assert.Contains("being set up", updater.InstallAtQuit());
        Assert.Empty(installer.Started);
        Assert.Null(updater.InstallAtQuit());
    }

    [Theory]
    [InlineData("exit 0", UpdateStage.Ready, "")]
    [InlineData("install-update: Sparehost is still running.\nexit 75", UpdateStage.Ready, "")]
    [InlineData("install-update: Not newer.\nexit 1", UpdateStage.Failed, "Version 0.1.1 couldn't be installed: Not newer.")]
    [InlineData("Error executing command\nexit 127", UpdateStage.Failed, "Version 0.1.1 couldn't be installed: only the person at this computer's own screen can do that.")]
    public async Task SaysWhyTheLastTryFailed(string log, UpdateStage stage, string text)
    {
        Publish("0.1.1");
        await updater.CheckNowAsync();
        File.WriteAllText(Kept("install-0.1.1.log"), log + "\n");
        Assert.Equal(stage, updater.State.Stage);
        if (text.Length > 0) Assert.Equal(text, updater.State.Text);
        await updater.CheckNowAsync();   // asked again: another try
        Assert.Equal(UpdateStage.Ready, updater.State.Stage);
    }

    [Fact]
    public async Task LooksOnceADay()
    {
        Publish("0.1.1");
        var time = DateTimeOffset.UtcNow;
        settings.CheckUpdates = false;
        await updater.LookIfDueAsync(time);
        Assert.Null(updater.LastCheck);
        settings.CheckUpdates = true;
        await updater.LookIfDueAsync(time);
        Assert.Equal(UpdateStage.Ready, updater.State.Stage);
        settings.LastCheck = time;
        Publish("0.1.2");
        await updater.LookIfDueAsync(time.AddHours(23));
        Assert.Equal("0.1.1", updater.State.Version);
        await updater.LookIfDueAsync(time.AddHours(25));
        Assert.Equal("0.1.2", updater.State.Version);
    }

    [Fact]
    public async Task IsQuietAboutNoNetworkWhenNobodyAsked()
    {
        var time = DateTimeOffset.UtcNow;
        await updater.LookIfDueAsync(time);   // there is no feed file
        Assert.Equal(UpdateStage.NotChecked, updater.State.Stage);
        Publish("0.1.1");
        await updater.LookIfDueAsync(time.AddMinutes(30));
        Assert.Equal(UpdateStage.NotChecked, updater.State.Stage);
        await updater.LookIfDueAsync(time.AddMinutes(61));
        Assert.Equal(UpdateStage.Ready, updater.State.Stage);
    }

    [Fact]
    public async Task ACopyWithoutItsPackageSaysSo()
    {
        installer.Refusal = "Not from its package.";
        Assert.Equal((UpdateStage.Unavailable, "Not from its package."), (updater.State.Stage, updater.State.Text));
        await Assert.ThrowsAsync<Failure>(() => updater.CheckNowAsync());
        Assert.Equal("Not from its package.", updater.InstallAtQuit());
    }

    /// <summary>A web server on this computer that can cut a download short and sends one on to another address.</summary>
    [Fact]
    public async Task ContinuesAStoppedDownload()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var home = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        Publish("0.1.1", url: home + "/moved");
        var json = File.ReadAllBytes(Path.Combine(web, "update.json"));
        var asked = new List<string>();
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient caller;
                try { caller = await server.AcceptTcpClientAsync(); } catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException) { return; }
                using (caller)
                {
                    var stream = caller.GetStream();
                    var reader = new StreamReader(stream);
                    var first = await reader.ReadLineAsync() ?? "";
                    long from = 0;
                    while (await reader.ReadLineAsync() is { Length: > 0 } line) if (line.StartsWith("Range: bytes=", StringComparison.Ordinal)) from = long.Parse(line["Range: bytes=".Length..].TrimEnd('-'));
                    var path = first.Split(' ')[1];
                    asked.Add($"{path} {from}");
                    async Task Say(string head, byte[] body) { await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {head}\r\nConnection: close\r\n\r\n")); await stream.WriteAsync(body); }
                    if (path == "/update.json") await Say($"200 OK\r\nContent-Length: {json.Length}", json);
                    else if (path == "/moved") await Say("302 Found\r\nLocation: /real\r\nContent-Length: 0", []);
                    else if (from == 0) await Say($"200 OK\r\nContent-Length: {package.Length}", package[..100_000]);
                    else await Say($"206 Partial Content\r\nContent-Range: bytes {from}-{package.Length - 1}/{package.Length}\r\nContent-Length: {package.Length - from}", package[(int)from..]);
                }
            }
        });
        feed = home + "/update.json";
        Assert.Contains("Try again to continue it", (await Assert.ThrowsAsync<Failure>(() => updater.CheckNowAsync())).Message);
        await updater.CheckNowAsync();
        Assert.Equal(UpdateStage.Ready, updater.State.Stage);
        Assert.Equal(package, File.ReadAllBytes(Kept("sparehost_0.1.1_arm64.deb")));
        Assert.Contains("/real 100000", asked);
        server.Stop();
        await serving;
    }

    [Fact]
    public void SaysWhenInPlainWords()
    {
        var now = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal("today at 08:05", Updater.When(now.AddMinutes(-55), now));
        Assert.Equal("yesterday at 23:00", Updater.When(now.AddHours(-10), now));
        Assert.Equal("20 Dec 2026", Updater.When(now.AddDays(-9), now));
    }
}

/// <summary>The real check, with openssl and dpkg-deb, on a small package signed with a key made here.</summary>
public sealed class DebInstallerTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("sparehost-test-").FullName;
    public void Dispose() => Directory.Delete(folder, recursive: true);

    string At(string name) => Path.Combine(folder, name);
    static void Run(string program, params string[] arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    string Package(string name, string version, string architecture)
    {
        var file = At($"{name}-{version}-{architecture}.deb");
        Directory.CreateDirectory(At("tree/DEBIAN"));
        File.WriteAllText(At("tree/DEBIAN/control"), $"Package: {name}\nVersion: {version}\nArchitecture: {architecture}\nMaintainer: a <a@example.com>\nDescription: a test\n");
        Run("dpkg-deb", "--root-owner-group", "--build", At("tree"), file);
        Run("openssl", "pkeyutl", "-sign", "-inkey", At("key"), "-rawin", "-in", file, "-out", file + ".sig");
        return file;
    }

    [Fact]
    public async Task AcceptsOnlyTheRightSignedPackage()
    {
        if (!File.Exists("/usr/bin/dpkg-deb") || !File.Exists("/usr/bin/openssl")) return;   // not Ubuntu: it is never used there
        Run("openssl", "genpkey", "-algorithm", "ed25519", "-out", At("key"));
        Run("openssl", "pkey", "-in", At("key"), "-pubout", "-out", At("key.pem"));
        var installer = new DebInstaller(At("key.pem"));
        Assert.NotNull(installer.Refusal);   // the tests aren't an installed copy
        var here = installer.Architecture;
        var good = Package("sparehost", "0.1.1", here);
        await installer.CheckAsync(good, good + ".sig", "0.1.1", default);

        async Task Refuses(string file, string signature, string version, string words) =>
            Assert.Contains(words, (await Assert.ThrowsAsync<Failure>(() => installer.CheckAsync(file, signature, version, default))).Message);
        await Refuses(good, good + ".sig", "0.1.2", "isn't Sparehost 0.1.2");
        var name = Package("other", "0.1.1", here);
        await Refuses(name, name + ".sig", "0.1.1", "isn't Sparehost 0.1.1");
        var kind = Package("sparehost", "0.1.1", here == "arm64" ? "amd64" : "arm64");
        await Refuses(kind, kind + ".sig", "0.1.1", "isn't Sparehost 0.1.1");
        await Refuses(good, name + ".sig", "0.1.1", "isn't signed");
        var bytes = File.ReadAllBytes(good);
        bytes[^1] ^= 1;
        File.WriteAllBytes(good, bytes);
        await Refuses(good, good + ".sig", "0.1.1", "isn't signed");
    }
}
