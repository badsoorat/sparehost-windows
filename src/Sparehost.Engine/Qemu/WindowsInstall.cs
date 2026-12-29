using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>Installs Windows into a new machine folder: Setup from the disc, then Windows' first start. Each part ends when Windows turns the machine off.</summary>
sealed class WindowsInstall(Machine machine, string folder, string disc, WindowsSetup setup, HostServices host, Action<string> say)
{
    /// <summary>What the disk holds after each part, for the progress line (the Mac app's numbers, measured with 25H2).</summary>
    const double CopiedBytes = 9.2e9, ReadyBytes = 11.2e9;
    /// <summary>Nothing changing on the disk for this long means it is stuck.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromMinutes(20);

    int lastPercent = -1;

    string At(string name) => Path.Combine(folder, name);
    /// <summary>What the screen showed when a setup got stuck. Beside the machines, because the unfinished one is deleted.</summary>
    static string StuckPicture(Store store, string name) => Path.Combine(store.Root, $"setup-{name}-stuck.png");

    /// <param name="discIsOpen">Called once QEMU has the disc open; from then on the file may be deleted.</param>
    public async Task RunAsync(IReadOnlyList<FatFile> drivers, Action discIsOpen, CancellationToken cancel)
    {
        Private.Folder(folder);
        host.Store.Save(machine);
        // Held while anything uses the disk, as when it runs.
        using var use = FileLock.Attempt(host.Store.RuntimeLock(machine.Name)) ?? throw new Failure("VM is already running");
        Files.Delete(StuckPicture(host.Store, machine.Name));
        await MakeDiskAsync(At(WindowsMachine.Disk), machine.DiskGiB, cancel);
        var firmware = QemuHost.FindFirmware(host.Info.IsArm64, secure: true)!;
        UbuntuMachine.CopyNotes(firmware, At(WindowsMachine.FirmwareNotes));
        await using (var answers = File.Open(At(WindowsMachine.Answers), Private.NewFile))
            await answers.WriteAsync(FatImage.Make(setup.Files(drivers), WindowsSetup.DiskLabel), cancel);

        Report(0);
        var empty = DiskSpace.Used(folder);
        await PartAsync(WindowsMachine.Part.Install, firmware, empty, (0, 70), (0, CopiedBytes), TimeSpan.FromHours(1), discIsOpen, cancel);
        Check(WindowsSetup.Note.Copied, "Windows Setup stopped before it finished. Try again.", "Windows Setup");
        await PartAsync(WindowsMachine.Part.FirstStart, firmware, empty, (70, 99), (CopiedBytes, ReadyBytes), TimeSpan.FromMinutes(90), () => { }, cancel);
        Check(WindowsSetup.Note.Ready, "Windows' first start stopped before it finished. Try again.", "Windows");

        if (WindowsCompanionDisk.ReadNote(File.ReadAllBytes(At(WindowsMachine.Answers))).Note == WindowsCompanionDisk.Note.Added)
            await using (File.Open(At(WindowsMachine.CompanionMark), Private.NewFile)) { }
        else say("Windows is ready, but without Sparehost Companion; Settings adds it when a switch needs it.");
        machine.Installed = true;
        host.Store.Save(machine);
        Files.Delete(At(WindowsMachine.Answers));
        Report(100);
    }

    void Check(WindowsSetup.Note wanted, string otherwise, string who)
    {
        var (note, step) = WindowsSetup.ReadNote(File.ReadAllBytes(At(WindowsMachine.Answers)));
        if (note == WindowsSetup.Note.Failed) throw new Failure($"{who} stopped while {step}. Try again.");
        if (note != wanted) throw new Failure(otherwise);
    }

    /// <summary>An empty disk; it takes room only as it fills.</summary>
    internal static async Task MakeDiskAsync(string file, int gibibytes, CancellationToken cancel)
    {
        // The file first, so that nobody else can ever open it.
        await using (File.Open(file, Private.NewFile)) { }
        await QemuHost.RunDiskToolAsync(["create", "-q", "-f", "qcow2", file, $"{gibibytes}G"], "Cannot create the virtual disk: ", cancel);
    }

