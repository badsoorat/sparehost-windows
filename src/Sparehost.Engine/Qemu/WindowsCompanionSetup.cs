using System.Text.Json.Nodes;

namespace Sparehost.Engine.Qemu;

/// <summary>
/// Bringing Sparehost Companion into a Windows that has none, as a person would: a small disk, the Run box, and Yes to Windows'
/// question. It types only once the Run box has really opened.
/// </summary>
sealed class WindowsCompanionSetup(string folder, Store store, bool arm64, QemuProcess qemu, IScreen screen, WindowsCompanion companion, Func<bool> isRunning, Action<string> log)
{
    internal const string NotAtDesktop = "Windows isn't at its desktop (it's still starting, locked, signed out, or something covers the screen), so Sparehost typed nothing there. Get it to its desktop, then try again.";
    const string Image = "companion.img", Node = "companiondisk", Device = "companionusb";

    readonly long startedAt = Environment.TickCount64;
    string File => Path.Combine(folder, Image);

    public async Task RunAsync()
    {
        // It was added before: Windows is still starting.
        if (System.IO.File.Exists(Path.Combine(folder, WindowsMachine.CompanionMark)))
            for (var i = 0; i < 120 && !companion.IsThere && isRunning(); i++) await Task.Delay(500);
        if (companion.IsThere) return;
        log("companion: adding it to Windows");
        // The small disk needs only the driver of the line; a Windows Sparehost installed has it, another one may not.
        var drivers = await WindowsDrivers.GetAsync(store, arm64, _ => { }, CancellationToken.None);
        var image = FatImage.Make([.. WindowsCompanionDisk.Files, .. drivers.Where(file => file.Path.StartsWith("vioserial/")).Select(file => file with { Path = "drivers/" + file.Path })], WindowsSetup.DiskLabel);
        await using (var made = System.IO.File.Open(File, Private.NewFile)) await made.WriteAsync(image);
        // Nothing here asks for the picture otherwise, and it must be fresh.
        static void Watch(int x, int y, int width, int height) { }
        screen.Damaged += Watch;
        try
        {
            await qemu.SendAsync("blockdev-add", new JsonObject { ["driver"] = "raw", ["node-name"] = Node, ["file"] = new JsonObject { ["driver"] = "file", ["filename"] = Image } });
            await qemu.SendAsync("device_add", new JsonObject { ["driver"] = "usb-storage", ["id"] = Device, ["bus"] = "usb.0", ["drive"] = Node, ["removable"] = true });
            await TypeAsync();
        }
        catch (Exception e) when (e is Failure or TimeoutException)
        {
            log("companion: not added: " + e.Message);
            throw e as Failure ?? new Failure("The virtual machine didn't answer.");
        }
        finally
        {
            screen.Damaged -= Watch;
            await UnplugAsync();
        }
    }

    async Task UnplugAsync()
    {
        try { await qemu.SendAsync("device_del", new JsonObject { ["id"] = Device }); } catch (Exception e) when (e is Failure or TimeoutException) { }
        for (var i = 0; i < 20 && isRunning(); i++)   // Windows lets go of it in a moment
        {
            await Task.Delay(250);
            try { await qemu.SendAsync("blockdev-del", new JsonObject { ["node-name"] = Node }); break; } catch (Exception e) when (e is Failure or TimeoutException) { }
        }
        System.IO.File.Delete(File);
    }

