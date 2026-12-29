using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine;

/// <summary>
/// settings.json in the root: one flat list of keys, the ones the Mac app uses ("fullScreenBar", "vm.NAME.sound"). The app and
/// the command line write it at the same time, so it is read again for every question, and a change is made under a lock:
/// read, change one key, put the new file in place in one step.
/// </summary>
public sealed class SettingsFile(Store store) : IDisposable
{
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly string file = Path.Combine(store.Root, "settings.json");
    readonly object gate = new();
    FileSystemWatcher? watcher;
    Action? changed;

    public static string MachineKey(string machine, string key) => $"vm.{machine}.{key}";

    /// <summary>The file changed, here or in another process. Raised on any thread; watching starts with the first listener.</summary>
    public event Action? Changed
    {
        add { lock (gate) { changed += value; Watch(); } }
        remove { lock (gate) changed -= value; }
    }

    public bool? Bool(string key) => Read()[key] is JsonValue value && value.TryGetValue<bool>(out var on) ? on : null;
    public double? Number(string key) => Read()[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
    public string? Text(string key) => Read()[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Sets a key; null removes it.</summary>
    public void Set(string key, JsonNode? value) => Change(all => { if (value is null) all.Remove(key); else all[key] = value; });

    /// <summary>Forgets a deleted machine's settings.</summary>
    public void RemoveMachine(string machine) => Change(all =>
    {
        foreach (var key in all.Select(pair => pair.Key).Where(key => key.StartsWith(MachineKey(machine, ""), StringComparison.Ordinal)).ToList()) all.Remove(key);
    });

    JsonObject Read()
    {
        try { return Parse(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }
    JsonObject Parse() => File.Exists(file) ? JsonNode.Parse(Files.Read(file)) as JsonObject ?? [] : [];

    /// <summary>
    /// For a change. On Windows another program (a virus scanner, a backup) can keep the file closed to us; taking that for an
    /// empty file would throw every setting away, so the change is refused instead.
    /// </summary>
    JsonObject ReadToChange()
    {
        if (!OperatingSystem.IsWindows()) return Read();
        try { return Parse(); }
        catch (JsonException) { return []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new Failure("Sparehost's settings are busy. Try again."); }
    }

    void Change(Action<JsonObject> change)
    {
        store.Prepare();
        using (var turn = Turn())
        {
            var all = ReadToChange();
            if (all.Count == 0 && File.Exists(file) && new FileInfo(file).Length > 4)
                File.Copy(file, file + ".unreadable", overwrite: true);   // never write over what couldn't be read without keeping it
            change(all);
            var part = $"{file}.part-{Environment.ProcessId}";
            File.WriteAllText(part, all.ToJsonString(Pretty));
            Files.Put(part, file);
        }
        Action? tell;
        lock (gate) tell = changed;
        tell?.Invoke();
    }

    FileLock Turn()
    {
        var path = Path.Combine(store.Root, "settings.lock");
        for (var i = 0; i < 100; i++) if (FileLock.Attempt(path) is { } turn) return turn; else Thread.Sleep(20);
        throw new Failure("Sparehost's settings are busy. Try again.");
    }

    void Watch()
    {
        if (watcher is not null) return;
        try
        {
            store.Prepare();
            watcher = new FileSystemWatcher(store.Root, "settings.json") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            // Every write puts a new file in place (a rename).
            FileSystemEventHandler tell = (_, _) => { Action? listeners; lock (gate) listeners = changed; listeners?.Invoke(); };
            watcher.Created += tell; watcher.Changed += tell;
            watcher.Renamed += (_, _) => tell(this, null!);
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { watcher = null; }   // no watch left on this computer: changes made here still show
    }

    public void Dispose() { lock (gate) { watcher?.Dispose(); watcher = null; changed = null; } }
}
