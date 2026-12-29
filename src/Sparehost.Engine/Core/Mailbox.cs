using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sparehost.Engine;

using Values = IReadOnlyDictionary<string, string>;

public sealed record MailRequest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("arguments")] Dictionary<string, string> Arguments,
    [property: JsonPropertyName("deadline")] double Deadline)
{
    /// <summary>How long the caller still waits.</summary>
    [JsonIgnore] public TimeSpan Left => TimeSpan.FromSeconds(Math.Max(0, Deadline - Mailbox.Now));
}

public sealed record MailReply(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("values")] Dictionary<string, string> Values,
    [property: JsonPropertyName("error")] string? Error);

/// <summary>
/// A folder two processes talk through: the caller writes request-ID.json, the owner of the machine answers with reply-ID.json.
/// No network listener, no credentials. The files are the Mac app's: IDs in capitals, the deadline in seconds since 2001.
/// </summary>
public sealed class Mailbox
{
    static readonly DateTime Epoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static double Now => (DateTime.UtcNow - Epoch).TotalSeconds;
    readonly string folder;
    /// <summary>Questions that were taken, but whose files another program keeps from being removed.</summary>
    readonly HashSet<string> taken = [];

    public Mailbox(string folder, bool create = false)
    {
        this.folder = folder;
        if (create) Store.Private(folder);
        if (!Directory.Exists(folder) || new DirectoryInfo(folder).LinkTarget is not null) throw new Failure($"Cannot open mailbox {folder}");
    }

    // MARK: Files

    string Place(string name) =>
        name is "" or "." or ".." || name.Contains('/') || name.Contains('\\') || name.Contains('\0') ? throw new Failure("Invalid mailbox filename") : Path.Combine(folder, name);

