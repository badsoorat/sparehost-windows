using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Sparehost.Engine.Apple;

/// <summary>
/// Sync clipboard with an iPhone: text, both ways, through the phone's control service. Only copies made while it is on cross.
/// While it is off, nothing on the phone's or this computer's clipboard is read. The service can't tell when something is
/// copied, so the phone is asked every second.
/// </summary>
/// <param name="connect">The phone's service once it is ready; null until then.</param>
internal sealed class PhoneClipboard(IHostClipboard computer, Func<IPhoneService?> connect, Action<string> log, TimeSpan? every = null) : IAsyncDisposable
{
    /// <summary>Longer texts stay where they are. Sparehost's own limit: the service names none.</summary>
    internal const int Longest = 1 << 20;

    readonly SemaphoreSlim changing = new(1, 1);
    /// <summary>One question to the phone at a time, so an answer from before a text was sent never counts as a new copy.</summary>
    readonly SemaphoreSlim turn = new(1, 1);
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
            stop.Dispose();
            (stop, known) = (null, null);
        }
        finally { changing.Release(); }
    }

    async Task PutAsync(string text, CancellationToken cancel)
    {
        var phone = connect() ?? throw new Failure("The phone is still starting. Copy it again when it is ready.");
        await turn.WaitAsync(cancel);
        try
        {
            if (text == known) return;
            var before = known;
            known = text;
            try { await phone.CallAsync("clipboard.set", new JsonObject { ["text"] = text }, cancel); }
            catch { known = before; throw; }
        }
        finally { turn.Release(); }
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
                    if (string.IsNullOrEmpty(text)) continue;   // a picture: only text crosses
                    if (text.Length > Longest) { log("clipboard: that text is too long to send to the phone"); continue; }
                    await PutAsync(text, cancel);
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
        string? count = null;   // the phone's count when sync was turned on: what was copied before that stays there
        var quiet = false;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                if (connect() is { } phone)
                {
                    string? fresh = null;
                    await turn.WaitAsync(cancel);
                    try
                    {
                        var clip = await phone.CallAsync("clipboard.get", null, cancel);
                        var (now, text) = Read(clip);
                        // Known: Sparehost put it there itself, or passed it on already.
                        if (count is not null && now != count && !string.IsNullOrEmpty(text) && text != known && text.Length <= Longest) known = fresh = text;
                        else if (now != count && text != known) known = null;   // the phone holds something else now, so the same text can be sent again
                        (count, quiet) = (now, false);
                    }
                    finally { turn.Release(); }
                    if (fresh is not null)
                        try { await computer.WriteAsync(new(fresh, null), cancel); }
                        catch (Exception e) when (e is not OperationCanceledException) { log("clipboard: this computer's clipboard didn't take the text: " + e.Message); }
                }
            }
            catch (Failure e) { if (!quiet) log("clipboard: " + e.Message); quiet = true; }   // said once, not every second
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(every ?? TimeSpan.FromSeconds(1), cancel); } catch (OperationCanceledException) { return; }
        }
    }

    static (string Count, string? Text) Read(JsonElement clip)
    {
        if (clip.ValueKind != JsonValueKind.Object || !clip.TryGetProperty("change_count", out var count)) throw new Failure("The phone's clipboard gave an answer Sparehost doesn't know.");
        return (count.ToString(), clip.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null);
    }

    public async ValueTask DisposeAsync() => await SetAsync(false);
}
