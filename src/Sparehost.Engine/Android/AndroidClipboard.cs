using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Emulator = Android.Emulation.Control;

namespace Sparehost.Engine.Android;

/// <summary>
/// Sync clipboard with an Android phone: text, both ways, through the emulator's own clipboard call, so nothing is added to the
/// phone. Only copies made while it is on cross. While it is off, nothing on the phone's or this computer's clipboard is read.
/// </summary>
sealed class AndroidClipboard(IHostClipboard computer, Func<ControlLine?> connect, Action<string> log) : IAsyncDisposable
{
    readonly SemaphoreSlim changing = new(1, 1);
    CancellationTokenSource? stop;
    Task running = Task.CompletedTask;
    /// <summary>The text last sent to the phone or copied on it.</summary>
    string? known;

    public async Task SetAsync(bool on)
    {
        await changing.WaitAsync();
        try
        {
            if (on == stop is not null) return;
            if (on)
            {
                stop = new();
                var cancel = stop.Token;
                running = Task.WhenAll(Task.Run(() => FromPhoneAsync(cancel)), Task.Run(() => ToPhoneAsync(cancel)));
                return;
            }
            await stop!.CancelAsync();
            await running;
            (stop, known) = (null, null);
        }
        finally { changing.Release(); }
    }

    /// <summary>Puts a text on the phone's clipboard. It never comes back as a copy made on the phone.</summary>
    public async Task PutAsync(string text, CancellationToken cancel)
    {
        using var line = connect() ?? throw new Failure("The phone's clipboard doesn't answer. Try again in a few seconds.");
        known = text;
        try { await line.Client.setClipboardAsync(new() { Text = text }, line.Options(cancel, 10)); }
        catch (RpcException) when (!cancel.IsCancellationRequested) { throw new Failure("The phone's clipboard doesn't answer. Try again in a few seconds."); }
    }

    async Task ToPhoneAsync(CancellationToken cancel)
    {
        // Several copies in a row: only the newest matters.
        var copies = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void Copied() => copies.Writer.TryWrite(true);
        computer.Copied += Copied;
        try
        {
            await foreach (var _ in copies.Reader.ReadAllAsync(cancel))
            {
                try
                {
                    var text = (await computer.ReadAsync(cancel))?.Text;
                    if (string.IsNullOrEmpty(text)) { known = null; continue; }   // a picture: Android's line takes text only
                    if (text.Length > AndroidEmulator.ClipboardLimit) { log("clipboard: that text is too long for Android's clipboard"); known = null; continue; }
                    if (text != known) await PutAsync(text, cancel);
                }
                catch (Failure e) { log("clipboard: " + e.Message); }
                catch (Exception e) when (e is not OperationCanceledException) { log("clipboard: this computer's clipboard couldn't be read: " + e.Message); }
            }
        }
        catch (OperationCanceledException) { }
        finally { computer.Copied -= Copied; }
    }

    async Task FromPhoneAsync(CancellationToken cancel)
    {
        string? before = null;   // what the phone's clipboard held when sync was turned on: that stays there
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                using var line = connect();
                if (line is not null)
                {
                    before ??= (await line.Client.getClipboardAsync(new Empty(), line.Options(cancel, 10))).Text;
                    using var call = line.Client.streamClipboard(new Empty(), line.Options(cancel));
                    var first = true;   // the line starts with what is there now, unless that is empty
                    await foreach (var clip in call.ResponseStream.ReadAllAsync(cancel))
                    {
                        var old = first && clip.Text == before;
                        first = false;
                        // Empty: Android clears it an hour after a copy. Known: Sparehost put it there itself.
                        if (clip.Text.Length == 0 || old || clip.Text == known) continue;
                        known = clip.Text;
                        try { await computer.WriteAsync(new(clip.Text, null), cancel); }
                        catch (Exception e) when (e is not OperationCanceledException) { log("clipboard: this computer's clipboard didn't take the text: " + e.Message); }
                    }
                }
            }
            catch (Exception e) when (e is RpcException or IOException or HttpRequestException or ObjectDisposedException or InvalidOperationException) { }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(1000, cancel); } catch (OperationCanceledException) { return; }
        }
    }

    public async ValueTask DisposeAsync() => await SetAsync(false);
}