    /// <summary>In one step: a reader never sees half a file, and a link in its place is replaced, not followed.</summary>
    public void Write(byte[] data, string name)
    {
        var place = Place(name);
        var part = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = new FileStream(part, options)) file.Write(data);
            Files.Put(part, place);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { File.Delete(part); throw new Failure("Cannot write mailbox file"); }
    }

    /// <summary>Null when there is no such file. Links and oversized files are refused.</summary>
    public byte[]? Read(string name, int limit = 1 << 20)
    {
        try { return Read(name, limit, Files.Read); }
        catch (IOException) { throw new Failure("Mailbox read failed"); }
    }

    byte[]? Read(string name, int limit, Func<string, byte[]> read)
    {
        var file = new FileInfo(Place(name));
        try
        {
            if (file.LinkTarget is not null) throw new Failure("Cannot read mailbox file (symlinks are rejected)");
            if (!file.Exists) return null;
            if (file.Length > limit) throw new Failure("Invalid or oversized mailbox file");
            return read(file.FullName);
        }
        catch (FileNotFoundException) { return null; }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return null; }   // what Windows says of a file that is just being deleted
    }

    public void Remove(string name)
    {
        try { Files.Delete(Place(name)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
    }

    // MARK: Asking

    /// <summary>
    /// Asks the owner of the mailbox and waits for its answer. Throws Failure with the owner's words, or "Timed out waiting for ..."
    /// when nobody answers. <paramref name="alive"/>, looked at once a second, ends the wait early when nobody is left to answer.
    /// </summary>
    public static async Task<Values> AskAsync(string folder, string action, Values? arguments = null, TimeSpan? timeout = null,
        Func<bool>? alive = null, CancellationToken cancel = default)
    {
        var box = new Mailbox(folder);
        return await box.AskAsync(NewId(), action, arguments, timeout ?? TimeSpan.FromSeconds(15), alive, cancel);
    }

    internal static string NewId() => Guid.NewGuid().ToString("D").ToUpperInvariant();

    internal async Task<Values> AskAsync(string id, string action, Values? arguments, TimeSpan timeout, Func<bool>? alive = null, CancellationToken cancel = default)
    {
        string question = $"request-{id}.json", answer = $"reply-{id}.json";
        var request = new MailRequest(id, action, arguments?.ToDictionary() ?? [], Now + timeout.TotalSeconds);
        try
        {
            Write(JsonSerializer.SerializeToUtf8Bytes(request, EngineJson.Options), question);
            // Most answers land within a tenth of a second; slow ones are looked for less often.
            double wait = 2, sinceAlive = 0;
            while (Now < request.Deadline)
            {
                if (Read(answer) is { } data)
                {
                    var reply = JsonSerializer.Deserialize<MailReply>(data, EngineJson.Options);
                    if (reply?.Id != id) throw new Failure("Mismatched reply");
                    return reply.Ok ? reply.Values : throw new Failure(reply.Error ?? "Action failed");
                }
                await Task.Delay(TimeSpan.FromMilliseconds(wait), cancel);
                sinceAlive += wait;
                wait = Math.Min(25, wait * 1.5);
                if (alive is not null && sinceAlive >= 1000)
                {
                    sinceAlive = 0;
                    if (!alive() && Read(answer) is null) throw new Failure("It was shut down meanwhile. Start it, then try again.");
                }
            }
            throw new Failure($"Timed out waiting for {action}. Ensure the VM is running and the guest helper is open in its logged-in desktop.");
        }
        finally { Remove(question); Remove(answer); }
    }

    // MARK: Answering

    /// <summary>
    /// The questions waiting now, the most urgent first. Taking one removes its file; late or odd ones are dropped. A file that
    /// can't be removed yet is tried again the next time, but its question is given only once. Nothing here waits: a file
    /// somebody else holds must not hold up "stop".
    /// </summary>
    public IReadOnlyList<MailRequest> Requests()
    {
        var found = new List<MailRequest>();
        taken.RemoveWhere(TakeAway);
        foreach (var name in Directory.EnumerateFiles(folder, "request-*.json").Select(path => Path.GetFileName(path)).Where(name => !taken.Contains(name)).Take(32).ToList())
        {
            try
            {
                if (Read(name, 262_144, Files.ReadNow) is { } data && JsonSerializer.Deserialize<MailRequest>(data, EngineJson.Options) is { Action: not null } request
                    && name == $"request-{request.Id}.json" && Guid.TryParse(request.Id, out _) && request.Deadline > Now)
                    found.Add(request with { Arguments = request.Arguments ?? [] });
            }
            catch (IOException) when (OperatingSystem.IsWindows()) { continue; }   // held by another program: not read yet, so not taken either
            catch (Exception e) when (e is JsonException or Failure or IOException) { }
            if (!TakeAway(name)) taken.Add(name);
        }
        return found.OrderBy(request => request.Deadline).ToList();
    }

    /// <summary>One try; false when the file is still there.</summary>
    bool TakeAway(string name)
    {
        try { File.Delete(Place(name)); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Respond(string id, Values values) => Write(JsonSerializer.SerializeToUtf8Bytes(new MailReply(id, true, values.ToDictionary(), null), EngineJson.Options), $"reply-{id}.json");
    public void Refuse(string id, string error) => Write(JsonSerializer.SerializeToUtf8Bytes(new MailReply(id, false, [], error), EngineJson.Options), $"reply-{id}.json");
}

/// <summary>
/// Answers a mailbox's questions until it is disposed. Questions of one lane are answered one after the other, in order (a
/// key press waits for the text typed before it); the rest at once, so a long one never holds up "stop".
/// </summary>
public sealed class MailboxServer : IAsyncDisposable
{
    readonly Mailbox box;
    readonly Func<MailRequest, Task<Values>> answer;
    readonly CancellationTokenSource end = new();
    readonly Task loop;
    readonly HashSet<Task> busy = [];
    Task lane = Task.CompletedTask;

    /// <param name="folder">Made if missing; answers an earlier owner left in it are removed.</param>
    /// <param name="answer">Gives the answer's values, or throws with the words for the person.</param>
    /// <param name="ordered">Which questions share the lane.</param>
    public MailboxServer(string folder, Func<MailRequest, Task<Values>> answer, Func<MailRequest, bool>? ordered = null)
    {
        box = new Mailbox(folder, create: true);
        this.answer = answer;
        // Only answers and half-written files: a question may already be waiting for this owner.
        foreach (var old in Directory.EnumerateFiles(folder).Select(path => Path.GetFileName(path)).Where(name => name.StartsWith("reply-") || name.EndsWith(".tmp")).ToList()) box.Remove(old);
        loop = Task.Run(() => ServeAsync(ordered ?? (_ => false)));
    }

    async Task ServeAsync(Func<MailRequest, bool> ordered)
    {
        while (!end.IsCancellationRequested)
        {
            try
            {
                foreach (var request in box.Requests())
                {
                    Task task;
                    if (ordered(request)) { var before = lane; task = lane = Task.Run(async () => { await before; await AnswerAsync(request); }); }
                    else task = Task.Run(() => AnswerAsync(request));
                    lock (busy) busy.Add(task);
                    _ = task.ContinueWith(done => { lock (busy) busy.Remove(done); }, TaskScheduler.Default);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // its folder is being deleted
            try { await Task.Delay(100, end.Token); } catch (OperationCanceledException) { }
        }
    }

    async Task AnswerAsync(MailRequest request)
    {
        try
        {
            try { box.Respond(request.Id, await answer(request)); }
            catch (Exception e) { box.Refuse(request.Id, e.Message); }
        }
        catch (Failure) { }   // the folder is gone: nobody is left to read it
    }

    /// <summary>Stops listening, and gives answers being written a moment to be finished.</summary>
    public async ValueTask DisposeAsync()
    {
        if (end.IsCancellationRequested) return;
        end.Cancel();
        await loop;
        Task[] left;
        lock (busy) left = [.. busy];
        await Task.WhenAny(Task.WhenAll(left), Task.Delay(2000));
    }
}
