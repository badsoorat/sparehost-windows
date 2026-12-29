using System.Net;
using System.Security.Cryptography;
using Sparehost.Engine.Qemu;
using Xunit;

namespace Sparehost.Engine.Tests.Qemu;

/// <summary>Downloads from a small server of the test's own, on this computer.</summary>
public sealed class DownloadTests : IDisposable
{
    readonly HttpListener server = new();
    readonly string folder = Directory.CreateTempSubdirectory("sparehost-download-").FullName;
    readonly byte[] file = [.. Enumerable.Range(0, 900_000).Select(i => (byte)(i * 31 >> 3))];
    readonly List<string?> ranges = [];
    readonly string root;
    readonly List<string> said = [];
    int cutAfter = int.MaxValue;

    public DownloadTests()
    {
        for (var port = 20000 + Random.Shared.Next(20000); ; port++)
        {
            server.Prefixes.Clear();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { server.Start(); root = $"http://127.0.0.1:{port}/"; break; } catch (HttpListenerException) { }
        }
        _ = ServeAsync();
    }

    async Task ServeAsync()
    {
        while (server.IsListening)
        {
            HttpListenerContext call;
            try { call = await server.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
            try
            {
                var answer = call.Response;
                if (call.Request.Url!.AbsolutePath == "/moved") { answer.StatusCode = 302; answer.RedirectLocation = "/file"; answer.Close(); continue; }
                if (call.Request.Url.AbsolutePath == "/away") { answer.StatusCode = 302; answer.RedirectLocation = "http://example.invalid/file"; answer.Close(); continue; }
                var range = call.Request.Headers["Range"];
                ranges.Add(range);
                var from = range == null ? 0 : int.Parse(range["bytes=".Length..].TrimEnd('-'));
                if (from >= file.Length) { answer.StatusCode = 416; answer.Headers["Content-Range"] = $"bytes */{file.Length}"; answer.Close(); continue; }
                if (from > 0) { answer.StatusCode = 206; answer.Headers["Content-Range"] = $"bytes {from}-{file.Length - 1}/{file.Length}"; }
                answer.ContentLength64 = file.Length - from;
                var count = Math.Min(cutAfter, file.Length - from);
                await answer.OutputStream.WriteAsync(file.AsMemory(from, count));
                if (count < file.Length - from) answer.Abort(); else answer.Close();
            }
            catch (Exception e) when (e is HttpListenerException or InvalidOperationException or IOException) { }
        }
    }

    string Target => Path.Combine(folder, "disk.qcow2");
    string Sum => Convert.ToHexStringLower(SHA256.HashData(file));
    Task Get(string path, string? sum = null) => new Download("Ubuntu", "Ubuntu disk", address => address.Host == "127.0.0.1")
        .RunAsync(new Uri(root + path), Target, sum ?? Sum, "It didn't match.", said.Add, (_, _) => { }, default);

    [Fact]
    public async Task ABrokenDownloadContinuesWhereItStopped()
    {
        cutAfter = 300_000;
        await Assert.ThrowsAsync<Failure>(() => Get("file"));
        Assert.False(File.Exists(Target));
        var have = new FileInfo(Target + ".part").Length;
        Assert.InRange(have, 1, 300_000);

        cutAfter = int.MaxValue;
        await Get("moved");
        Assert.Equal(file, File.ReadAllBytes(Target));
        Assert.False(File.Exists(Target + ".part"));
        Assert.Equal([null, $"bytes={have}-"], ranges);
        Assert.Equal(["Resuming the Ubuntu download…", "Checking the Ubuntu disk…"], said);
    }

    [Fact]
    public async Task AWholeButUncheckedFileIsOnlyChecked()
    {
        File.WriteAllBytes(Target + ".part", file);
        await Get("file");
        Assert.Equal(file, File.ReadAllBytes(Target));
    }

    [Fact]
    public async Task AWrongFileNeverGetsItsName()
    {
        Assert.Equal("It didn't match.", (await Assert.ThrowsAsync<Failure>(() => Get("file", new string('0', 64)))).Message);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task ItStaysOnTheVendorsServer()
    {
        Assert.Contains("another site", (await Assert.ThrowsAsync<Failure>(() => Get("away"))).Message);
        Assert.Empty(Directory.GetFiles(folder));
    }

    public void Dispose() { server.Close(); Directory.Delete(folder, recursive: true); }
}