    static Task Rest(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds));

    async Task PressAsync(string chord)
    {
        var keys = KeyNames.Parse(chord, GuestOS.Windows);
        foreach (var key in keys) screen.Key(key, true);
        foreach (var key in keys.Reverse()) screen.Key(key, false);
        await Task.Delay(KeyStrokes.RestAfter(2 * keys.Count) + TimeSpan.FromMilliseconds(50));
    }

    (WindowsCompanionDisk.Note Note, string Step) ReadNote() => WindowsCompanionDisk.ReadNote(System.IO.File.ReadAllBytes(File));

    /// <summary>Waits for a note the test accepts; null when the time is up.</summary>
    async Task<(WindowsCompanionDisk.Note Note, string Step)?> WaitAsync(double seconds, Func<WindowsCompanionDisk.Note, bool> test)
    {
        for (var until = Environment.TickCount64 + seconds * 1000; Environment.TickCount64 < until; await Rest(0.5))
        {
            if (!isRunning()) throw new Failure("It was shut down meanwhile. Start it, then try again.");
            if (ReadNote() is var now && test(now.Note)) return now;
        }
        return null;
    }

    async Task TypeAsync()
    {
        await Rest(3);                // Windows finds the disk
        await PressAsync("shift");    // wakes a dark display
        await Rest(1.5);
        if (!await OpenRunBoxAsync()) { if (companion.IsThere) return; throw new Failure(NotAtDesktop); }
        await screen.TypeAsync(WindowsCompanionDisk.Command);
        await PressAsync("return");

        if (await WaitAsync(20, note => note != WindowsCompanionDisk.Note.None) == null) throw new Failure(NotAtDesktop);
        // Windows asks "Do you want to allow this app to make changes?": No is chosen, Yes is at its left.
        if (ReadNote().Note == WindowsCompanionDisk.Note.Asking)
        {
            await Rest(2.5);
            for (var i = 0; i < 2 && ReadNote().Note == WindowsCompanionDisk.Note.Asking; i++)
            {
                await PressAsync("left"); await Rest(0.2); await PressAsync("return");
                await WaitAsync(8, note => note != WindowsCompanionDisk.Note.Asking);
            }
        }
        if (await WaitAsync(60, note => note != WindowsCompanionDisk.Note.Asking) is not { } going || going.Note == WindowsCompanionDisk.Note.Refused)
            throw new Failure("Windows asked whether Sparehost may make changes, and the answer wasn't Yes. Try again, and choose Yes in its window if it asks.");
        switch (await WaitAsync(180, note => note is WindowsCompanionDisk.Note.Added or WindowsCompanionDisk.Note.Failed))
        {
            case { Note: WindowsCompanionDisk.Note.Added }: break;
            case { } failed: throw new Failure($"Windows stopped while {failed.Step}. Restart it, then try again.");
            default: throw new Failure("Windows took too long to add Sparehost Companion. Restart it, then try again.");
        }
        for (var i = 0; i < 60; i++) { if (companion.IsThere) return; await Rest(0.5); }
        throw new Failure("Sparehost Companion is in Windows but doesn't answer yet. Restart Windows, then try again.");
    }

    /// <summary>True once Windows' Run box is open. It changes the bottom left of the screen and nothing above it; a desktop appearing changes everything.</summary>
    async Task<bool> OpenRunBoxAsync()
    {
        // A start-up screen is still too, so just after a start it looks again for a while.
        for (var tries = 0; tries < 2 || Environment.TickCount64 - startedAt < 120_000; tries++)
        {
            if (!isRunning()) throw new Failure("It was shut down meanwhile. Start it, then try again.");
            if (!await SettledAsync() || companion.IsThere) return false;
            if (tries > 1) await Rest(3);
            byte[] corner = Look(Corner), above = Look(Above);
            await PressAsync("win+r");
            await Rest(1.5);
            if (Difference(corner, Look(Corner)) > 0.01 && Difference(above, Look(Above)) < 0.01) return true;
        }
        return false;
    }

    /// <summary>A Windows still starting changes its screen by itself, which could pass for the Run box: wait until it's still.</summary>
    async Task<bool> SettledAsync()
    {
        var last = Look(All);
        for (int i = 0, still = 0; i < 60; i++)
        {
            await Rest(1);
            var now = Look(All);
            still = Difference(last, now) < 0.004 ? still + 1 : 0;
            if (still == 3) return true;
            last = now;
        }
        return false;
    }

    // MARK: What the screen shows

    /// <summary>A part of the screen, each number a share of its width or height.</summary>
    internal readonly record struct Area(double X, double Y, double Width, double Height);
    static readonly Area All = new(0, 0, 1, 1), Corner = new(0, 0.6, 0.35, 0.33), Above = new(0, 0, 1, 0.55);

    byte[] frame = [];
    byte[] Look(Area area)
    {
        var (width, height) = screen.CopyFrame(ref frame);
        return Thumbnail(frame, width, height, area);
    }

    /// <summary>A small grey copy, 64 by 40, each point the average of what it stands for.</summary>
    internal static byte[] Thumbnail(ReadOnlySpan<byte> picture, int width, int height, Area area)
    {
        const int across = 64, down = 40;
        var small = new byte[across * down];
        if (width < across * 4 || height < down * 4) return small;
        double left = area.X * width, top = area.Y * height, stepX = area.Width * width / across, stepY = area.Height * height / down;
        for (var row = 0; row < down; row++)
            for (var column = 0; column < across; column++)
            {
                long sum = 0, points = 0;
                int fromX = (int)(left + column * stepX), toX = Math.Max(fromX + 1, (int)(left + (column + 1) * stepX));
                int fromY = (int)(top + row * stepY), toY = Math.Max(fromY + 1, (int)(top + (row + 1) * stepY));
                for (var y = fromY; y < Math.Min(toY, height); y++)
                    for (var x = fromX; x < Math.Min(toX, width); x++, points++)
                    {
                        var at = (y * width + x) * 4;
                        sum += (picture[at] * 29 + picture[at + 1] * 150 + picture[at + 2] * 77) >> 8;
                    }
                small[row * across + column] = (byte)(points == 0 ? 0 : sum / points);
            }
        return small;
    }

    /// <summary>How different two of them are, from 0 (the same) to 1.</summary>
    internal static double Difference(byte[] a, byte[] b) => a.Zip(b).Sum(pair => Math.Abs(pair.First - pair.Second)) / (a.Length * 255.0);
}
