using Sparehost.Engine.Android;
using Xunit;

namespace Sparehost.Engine.Tests.Android;

public class AndroidStorageTests
{
    const long GB = 1_000_000_000;

    [Fact]
    public void ANewPhonesStorageFitsTheFreeSpace()
    {
        Assert.Equal(32, AndroidStorage.Most(900 * GB));   // more only when it is asked for
        Assert.Equal(12, AndroidStorage.Most(19_900_000_000));
        Assert.Equal(6, AndroidStorage.Most(10 * GB));
        Assert.Null(AndroidStorage.Most(9 * GB));
        Assert.NotNull(AndroidStorage.Most(AndroidEmulator.Needs(0)));   // what `create` asks for is enough
    }

    [Fact]
    public void StorageGoesUpOnce()
    {
        string? Refusal(int size, int current, int? own, bool started = true, bool added = false, long free = 100 * GB) => AndroidStorage.Refusal(size, current, own, started, added, free);
        Assert.Null(Refusal(16, 16, 16));
        Assert.Null(Refusal(32, 16, 16));
        Assert.Null(Refusal(16, 32, 16));                                   // chosen, but not applied yet: it can be taken back
        Assert.Contains("can't go below 16 GB", Refusal(8, 16, 16));
        Assert.Null(Refusal(8, 16, 16, started: false));                    // nothing is made before the first start
        Assert.Contains("at least 6 GB", Refusal(4, 16, 16));
        Assert.Contains("raised once already, to 32 GB", Refusal(48, 32, 16, added: true));
        Assert.Contains("free disk space", Refusal(256, 16, 16));
        Assert.Contains("free disk space", Refusal(96, 16, 16, started: false));
        Assert.Contains("settings file", Refusal(32, 16, null));
    }

    [Fact]
    public void AndroidsOwnWordsForAnAddedDisk()
    {
        const string id = "fa78c2a6-083a-4471-afb2-8c4b6ef0a449";
        Assert.Equal(id, AndroidStorage.JoinedVolume($"private:253,82 mounted {id}\nprivate mounted null\n"));
        Assert.Null(AndroidStorage.JoinedVolume("private mounted null"));
        Assert.Null(AndroidStorage.JoinedVolume($"private:253,82 unmounted {id}"));
        Assert.Null(AndroidStorage.JoinedVolume("private:253,82 mounted null"));
        Assert.True(AndroidStorage.HasAddedVolume("private:253,82 checking null\nprivate mounted null"));   // never joined, and so erased, twice
        Assert.False(AndroidStorage.HasAddedVolume("private mounted null\nemulated;0 mounted null"));
        const string mount = "Disks:\r\n  DiskInfo{disk:253,80}:\r\n    flags=ADOPTABLE|SD size=1073741824 label=Virtual \r\n    sysPath=/sys//devices/x\r\n"
            + "  DiskInfo{disk:253,96}:\n    flags=ADOPTABLE|SD size=2147483648 label=Virtual \n";
        Assert.Equal("disk:253,96", AndroidStorage.AddedDisk(mount, 2));   // never the emulator's own empty card
        Assert.Null(AndroidStorage.AddedDisk(mount, 8));
        Assert.Null(AndroidStorage.AddedDisk(mount + mount, 2));
        Assert.Null(AndroidStorage.AddedDisk("", 2));
        Assert.Equal(16, AndroidStorage.OwnDiskGiB("a=b\ndisk.dataPartition.size = 16G\n"));
        Assert.Null(AndroidStorage.OwnDiskGiB("a=b"));
    }

    [Fact]
    public void APhonesFolder()
    {
        var root = Directory.CreateTempSubdirectory("sparehost-android-").FullName;
        try
        {
            var store = new Store(root);
            store.Prepare();
            foreach (var name in new[] { "one", "two" }) store.Save(new() { Name = name, Os = GuestOS.Android, DiskGiB = 16, Installed = true });
            var folder = new AndroidFolder(store.Directory("one"));
            folder.Write("disk.dataPartition.size=16G\n", "34");
            folder.Port = 5556;
            Assert.Equal(5556, folder.Port);
            Assert.Equal([5556], AndroidFolder.OtherPorts(store, "two"));
            Assert.Empty(AndroidFolder.OtherPorts(store, "one"));
            Assert.Contains($"path={folder.Avd}\n", File.ReadAllText(Path.Combine(folder.Home, "sparehost.ini")));
            Assert.False(folder.HasStarted);
            Assert.Equal(16, folder.DiskGiB);

            folder.AddStorage(8);
            Assert.Equal(24, folder.DiskGiB);
            Assert.Equal([16], AndroidStorage.Choices(store, store.Load("one")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
