using System.Runtime.InteropServices.WindowsRuntime;
using Sparehost.Engine;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Sparehost;

/// <summary>
/// The computer's clipboard: text, and pictures as PNG. Windows gives it only to the window's thread, so every call hops there
/// and back; the engine may call from any thread. Copied files are left alone: they never cross. Never made while
/// SPAREHOST_CLIPBOARD_TEST is set (AppServices gives the engine its private one then).
///
/// What password managers mark as private never goes into a machine. Everything else goes into every running machine with Sync
/// clipboard on, whether its tab is in front or not: the switch is the person's word for it, as in Sparehost for Mac. Someone who
/// copies here and only then turns to the machine's tab finds it there.
/// </summary>
public sealed class WinHostClipboard : IHostClipboard, IDisposable
{
    /// <summary>Marks what came from a machine, so it isn't taken for something the person copied and sent back.</summary>
    const string Mark = "Sparehost.FromMachine";
    /// <summary>
    /// Programs put these beside what Windows should keep out of its history and its cloud clipboard: password managers do. One of
    /// them being there is enough, whatever it says. What came from a machine has them too (Put), so it doesn't go on to another.
    /// </summary>
    static readonly string[] Private = ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    readonly IWindowsClipboard windows;
    int copies, arrivals;

    public event Action? Copied;

    /// <summary>Made on the window's thread.</summary>
    public WinHostClipboard() : this(new WindowsClipboardItself()) { }

    /// <param name="windows">A check hands in a pretend one.</param>
    internal WinHostClipboard(IWindowsClipboard windows)
    {
        this.windows = windows;
        windows.Changed += Changed;
    }

    async void Changed()
    {
        var mine = ++copies;
        try { if (await Patiently(() => Task.FromResult(windows.Get().Contains(Mark)))) return; }
        catch (Exception) { return; }
        // Telling the engine may take it a moment; the window doesn't wait for it. A newer copy tells for itself.
        if (mine == copies && Copied is { } tell) _ = Task.Run(tell);
    }

    /// <summary>
    /// Another program may hold the clipboard open for a moment, and Windows doesn't say when it lets go. So try again a few times,
    /// for about a second in all; the window goes on meanwhile. The last try's error is the caller's.
    /// </summary>
    static async Task<T> Patiently<T>(Func<Task<T>> work)
    {
        foreach (var wait in new[] { 30, 60, 120, 250, 500 })
        {
            try { return await work(); }
            catch (Exception) { await Task.Delay(wait); }
        }
        return await work();
    }

    /// <summary>
    /// The marks and the text are asked for one after the other, and something else may be copied in between: a password would then
    /// pass for what was looked at. So it only counts when the clipboard's number is the same before and after. If it isn't, that
    /// reading is dropped and all is looked at afresh, marks first: a program that hands its text over only when somebody asks
    /// moves the number too, once. A clipboard that keeps changing is left alone; its next change is told again.
    /// </summary>
    public Task<ClipboardContent?> ReadAsync(CancellationToken cancel = default) => OnWindow<ClipboardContent?>(async () =>
    {
        for (var look = 0; look < 3; look++)
        {
            var number = windows.Number;
            var content = await LookAsync();
            if (windows.Number == number) return content;
        }
        return null;
    }, cancel);

    async Task<ClipboardContent?> LookAsync()
    {
        var content = windows.Get();
        if (content.Contains(StandardDataFormats.StorageItems) || Private.Any(content.Contains)) return null;
        byte[]? png = null;
        if (content.Contains(StandardDataFormats.Bitmap))
        {
            var reference = await content.GetBitmapAsync();
            using var stream = await reference.OpenReadAsync();
            png = await ToPng(stream);
        }
        var text = content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
        return text is null && png is null ? null : new ClipboardContent(text, png);
    }

    /// <summary>What a machine sent. If it has to wait and something newer is there by then, from the person or from a machine, that one stays.</summary>
    public Task WriteAsync(ClipboardContent content, CancellationToken cancel = default)
    {
        (int Mine, uint Number)? arrival = null;
        return OnWindow(() => PutAsync(content, arrival ??= (++arrivals, windows.Number)), cancel);
    }

    async Task<bool> PutAsync(ClipboardContent content, (int Mine, uint Number) arrival)
    {
        var package = new DataPackage();
        package.SetData(Mark, "1");
        if (content.Png is { } png)
        {
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
        }
        else if (content.Text is { } text) package.SetText(text);
        else return true;
        if (arrival == (arrivals, windows.Number)) windows.Put(package);
        return true;
    }

    static async Task<byte[]> ToPng(IRandomAccessStream picture)
    {
        var decoder = await BitmapDecoder.CreateAsync(picture);
        using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        using var file = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file);
        encoder.SetSoftwareBitmap(pixels);
        await encoder.FlushAsync();
        var bytes = new byte[file.Size];
        file.Seek(0);
        await file.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    static Task<T> OnWindow<T>(Func<Task<T>> work, CancellationToken cancel)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (cancel.IsCancellationRequested) return Task.FromCanceled<T>(cancel);
        var stop = cancel.Register(() => done.TrySetCanceled(cancel));
        Ui.Post(async () =>
        {
            try { done.TrySetResult(await Patiently(work)); }
            catch (Exception e) { done.TrySetException(e is Failure ? e : new Failure($"The clipboard couldn't be used: {e.Message}")); }
            finally { stop.Dispose(); }
        });
        return done.Task;
    }

    public void Dispose()
    {
        windows.Changed -= Changed;
        (windows as IDisposable)?.Dispose();
    }
}

/// <summary>What Sparehost asks of the clipboard of Windows.</summary>
interface IWindowsClipboard
{
    event Action? Changed;
    /// <summary>Another one each time something is copied.</summary>
    uint Number { get; }
    DataPackageView Get();
    /// <summary>Puts it there, kept out of Windows' clipboard history and cloud clipboard: a machine's text may be a password.</summary>
    void Put(DataPackage package);
}

/// <summary>The person's real one.</summary>
sealed class WindowsClipboardItself : IWindowsClipboard, IDisposable
{
    public event Action? Changed;

    public WindowsClipboardItself()
    {
        if (TestClipboard.IsWanted) throw new InvalidOperationException("a test must not reach the real clipboard");
        Clipboard.ContentChanged += Tell;
    }

    void Tell(object? sender, object args) => Changed?.Invoke();
    public uint Number => GetClipboardSequenceNumber();
    public DataPackageView Get() => Clipboard.GetContent();

    public void Put(DataPackage package)
    {
        if (!Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false })) throw new Failure("Windows didn't take it.");
        Clipboard.Flush();   // it stays there after Sparehost has quit, as anything copied does
    }

    public void Dispose() => Clipboard.ContentChanged -= Tell;

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
}