    /// <summary>Runs the machine once, until Windows turns it off.</summary>
    async Task PartAsync(WindowsMachine.Part part, Firmware firmware, long empty, (double From, double To) percent, (double From, double To) bytes, TimeSpan limit, Action started, CancellationToken cancel)
    {
        using var tpm = WindowsHost.HasTpm ? await WindowsTpm.StartAsync(folder, cancel) : null;
        var command = WindowsMachine.Command(machine, host.Info.IsArm64, firmware, QemuHost.NewSocketFolder(host.Store), part, QemuHost.IsNested, disc, chip: WindowsHost.HasTpm) with { Accelerator = QemuHost.Accelerator };
        // Ends before the chip does: `using` lets go in the opposite order.
        await using var qemu = await QemuProcess.StartAsync(command, folder, Path.GetDirectoryName(command.Control)!, cancel: cancel);
        started();
        var began = Stopwatch.StartNew();
        if (part == WindowsMachine.Part.Install) await StartDiscAsync(qemu, began, cancel);
        long size = 0;
        var grew = Stopwatch.StartNew();
        while (!qemu.Exited.IsCompleted)
        {
            var now = DiskSpace.Used(folder) - empty;
            if (now != size) { size = now; grew.Restart(); }
            var share = Math.Clamp((now - bytes.From) / (bytes.To - bytes.From), 0, 1);
            Report((int)(percent.From + (percent.To - percent.From) * share));
            if (grew.Elapsed > Patience || began.Elapsed > limit)
            {
                await KeepPictureAsync(command.Screen!);
                throw new Failure($"Windows Setup stopped making progress, so Sparehost ended it. What its screen showed is in {StuckPicture(host.Store, machine.Name)}. Try again.");
            }
            await Task.WhenAny(qemu.Exited, Task.Delay(1000, cancel));
            cancel.ThrowIfCancellationRequested();
        }
        if (qemu.EndError() is { } error) throw error;
    }

    /// <summary>
    /// The disc waits 5 seconds for "Press any key to boot from CD or DVD" and nobody sees when, so the space bar is pressed
    /// until the disc is really being read: Windows Setup itself is hundreds of megabytes, all before it a few.
    /// </summary>
    static async Task StartDiscAsync(QemuProcess qemu, Stopwatch began, CancellationToken cancel)
    {
        while (!qemu.Exited.IsCompleted)
        {
            if (began.Elapsed > TimeSpan.FromMinutes(3)) throw new Failure("The Windows disc didn't start. Try again, or download it again.");
            try
            {
                if (BytesRead(await qemu.SendAsync("query-blockstats"), WindowsMachine.DiscId) > 30_000_000) return;
                await qemu.SendAsync("send-key", new JsonObject { ["keys"] = new JsonArray(new JsonObject { ["type"] = "qcode", ["data"] = "spc" }) });
            }
            catch (Exception e) when (e is Failure or TimeoutException) { }   // it just ended; the loop sees it
            await Task.Delay(500, cancel);
        }
    }

    /// <summary>How much was read from a drive, from QEMU's own count (query-blockstats).</summary>
    internal static long BytesRead(JsonElement answer, string drive)
    {
        foreach (var one in answer.EnumerateArray())
            if (one.TryGetProperty("device", out var name) && name.GetString() == drive) return one.GetProperty("stats").GetProperty("rd_bytes").GetInt64();
        return 0;
    }

    async Task KeepPictureAsync(string socket)
    {
        try
        {
            using var screen = await VncScreen.ConnectAsync(socket, _ => "", _ => { });
            await Task.Delay(1500);
            byte[] frame = [];
            var (width, height) = screen.CopyFrame(ref frame);
            await using var file = File.Open(StuckPicture(host.Store, machine.Name), Private.NewFile);
            await file.WriteAsync(Png.Encode(frame, width, height));
        }
        catch (Exception e) when (e is Failure or IOException) { }
    }

    void Report(int percent)
    {
        if (percent <= lastPercent) return;
        lastPercent = percent;
        say(Say.Installing("Windows", percent));
    }
}
