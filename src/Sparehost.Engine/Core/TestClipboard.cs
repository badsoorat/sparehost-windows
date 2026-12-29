namespace Sparehost.Engine;

/// <summary>
/// "This computer's clipboard" for tests (SPAREHOST_CLIPBOARD_TEST is set): the text of ROOT/test-clipboard.txt. Changing the file
/// from outside counts as copying; what a machine sends is written to it. The person's real clipboard is never touched.
/// </summary>
public sealed class TestClipboard : IHostClipboard, IDisposable
{
    public static bool IsWanted => Environment.GetEnvironmentVariable("SPAREHOST_CLIPBOARD_TEST") is { Length: > 0 };

    readonly string file;
    readonly Timer timer;
    readonly object gate = new();
    string? known;

    public TestClipboard(Store store)
    {
        store.Prepare();
        file = Path.Combine(store.Root, "test-clipboard.txt");
        known = Text();
        timer = new Timer(_ => Look(), null, 200, 200);
    }

    public event Action? Copied;

    public Task<ClipboardContent?> ReadAsync(CancellationToken cancel = default) => Task.FromResult(Text() is { } text ? new ClipboardContent(text, null) : null);

    public Task WriteAsync(ClipboardContent content, CancellationToken cancel = default)
    {
        lock (gate)
        {
            known = content.Text ?? "";
            File.WriteAllText(file + ".part", known);
            Files.Put(file + ".part", file);
        }
        return Task.CompletedTask;
    }

    void Look()
    {
        lock (gate)
        {
            var text = Text();
            if (text is null || text == known) return;
            known = text;
        }
        Copied?.Invoke();
    }

    string? Text() { try { return OperatingSystem.IsWindows() ? System.Text.Encoding.UTF8.GetString(Files.Read(file)) : File.ReadAllText(file); } catch (IOException) { return null; } }

    public void Dispose() => timer.Dispose();
}

/// <summary>For a machine whose owner has no desktop to share a clipboard with: nothing is copied and nothing arrives.</summary>
public sealed class NoClipboard : IHostClipboard
{
    public event Action? Copied { add { } remove { } }
    public Task<ClipboardContent?> ReadAsync(CancellationToken cancel = default) => Task.FromResult<ClipboardContent?>(null);
    public Task WriteAsync(ClipboardContent content, CancellationToken cancel = default) => Task.CompletedTask;
}
