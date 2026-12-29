using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

/// <summary>A tiny disc with the marks of Microsoft's: a UDF file system with sources/install.wim, which holds only its description.</summary>
static class FakeWindowsDisc
{
    public static byte[] Wim(int arch, string build = "26300", params string[] editions)
    {
        var images = string.Concat(editions.Select((name, i) =>
            $"""<IMAGE INDEX="{i + 1}"><WINDOWS><ARCH>{arch}</ARCH><LANGUAGES><LANGUAGE>en-GB</LANGUAGE><DEFAULT>en-GB</DEFAULT></LANGUAGES><VERSION><MAJOR>10</MAJOR><BUILD>{build}</BUILD><SPBUILD>9457</SPBUILD></VERSION></WINDOWS><NAME>{name}</NAME></IMAGE>"""));
        byte[] text = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"<WIM><TOTALBYTES>1</TOTALBYTES>{images}</WIM>")];
        var file = new byte[208 + text.Length];
        "MSWIM\0\0\0"u8.CopyTo(file);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(72), 0x0200_0000_0000_0000 + text.Length);   // the eighth byte holds flags
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(80), 208);
        text.CopyTo(file, 208);
        return file;
    }

    public static byte[] Make(params (string Path, byte[] Data)[] files)
    {
        const int sector = 2048, partition = 260;
        var sectors = new SortedDictionary<int, byte[]>();
        byte[] New(int number) => sectors[number] = new byte[sector];
        static void Put(byte[] at, int offset, int value, int size) { for (var i = 0; i < size; i++) at[offset + i] = (byte)(value >> 8 * i); }

        var anchor = New(256); Put(anchor, 0, 2, 2); Put(anchor, 16, 4 * sector, 4); Put(anchor, 20, 32, 4);
        var part = New(32); Put(part, 0, 5, 2); Put(part, 188, partition, 4);
        var volume = New(33); Put(volume, 0, 6, 2); Put(volume, 212, sector, 4); Put(volume, 252, 0, 4);
        Put(New(34), 0, 8, 2);
        var set = New(partition); Put(set, 0, 256, 2); Put(set, 404, 1, 4);

        var next = 2;   // 1 is the root's own entry
        void Entry(int block, bool folder, byte[] data)
        {
            var from = next;
            for (var at = 0; at < data.Length; at += sector) data.AsSpan(at, Math.Min(sector, data.Length - at)).CopyTo(New(partition + next++));
            var entry = New(partition + block);
            Put(entry, 0, 261, 2); entry[27] = (byte)(folder ? 4 : 5); Put(entry, 56, data.Length, 4);
            Put(entry, 172, 8, 4); Put(entry, 176, data.Length, 4); Put(entry, 180, from, 4);
        }
        void Folder(int block, string prefix)
        {
            var list = new List<byte>(new byte[40]);   // the folder above
            list[0] = 1; list[1] = 1; list[18] = 0b1010;
            var inside = files.Where(file => file.Path.StartsWith(prefix)).Select(file => file.Path[prefix.Length..].Split('/')[0]).Distinct().ToList();
            var children = inside.Select(name => (Name: name, Block: next++)).ToList();
            foreach (var (name, child) in children)
            {
                var item = new byte[(38 + 1 + name.Length + 3) / 4 * 4];
                Put(item, 0, 257, 2); item[19] = (byte)(1 + name.Length); Put(item, 24, child, 4);
                item[38] = 8; Encoding.Latin1.GetBytes(name).CopyTo(item, 39);
                list.AddRange(item);
            }
            foreach (var (name, child) in children)
                if (files.FirstOrDefault(file => file.Path == prefix + name).Data is { } data) Entry(child, false, data); else Folder(child, prefix + name + "/");
            Entry(block, true, [.. list]);
        }
        Folder(1, "");
        var disc = new byte[(partition + next) * sector];
        foreach (var (number, data) in sectors) data.CopyTo(disc, number * sector);
        return disc;
    }

    public static byte[] Windows(bool arm64, string build = "26300") =>
        Make(("sources/install.wim", Wim(arm64 ? 12 : 9, build, "Windows 11 Home", "Windows 11 Pro")), (arm64 ? "efi/boot/bootaa64.efi" : "efi/boot/bootx64.efi", "MZ"u8.ToArray()));
}

