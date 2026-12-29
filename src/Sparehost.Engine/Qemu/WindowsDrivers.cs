using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// The four drivers Windows needs in a QEMU machine and doesn't have: network (NetKVM), screen (viogpudo), the lines to
/// Sparehost Companion (vioserial) and the random numbers device (viorng). They come from the virtio-win project's own disc, the
/// same one the Mac app takes its drivers from, and are signed by Microsoft, so they load with Secure Boot on.
///
/// The disc is 877 MB, the files together 3 MB. Their places on it are known, so only they are downloaded (HTTP ranges), and each is
/// checked against its own SHA-256. The sums were taken from the disc whose sum the Mac app pins
/// (303f7ae40dad495d6ae474fdc571df58958a4dbc5c37a522d80f9a203867949d), on 2026-12-29.
/// </summary>
public static class WindowsDrivers
{
    /// <param name="Path">Where it goes on the answer disk, under drivers/.</param>
    /// <param name="Offset">Where it is on the disc, in bytes.</param>
    internal sealed record Part(string Path, long Offset, int Length, string Sha256);

    public const string Version = "0.1.302";
    static readonly Uri Disc = new($"https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/archive-virtio/virtio-win-{Version}-1/virtio-win-{Version}.iso");

    /// <summary>The drivers for this processor: from the cache, else downloaded into it. Every file is checked each time.</summary>
    public static async Task<IReadOnlyList<FatFile>> GetAsync(Store store, bool arm64, Action<string> say, CancellationToken cancel)
    {
        var folder = Path.Combine(store.CacheFolder, $"virtio-win-{Version}-{(arm64 ? "arm64" : "x64")}");
        var files = new List<FatFile>();
        HttpClient? client = null;
        try
        {
            foreach (var part in Parts(arm64))
            {
                var file = Path.Combine(folder, part.Path.Replace('/', '-'));
                if (File.Exists(file) && await File.ReadAllBytesAsync(file, cancel) is var kept && IsRight(part, kept)) { files.Add(new(part.Path, kept)); continue; }
                if (client == null) say("Getting Windows' drivers from the virtio-win project…");
                client ??= new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = TimeSpan.FromMinutes(2) };
                var data = await FetchAsync(client, part, cancel);
                Private.Folder(folder);
                await using (var made = File.Open(file, Private.NewFile)) await made.WriteAsync(data, cancel);
                files.Add(new(part.Path, data));
            }
        }
        finally { client?.Dispose(); }
        return files;
    }

    internal static bool IsRight(Part part, byte[] data) => data.Length == part.Length && Convert.ToHexStringLower(SHA256.HashData(data)) == part.Sha256;

    static async Task<byte[]> FetchAsync(HttpClient client, Part part, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Disc);
                request.Headers.UserAgent.ParseAdd("Sparehost");
                request.Headers.Range = new RangeHeaderValue(part.Offset, part.Offset + part.Length - 1);
                using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
                // Anything but the asked part could be the whole disc.
                if (answer.StatusCode != HttpStatusCode.PartialContent) throw new Failure($"The server of Windows' drivers answered {(int)answer.StatusCode}. Try again later.");
                var data = await answer.Content.ReadAsByteArrayAsync(cancel);
                return IsRight(part, data) ? data : throw new Failure("Windows' drivers didn't match their checksums, so they weren't used. Try again later.");
            }
            catch (Exception e) when (attempt < 3 && (e is HttpRequestException or IOException || (e is TaskCanceledException && !cancel.IsCancellationRequested))) { await Task.Delay(2000, cancel); }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is TaskCanceledException && !cancel.IsCancellationRequested))
            {
                throw new Failure("Windows needs its drivers (3 MB) from the virtio-win project, and its server didn't answer. Check this computer's internet connection, then try again.");
            }
        }
    }

    internal static IReadOnlyList<Part> Parts(bool arm64) => arm64 ? Arm64 : X64;

    static readonly Part[] Arm64 =
    [
        new("NetKVM/netkvm.cat", 488486912, 12496, "c5fa8b6790e9c0dac8fd8848c617292230ecaba29a03cf1ad25bdf243970a722"),
        new("NetKVM/netkvm.inf", 488501248, 18828, "4b56c2e399c5b1943a1e8bae5b4907ca06ebc76053df5cfdc628bcf68fa371fd"),
        new("NetKVM/netkvm.sys", 490287104, 200344, "118e6c7cad6f09b406f2b58dc9592ccbe1e803e751e5577b66ac180dbeacaabb"),
        new("NetKVM/netkvmco.exe", 490487808, 1261152, "ba1be928cbb05e57299c99f9d15be7c09fb754d2f096a74b806aa8a7bffa8fa8"),
        new("NetKVM/netkvmp.exe", 504950784, 266904, "6abd66a785e0edd00ce91c09b207d3e67f5567d32cadd44c7d3363a9b1381a37"),
        new("viogpudo/vgpusrv.exe", 228241408, 195224, "f85b5cc9b92d76b7f66060217b7bbafe7a3a72fc01e892e175baa6fa867cce3e"),
        new("viogpudo/viogpuap.exe", 233922560, 194200, "6aa7e950721299d9303651030ff72ef8e10adbfc5077bcc333b8416fb3ef7f35"),
        new("viogpudo/viogpudo.cat", 238651392, 11882, "15a9b4664470602ab20efe1d665dc98d5fe0337e32038bc51369ecc0ca4826d2"),
        new("viogpudo/viogpudo.inf", 238663680, 2889, "849cfefa9364b4a3e80dd44ce898e3b4766af5c4a475ea0a95ddb4c9f1cb2e4b"),
        new("viogpudo/viogpudo.sys", 240105472, 118936, "78bf0afc614a19c365a050e96e0d0274def2ac860e842cc0964795bf431a14b7"),
        new("viogpudo/viogpures.exe", 240226304, 184416, "f5ed8835069cb0ebce2c3a07d919019040671f8ff08fd4248574cb924c5cf6a8"),
        new("viorng/viorng.cat", 665483264, 12503, "d80c618846146a1a7f751d11a28699029469acb5b2b95b27e59f4f6afabeda36"),
        new("viorng/viorng.inf", 665497600, 3721, "ee91103810fae42390fb51ca9e31f20a30cf31e15b0334ea36c93c905317b3aa"),
        new("viorng/viorng.sys", 666439680, 62616, "9b810633afa6494d0ea413f8e8bcfd10a4f688c90213ce75be2988783267505f"),
        new("viorng/viorngum.dll", 666503168, 115352, "069b63b2d496c46126669314dd5178b81f2661e1bf3abbc2a6378e8a4cc9207e"),
        new("vioserial/vioser.cat", 633288704, 12074, "51df407a0f6906f4bf40fbf507e4c30fefdc5c37f1811ff7e4c5e43bdb515357"),
        new("vioserial/vioser.inf", 633300992, 2623, "77403d33b3aec78dc3f9306c9efab1ef60329b532abcf94163c660a615763db2"),
        new("vioserial/vioser.sys", 634447872, 97944, "7c651d1da18485d00f62669d546d52c02ea03b8fe299de96c5992915d6d126d0"),
    ];

    static readonly Part[] X64 =
    [
        new("NetKVM/netkvm.cat", 467892224, 12489, "b4c5c6c70df75777b1e5a44df8fa67bf0f2a85c016cf93f3113c0b3ab01ebc90"),
        new("NetKVM/netkvm.inf", 467906560, 18828, "60f7c0ff6815b6edc7a8acf2b46b83c4605ddfbacbcd74b15c9d9653159a3a45"),
        new("NetKVM/netkvm.sys", 469897216, 198296, "1b6f8892d39efe28c1a6b20dcc92b76f7dede567d9628fa8d6cebb62d33daf4c"),
        new("NetKVM/netkvmco.exe", 470095872, 1055840, "be2e6d39fe729a32ae179d76c8ee22be93ea3c897a1b6ed71375062c3fab5c9a"),
        new("NetKVM/netkvmp.exe", 484263936, 203416, "d0188e6abc35693776930a757c377067b3738d049a51ec317dbfe5214f5fef74"),
        new("viogpudo/vgpusrv.exe", 210892800, 208536, "e624e278e04e0252d30fea865acb99262cd94c460e94516f2f92283172b90037"),
        new("viogpudo/viogpuap.exe", 216823808, 209048, "fd26fddc72446795acfe39f00dfb8f7d986a8bc7fe2994e37de083cccf0b128b"),
        new("viogpudo/viogpudo.cat", 221822976, 11874, "f6803e01dedd4168a8fa0e4caa11fa93b4150735c4d32f4a9369c9758e57ae20"),
        new("viogpudo/viogpudo.inf", 221835264, 2889, "be012d9ed48645bb966483bf15e70cdf5eb0f84bd3bbeb1f4d4aec2d096d5c0d"),
        new("viogpudo/viogpudo.sys", 223137792, 150680, "adb624a34dc1b6519af0601268af7c1e3e8972c16c69467f6e3144e66b67f5e1"),
        new("viogpudo/viogpures.exe", 223289344, 211040, "e78ab0fdf7aa5fe294c4f43824de66649d9a1b68bd144ece014f835677c139da"),
        new("viorng/viorng.cat", 660789248, 12491, "33976cdecba1e585b394f95f9f2d89e1f0201b99b2c97ace06641e057f115596"),
        new("viorng/viorng.inf", 660803584, 3721, "2d51dcdd7cbe242b5fb2365133636abb1134bb84f560611ae578edebd5be2066"),
        new("viorng/viorng.sys", 661663744, 53400, "2676e79103f3237327aff42d047dc57183ce49e4ba49b5c2388e9ace6d93a71d"),
        new("viorng/viorngum.dll", 661719040, 120984, "d02f429405eee633d63d8d0261954c61deaf869001dddb45cd906116e4356af3"),
        new("vioserial/vioser.cat", 631953408, 12069, "5ef0e1163ec107405daca1c1703c84c886b114905d086c93cd4eddecd73a4e19"),
        new("vioserial/vioser.inf", 631965696, 2623, "a7bb3cc2482e0e4df281b506efb85ad4c76dd8d5a1522e480e9da354568006c0"),
        new("vioserial/vioser.sys", 633194496, 93848, "a58268785ae06015e70299d75ee1da1a8032c3cf6acbd1fb7bf8a3ff93edc221"),
    ];
}
