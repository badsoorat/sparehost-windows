using System.IO.Compression;
using Sparehost.Engine.Android;
using Xunit;

namespace Sparehost.Engine.Tests.Android;

/// <summary>Google's files and terms in a folder of the test's own.</summary>
public sealed class AndroidTermsTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("sparehost-sdk-").FullName;
    readonly string? before = Environment.GetEnvironmentVariable("SPAREHOST_ANDROID_SDK"), own = Environment.GetEnvironmentVariable("SPAREHOST_ANDROID_EMULATOR");
    readonly AndroidOffer offer;

    public AndroidTermsTests()
    {
        Environment.SetEnvironmentVariable("SPAREHOST_ANDROID_SDK", root);
        Environment.SetEnvironmentVariable("SPAREHOST_ANDROID_EMULATOR", null);
        offer = new(AndroidEmulator.Parse(GooglesLists.Tools, AndroidEmulator.Repository, false)
            .With(AndroidEmulator.Parse(GooglesLists.Images(GooglesLists.Image("34"), GooglesLists.Image("36")), AndroidEmulator.Repository, false)), arm64: false, windows: false);
    }
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SPAREHOST_ANDROID_SDK", before);
        Environment.SetEnvironmentVariable("SPAREHOST_ANDROID_EMULATOR", own);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void NothingIsAgreedUntilThePersonSaysSo()
    {
        var version = offer.Recommended;
        var terms = Assert.Single(offer.Terms(version));   // one text for both packages is shown once
        Assert.Equal(("android-sdk-license", "FOR THE EMULATOR, ANDROID ITSELF", "Terms one."), (terms.Id, terms.Heading, terms.Text));
        offer.Agree([terms]);
        Assert.Empty(offer.Terms(version));
        var marks = File.ReadAllText(Path.Combine(root, "licenses", "android-sdk-license"));
        Assert.Contains(AndroidEmulator.LicenseMark("Terms one."), marks);
        offer.Agree([terms]);
        Assert.Equal(marks, File.ReadAllText(Path.Combine(root, "licenses", "android-sdk-license")));   // not twice
    }

    [Fact]
    public async Task TheDialogShowsEveryTextBeforeItCanBeAgreedTo()
    {
        var older = GooglesLists.Image("31").Replace("android-sdk-license", "android-sdk-arm-dbt-license");
        var list = AndroidEmulator.Parse(GooglesLists.Tools, AndroidEmulator.Repository, false).With(AndroidEmulator.Parse(
            GooglesLists.Images("<license id=\"android-sdk-arm-dbt-license\">Terms two.</license>", GooglesLists.Image("34"), older), AndroidEmulator.Repository, false));
        var desk = new AndroidDesk(new HostInfo(false, true, false, 16_000_000_000, 8));
        Assert.False(desk.Agreed);
        Assert.Empty(desk.Versions);
        Assert.Throws<Failure>(desk.Agree);
        desk.Use(new(list, arm64: false, windows: false));
        Assert.Throws<Failure>(desk.Agree);   // the list is here, but nobody has seen the text
        Assert.Equal("FOR THE EMULATOR, ANDROID 14\n\nTerms one.\n\n\nFOR ANDROID 12\n\nTerms two.", await desk.TextAsync());
        desk.Agree();
        Assert.True(desk.Agreed);
        Assert.Equal("", await desk.TextAsync());
        Assert.Equal(["14", "12"], desk.Versions.Select(one => one.Name));
        Assert.Equal("14", desk.Recommended!.Name);
        Assert.Equal(1_850_068_887, desk.DownloadBytes(null));
        Assert.Equal(1_850_068_887, desk.DownloadBytes("12"));
    }

    [Fact]
    public void WhatIsHereIsNotDownloadedAgain()
    {
        var version = offer.Recommended;
        Assert.Equal(1_850_068_887, offer.DownloadBytes(version));
        Assert.Equal("Android 14 (Recommended, 1.5 GB)", AndroidOffer.Label(version));
        var place = Directory.CreateDirectory(AndroidSdk.Folder(version.Package)).FullName;
        Assert.Equal(1_850_068_887, offer.DownloadBytes(version));   // a folder alone may be half a package
        File.WriteAllText(Path.Combine(place, "source.properties"), "");
        Assert.Equal(350_068_887, offer.DownloadBytes(version));
        Assert.Equal("Android 14 (on this computer)", AndroidOffer.Label(offer.Recommended));
        Assert.Equal(1_500_000_000 * 3L + 350_068_887 * 3L + 10_000_000_000, offer.NeedBytes(offer.Versions[0]));
    }

    [Fact]
    public async Task APackageGoesToItsPlaceOnlyWhole()
    {
        var package = offer.Recommended.Package;
        string work = Path.Combine(root, "work"), zip = Path.Combine(root, "a.zip"), place = AndroidSdk.Folder(package);
        Directory.CreateDirectory(work);
        void Zip(params string[] names)
        {
            File.Delete(zip);
            using var file = ZipFile.Open(zip, ZipArchiveMode.Create);
            foreach (var name in names) using (var to = new StreamWriter(file.CreateEntry(name).Open())) to.Write("x");
        }
        Zip("x86_64/system.img");
        await Assert.ThrowsAsync<Failure>(() => AndroidSdk.UnpackAsync(zip, package, work, default));
        Assert.False(Directory.Exists(place));
        Zip("x86_64/system.img", "x86_64/source.properties", "x86_64/../../../../outside");
        await Assert.ThrowsAsync<Failure>(() => AndroidSdk.UnpackAsync(zip, package, work, default));
        Directory.CreateDirectory(place);   // something unfinished: kept beside it
        Zip("x86_64/system.img", "x86_64/source.properties");
        await AndroidSdk.UnpackAsync(zip, package, work, default);
        Assert.True(AndroidSdk.IsHere(package));
        Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(place)!, "x86_64-old-*"));
        Assert.Empty(Directory.GetDirectories(work));
    }
}