public sealed class WindowsDiscTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("sparehost-disc-").FullName;
    public void Dispose() => Directory.Delete(folder, recursive: true);

    string Disc(byte[] content)
    {
        var file = Path.Combine(folder, "disc.iso");
        File.WriteAllBytes(file, content);
        return file;
    }

    [Theory, InlineData(true), InlineData(false)]
    public void ReadsTheDisc(bool arm64)
    {
        var image = WindowsImage.ReadDisc(Disc(FakeWindowsDisc.Windows(arm64)), arm64);
        Assert.Equal(new WindowsImage.Edition(2, "Windows 11 Pro"), image.Preferred);
        Assert.Equal(arm64 ? "arm64" : "x64", image.Architecture);
        Assert.Equal("26300.9457", image.Build);
        Assert.Equal("en-GB", image.Language);
    }

    [Fact]
    public void TheOtherProcessorsDiscIsRefusedWithWhatToChoose()
    {
        var x64 = Assert.Throws<Failure>(() => WindowsImage.ReadDisc(Disc(FakeWindowsDisc.Windows(arm64: false)), arm64: true));
        Assert.Equal("This is Windows for Intel and AMD PCs. This computer has an Arm processor and runs Windows 11 for Arm: choose “Windows 11 (multi-edition ISO for Arm64)” on Microsoft's page.", x64.Message);
        var arm = Assert.Throws<Failure>(() => WindowsImage.ReadDisc(Disc(FakeWindowsDisc.Windows(arm64: true)), arm64: false));
        Assert.Equal("This is Windows for Arm PCs. This computer has an Intel or AMD processor and runs Windows 11 for x64: choose “Windows 11 (multi-edition ISO for x64 devices)” on Microsoft's page.", arm.Message);
        var old = Assert.Throws<Failure>(() => WindowsImage.ReadDisc(Disc(FakeWindowsDisc.Make(("sources/install.wim", FakeWindowsDisc.Wim(0, "19045", "Windows 10 Pro")))), arm64: false));
        Assert.StartsWith("This is a 32-bit Windows.", old.Message);
    }

    [Fact]
    public void OtherDiscsAreRefused()
    {
        string Refused(byte[] disc) => Assert.Throws<Failure>(() => WindowsImage.ReadDisc(Disc(disc), arm64: true)).Message;
        Assert.Equal("This is an older Windows. Sparehost installs Windows 11 for Arm.", Refused(FakeWindowsDisc.Windows(true, "19045")));
        Assert.Contains("no Windows to install (sources/install.wim)", Refused(FakeWindowsDisc.Make(("readme.txt", "x"u8.ToArray()))));
        Assert.Contains("can't start on this computer", Refused(FakeWindowsDisc.Make(("sources/install.wim", FakeWindowsDisc.Wim(12, "26300", "Windows 11 Pro")))));
        Assert.Equal("This disc has no Windows to install.", Refused(FakeWindowsDisc.Make(("sources/install.wim", FakeWindowsDisc.Wim(12)))));
        Assert.Contains("isn't a Windows image", Refused(FakeWindowsDisc.Make(("sources/install.wim", new byte[5000]))));
        foreach (var other in new[] { [], new byte[100], new byte[600_000], FakeWindowsDisc.Windows(true)[..530_000] })
            Assert.Equal("This file isn't a Windows installation disc, or it didn't download completely.", Refused(other));
    }

    [Fact]
    public void FilesAreReadFromAnyPlace()
    {
        var big = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7 + (i >> 9))).ToArray();
        var data = FakeWindowsDisc.Make(("sources/install.wim", big), ("sources/boot.txt", "small"u8.ToArray()));
        var disc = new UdfDisc((offset, count) => offset >= data.Length ? [] : data[(int)offset..(int)Math.Min(data.Length, offset + count)]);
        var wim = disc.Find("Sources/INSTALL.WIM")!;
        Assert.Equal(300_000, wim.Size);
        Assert.Equal(big, disc.Contents(wim, 0, 300_000));
        Assert.Equal(big[123_457..128_457], disc.Contents(wim, 123_457, 5000));
        Assert.Null(disc.Find("sources/missing.wim"));
        Assert.Null(disc.Find("sources"));
        Assert.Null(disc.Find("sources/boot.txt/x"));
    }

    // MARK: Microsoft's download

    [Fact]
    public void OnlyMicrosoftsOwnServers()
    {
        static bool Is(string address) => WindowsDownload.IsDisc(new Uri(address));
        Assert.True(Is("https://software.download.prss.microsoft.com/dbazure/Win11_26H2_English_Arm64.iso?t=abc&P1=1"));
        Assert.False(Is("https://microsoft.com.example.org/Win11.iso"));
        Assert.False(Is("https://notmicrosoft.com/Win11.iso"));
        Assert.False(Is("http://software.download.prss.microsoft.com/Win11.iso"));
        Assert.False(WindowsDownload.IsDisc(WindowsDownload.Page(true)));
        Assert.Equal("https://www.microsoft.com/software-download/windows11arm64", WindowsDownload.Page(true).AbsoluteUri);
        Assert.Equal("https://www.microsoft.com/software-download/windows11", WindowsDownload.Page(false).AbsoluteUri);
        Assert.Equal("Windows-Win11_26H2_English_Arm64.iso", WindowsDownload.CacheName(new("https://a.microsoft.com/x/Win11_26H2_English_Arm64.iso?t=1")));
        Assert.Equal("Windows-a_2F_20b.iso", WindowsDownload.CacheName(new("https://a.microsoft.com/a%2F%20b.iso")));
    }

    [Fact]
    public void TheOtherProcessorsLinkIsRefusedBeforeTheDownload()
    {
        Uri arm = new("https://a.microsoft.com/x/Win11_26H2_English_Arm64.iso?t=1"), x64 = new("https://a.microsoft.com/x/Win11_26H2_English_x64.iso?t=1");
        Assert.Null(WindowsDownload.ProblemByName(arm, arm64: true));
        Assert.Null(WindowsDownload.ProblemByName(x64, arm64: false));
        Assert.Null(WindowsDownload.ProblemByName(new("https://a.microsoft.com/Windows.iso"), arm64: true));
        Assert.StartsWith("This is Windows for Intel and AMD PCs.", WindowsDownload.ProblemByName(x64, arm64: true));
        Assert.StartsWith("This is Windows for Arm PCs.", WindowsDownload.ProblemByName(arm, arm64: false));
    }

    [Fact]
    public void ThePagesSumsAreFound()
    {
        var sum = string.Concat(Enumerable.Repeat("8992F2D2", 8));
        Assert.Equal([sum.ToLowerInvariant()], WindowsDownload.Checksums($"<tr><td>English 64-bit</td><td>{sum}</td></tr><td>{sum.ToLowerInvariant()}</td><td>{sum}0</td>"));
    }

    [Fact]
    public async Task ADownloadIsCheckedContinuedAndNeverLeftUnchecked()
    {
        var file = Enumerable.Range(0, 700_000).Select(i => (byte)(i * 31 >> 3)).ToArray();
        var sum = Convert.ToHexStringLower(SHA256.HashData(file));
        using var server = new HttpListener();
        var port = 41000 + Random.Shared.Next(20000);
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var ranges = new List<string?>();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext call;
                try { call = await server.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                var range = call.Request.Headers["Range"];
                ranges.Add(range);
                switch (call.Request.Url!.AbsolutePath)
                {
                    case "/old.iso": call.Response.StatusCode = 403; break;
                    case "/away.iso": call.Response.StatusCode = 302; call.Response.RedirectLocation = "http://example.invalid/x.iso"; break;
                    default:
                        var from = range == null ? 0 : int.Parse(range["bytes=".Length..].TrimEnd('-'));
                        if (from > 0) { call.Response.StatusCode = 206; call.Response.Headers["Content-Range"] = $"bytes {from}-{file.Length - 1}/{file.Length}"; }
                        call.Response.ContentLength64 = file.Length - from;
                        await call.Response.OutputStream.WriteAsync(file.AsMemory(from));
                        break;
                }
                call.Response.Close();
            }
        });
        var said = new List<string>();
        var target = Path.Combine(folder, "Windows.iso");
        Task Get(string path, params string[] sums) => WindowsDownload.RunAsync(new($"http://127.0.0.1:{port}/{path}"), target, sums, address => address.Host == "127.0.0.1", said.Add, default);

        await Get("disc.iso", new string('0', 64), sum);
        Assert.Equal(file, File.ReadAllBytes(target));
        Assert.Equal("Checking the Windows disc…", said[^1]);
        Assert.Contains("Downloading Windows: 100% (0.0 / 0.0 GB)", said);

        // A part that came before is continued.
        File.Delete(target);
        File.WriteAllBytes(target + ".part", file[..300_000]);
        await Get("disc.iso", sum);
        Assert.Equal("bytes=300000-", ranges[^1]);
        Assert.Equal(file, File.ReadAllBytes(target));

        // Not on the page's list: deleted.
        File.Delete(target);
        var wrong = await Assert.ThrowsAsync<Failure>(() => Get("disc.iso", new string('0', 64)));
        Assert.Equal("The download didn't match any checksum on Microsoft's page, so it was deleted. Try again.", wrong.Message);
        Assert.Empty(Directory.GetFiles(folder));

        await Get("disc.iso");
        Assert.Equal("Microsoft's page listed no checksums; the disc's own contents are checked instead.", said[^1]);
        Assert.Equal(WindowsDownload.LinkExpired, (await Assert.ThrowsAsync<Failure>(() => Get("old.iso"))).Message);
        Assert.Contains("to another site", (await Assert.ThrowsAsync<Failure>(() => Get("away.iso"))).Message);
    }

    // MARK: Drivers

    [Theory, InlineData(true), InlineData(false)]
    public void EveryDriverIsWhole(bool arm64)
    {
        var parts = WindowsDrivers.Parts(arm64);
        foreach (var driver in new[] { "NetKVM", "viogpudo", "vioserial", "viorng" })
            foreach (var end in new[] { ".inf", ".cat", ".sys" }) Assert.Contains(parts, part => part.Path.StartsWith(driver + "/") && part.Path.EndsWith(end));
        Assert.Equal(18, parts.Count);
        Assert.All(parts, part => Assert.Matches("^[0-9a-f]{64}$", part.Sha256));
        Assert.All(parts, part => Assert.True(part.Offset % 2048 == 0 && part.Offset + part.Length < 877_373_440));
        Assert.Empty(parts.Select(part => part.Sha256).Intersect(WindowsDrivers.Parts(!arm64).Select(part => part.Sha256)));
    }

    [Fact]
    public void ADriverIsUsedOnlyWhenItsSumIsRight()
    {
        var part = new WindowsDrivers.Part("a/b.sys", 0, 3, Convert.ToHexStringLower(SHA256.HashData("abc"u8)));
        Assert.True(WindowsDrivers.IsRight(part, "abc"u8.ToArray()));
        Assert.False(WindowsDrivers.IsRight(part, "abd"u8.ToArray()));
        Assert.False(WindowsDrivers.IsRight(part, "abcd"u8.ToArray()));
    }
}
