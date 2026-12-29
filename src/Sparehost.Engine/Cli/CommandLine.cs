using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparehost.Engine;

using Values = IReadOnlyDictionary<string, string>;

/// <summary>
/// `sparehost ...`. The commands, their JSON and their words are the Mac app's, so one agent skill drives both. Results go to
/// standard output as JSON; progress and "sparehost: MESSAGE" errors go to standard error, with exit code 1.
/// What is printed may repeat what a system inside a machine said, so it goes through PlainText first.
/// </summary>
public static class CommandLine
{
    /// <summary>What tests swap: the kinds of machine, where words go, and how this program is started again.</summary>
    internal sealed record Seams(Func<GuestOS, IMachineKind> Kinds, OwnProgram? Program = null, TextWriter? Out = null, TextWriter? Error = null, string? Home = null);

    /// <param name="args">The words after "sparehost".</param>
    /// <param name="realClipboard">This computer's clipboard, asked for only by a process that comes to own a machine.</param>
    public static Task<int> RunAsync(string[] args, Func<IHostClipboard>? realClipboard = null) => RunAsync(args, realClipboard, new Seams(Kinds.For));

    internal static async Task<int> RunAsync(string[] args, Func<IHostClipboard>? realClipboard, Seams seams)
    {
        var command = args.FirstOrDefault() ?? "help";
        // The owner of a machine, and a setup the app started, live on after the terminal or the app they came from.
        if (command == "__run" || Environment.GetEnvironmentVariable("SPAREHOST_OWN_SESSION") == "1") Processes.LeaveTerminal();
        if (OperatingSystem.IsWindows() && seams.Out is null) UseUnicode();
        var run = new Run(realClipboard, seams);
        try { return await run.DoAsync(command, args.Skip(1).ToArray()); }
        catch (Exception e) when (e is Failure or IOException or UnauthorizedAccessException or JsonException)
        {
            run.Error.WriteLine($"sparehost: {PlainText.Line(e.Message)}");
            return 1;
        }
    }

    /// <summary>
    /// Windows: a terminal shows every letter, whatever its code page is, and that code page stays as it was. Into a pipe or a
    /// file goes UTF-8, as on Linux.
    /// </summary>
    static void UseUnicode()
    {
        var plain = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (!Console.IsOutputRedirected || !Console.IsErrorRedirected) Console.OutputEncoding = System.Text.Encoding.Unicode;
        if (Console.IsOutputRedirected) Console.SetOut(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), plain) { AutoFlush = true }));
        if (Console.IsErrorRedirected) Console.SetError(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardError(), plain) { AutoFlush = true }));
    }

    sealed class Run(Func<IHostClipboard>? realClipboard, Seams seams)
    {
        readonly Store store = new(seams.Home);
        TextWriter Out => seams.Out ?? Console.Out;
        public TextWriter Error => seams.Error ?? Console.Error;
        HostServices? services;
        HostServices Host => services ??= new(store, new MachineSwitches(store), new NoClipboard());

        public async Task<int> DoAsync(string command, string[] words)
        {
            switch (command)
            {
                case "help" or "--help" or "-h": Out.WriteLine(OperatingSystem.IsWindows() ? HelpOnWindows : Help); return 0;
                case "version" or "--version": Out.WriteLine($"sparehost {AppVersion.Text}"); return 0;
                case "ls" or "list": List(words); return 0;
                case "create": return await CreateAsync(words);
                case "start": await StartAsync(words); return 0;
                case "__run": return await OwnAsync(words);
                case "status": await StatusAsync(words); return 0;
                case "stop": await StopAsync(words); return 0;
                case "settings": await SettingsAsync(words); return 0;
                case "set": await SetAsync(words); return 0;
                case "action": await ActionAsync(words); return 0;
                case "ask": await AskAsync(words); return 0;
                case "updates": await UpdatesAsync(words); return 0;
                case "adb": return await AdbAsync(words);
                case "doctor" when OperatingSystem.IsWindows(): Doctor(words); return 0;
                case "up" or "setup" or "image" or "display" or "view" or "show" or "hide" or "pause" or "resume" or "doctor" or "installers" or "mcp" or "skills" or "guest":
                    throw new Failure($"“{command}” isn't in Sparehost for {(OperatingSystem.IsWindows() ? "Windows" : "Ubuntu")}. Run sparehost help.");
                default: throw new Failure($"Unknown command: {command}. Run sparehost help.");
            }
        }

        // MARK: Output

        static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        void Print(IEnumerable<KeyValuePair<string, string>> values) =>
            Out.WriteLine(new JsonObject(values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)PlainText.Lines(pair.Value)))).ToJsonString(Pretty));
        void Print(params (string Key, string Value)[] values) => Print(values.Select(pair => KeyValuePair.Create(pair.Key, pair.Value)));

        // MARK: Machines

        /// <summary>False for an iPhone that another tool made: only that tool knows its size.</summary>
        bool KnowsStorage(Machine machine) => machine.Guest != GuestOS.IOS || Apple.IPhoneKind.KnowsStorage(store, machine);

        void List(string[] words)
        {
            _ = new Arguments(words);
            var list = new JsonArray();
            foreach (var machine in store.All((folder, why, _) => Error.WriteLine($"sparehost: {Store.LeftOut(folder, why)}{(Store.IsAllowed(folder) && store.IsRunning(folder) ? $" It is on: sparehost stop {folder} shuts it down." : "")}"), Files.Read))
            {
                var entry = JsonSerializer.SerializeToNode(machine, EngineJson.Options)!.AsObject();
                entry["os"] = machine.Guest.Word();
                if (!KnowsStorage(machine)) entry.Remove("diskGiB");
                // machine.json says "installed" once the machine is made; Apple's installer comes after that.
                if (machine.Guest == GuestOS.MacOS && Apple.MacKind.IsInstallPending(store, machine.Name)) entry["installed"] = false;
                entry["spaceUsedBytes"] = DiskSpace.Used(store.Directory(machine.Name));
                list.Add(new JsonObject(entry.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))));
            }
            Out.WriteLine(list.ToJsonString(Pretty));
        }

        Failure SettingUp(string name) => new($"“{name}” is still being set up. Try again once it has started for the first time.");

        /// <summary>The machine a command names; `running`: it has to be on.</summary>
        Machine Find(string name, bool running = false)
        {
            if (!store.Exists(name) && store.IsSettingUp(name)) throw SettingUp(name);
            var machine = store.Load(name);
            if (!machine.Installed && store.IsSettingUp(name)) throw SettingUp(name);
            if (running && !store.IsRunning(name)) throw new Failure($"VM '{name}' is stopped. Start it with: sparehost start {name}");
            return machine;
        }

        /// <summary>For what its owner answers by itself: one that is on needs no readable machine.json for that.</summary>
        void FindForOwner(string name, bool running = false) { if (!store.IsRunning(name) || store.IsSettingUp(name)) Find(name, running); }

        Task<Values> AskOwnerAsync(string name, string action, Dictionary<string, string>? arguments = null, double seconds = 5) =>
            Mailbox.AskAsync(MachineSettings.HostControl(store, name), action, arguments, TimeSpan.FromSeconds(seconds), () => store.IsRunning(name));

        async Task<int> CreateAsync(string[] words)
        {
            var request = CreateArguments.Parse(words, Host.Info);
            var kind = seams.Kinds(request.Os);
            if (kind.Unavailable(Host.Info) is { } why) throw new Failure(why);
            // Apple's systems on a PC are the person's own decision, made once in the app.
            if (request.Os is GuestOS.MacOS or GuestOS.IOS && !Apple.AppleNotice.IsAgreed(store)) throw new Failure(Apple.AppleNotice.NotAgreed);
            store.Prepare();
            using var setup = FileLock.Take(store.SetupLock(request.Name));
            var folder = store.Directory(request.Name);
            if (store.Exists(request.Name) && store.Load(request.Name) is var before && (before.Installed || before.Guest != request.Os))
                throw new Failure($"“{request.Name}” already exists. Choose another name.");
            // An unfinished try's files go, or are used again, so their space counts as free.
            if (ResourcePlan.DiskRefusal(request.Os, Host.Info, DiskSpace.Free(store.Root) + DiskSpace.Used(folder), 0) is { } full) throw new Failure(full);

            // Its lines go into a file too, for an app that opens while it works (SetupJob).
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var log = new StreamWriter(store.SetupLog(request.Name), options) { AutoFlush = true, NewLine = "\n" };
            log.WriteLine(JsonSerializer.Serialize(new SetupJob.Header(Environment.ProcessId, request), EngineJson.Options));
            void Say(string line) { line = PlainText.Line(line); lock (log) { log.WriteLine(line); Error.WriteLine(line); } }

            using var stop = new CancellationTokenSource();
            var signal = 0;
            using var signals = OnSignals((number, again) =>
            {
                if (again) Environment.Exit(128 + number);   // the person asked twice: at once
                signal = number;
                stop.Cancel();
            }, $"The setup of “{request.Name}” is stopping.");
            try
            {
                await kind.CreateAsync(request, Host, Say, stop.Token);
                return 0;
            }
            catch (Exception e)
            {
                // The program's own mistakes are said like the rest: the app shows this line on the machine's card.
                Say($"sparehost: {(signal != 0 ? "Setup stopped." : e.Message)}");
                return signal != 0 ? 128 + signal : 1;
            }
        }

        /// <summary>
        /// Calls back with 2 (Ctrl+C), 15 (asked to end) or 1 (its terminal closed) instead of ending at once: the first time, and
        /// with true when the person asks again (EndWishes). On Linux that is a second Ctrl+C only: SIGTERM comes from the system too.
        ///
        /// Windows has no signals. There 2 is Ctrl+C or Ctrl+Break; 1 a closed terminal window; 15 comes from Processes.AskToEnd
        /// (an event, which only Sparehost sends, for the person) and, for work that says in <paramref name="holdsUp"/> what it is
        /// still doing, from the end of the session (a hidden window). Windows ends the process as soon as a closed terminal or an
        /// ending session has its answer, so these two are answered only when the work is done: when what this returns is disposed.
        /// </summary>
        static IDisposable OnSignals(Action<int, bool> asked, string? holdsUp = null)
        {
            var wishes = new EndWishes(asked);
            var all = new List<IDisposable>();
            var done = new ManualResetEventSlim();
            void On(PosixSignal signal, int number, string? person = null, bool wait = false) => all.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                wishes.Hear(number, person);
                if (wait) done.Wait(PoliteTime);
            }));
            var windows = OperatingSystem.IsWindows();
            On(PosixSignal.SIGINT, 2, EndWishes.Keys); On(PosixSignal.SIGTERM, 15, wait: windows); On(PosixSignal.SIGHUP, 1, wait: windows);
            if (OperatingSystem.IsWindows())
            {
                On(PosixSignal.SIGQUIT, 2, EndWishes.Keys);
                all.Add(Processes.OnAskedToEnd(() => wishes.Hear(15, EndWishes.Command)));
                if (holdsUp is not null) all.Add(new SessionEnd(holdsUp, () => wishes.Hear(15), PoliteTime));
            }
            return new Together(done, all);
        }
        sealed class Together(ManualResetEventSlim done, List<IDisposable> all) : IDisposable { public void Dispose() { done.Set(); all.ForEach(one => one.Dispose()); } }
        /// <summary>What the end of a session is held up for at most: the minute a machine gets to shut down, and a moment to clean up.</summary>
        static readonly TimeSpan PoliteTime = TimeSpan.FromSeconds(75);

        async Task StartAsync(string[] words)
        {
            var given = new Arguments(words, ["window"]);
            var name = given.MachineName(store.DefaultName);
            var machine = Find(name);
            if (!machine.Installed) throw new Failure($"“{name}” isn't set up: its setup stopped before it was done. Run the same sparehost create again.");
            var app = AppControl.IsRunning(store);
            if (store.IsRunning(name))
            {
                if (given.Has("window") && app) await AppControl.OpenAsync(store, name, start: false, show: true, default);
                Print(("name", name), ("state", "already-running"));
                return;
            }
            if (app) { Print(await AppControl.OpenAsync(store, name, start: true, show: given.Has("window"), default)); return; }
            if (given.Has("window")) throw new Failure($"Open Sparehost first to see “{name}” in a window. Without --window it starts here.");

            var folder = store.Directory(name);
            var log = Path.Combine(folder, "runtime.log");
            var from = File.Exists(log) ? new FileInfo(log).Length : 0;
            using var owner = (seams.Program ?? OwnProgram.Current).StartInto(log, store, ["__run", name]);
            // Said now, in its log too, and not found out when the machine is suddenly off.
            var tied = owner.StaysWithStarter
                ? $"The terminal or program that started “{name}” doesn't let go of what it starts: when it closes, “{name}” may be turned off with it. To avoid that, start it in Sparehost's window or from another terminal." : null;
            if (tied is not null) RuntimeLog.Append(folder, tied);
            Store.Private(Path.Combine(folder, "host-control"));
            Values values;
            try
            {
                // Raising its storage, or an update of its own, can take a while before it says "running".
                var limit = Stopwatch.StartNew();
                do
                {
                    // A phone's first start without a graphics chip can take over ten minutes.
                    if (limit.Elapsed > TimeSpan.FromMinutes(machine.IsPhone ? 15 : 5)) throw new Failure("Timed out waiting for it to start");
                    values = await Mailbox.AskAsync(Path.Combine(folder, "host-control"), "status", null, TimeSpan.FromSeconds(60), () => !owner.HasExited);
                    if (values.GetValueOrDefault("state") != "running") await Task.Delay(200);
                }
                while (values.GetValueOrDefault("state") == "starting");
            }
            catch (Failure e)
            {
                // Its own words, if it ended with some.
                if (owner.WaitForExit(2000) && LastError(log, from) is { } own) e = new Failure(own);
                e = new Failure(PlainText.Line(e.Message, 1000));   // so where the details are is always said
                throw new Failure($"VM did not become ready: {e.Message.TrimEnd('.')}. Details: {log}");
            }
            Print(tied is null ? values : new Dictionary<string, string>(values) { ["note"] = tied });
        }

        static string? LastError(string log, long from)
        {
            if (!File.Exists(log)) return null;
            using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Position = Math.Min(from, file.Length);
            const string mark = "sparehost: ";
            return new StreamReader(file).ReadToEnd().Split('\n').LastOrDefault(line => line.StartsWith(mark, StringComparison.Ordinal))?[mark.Length..].TrimEnd('\r');
        }

        /// <summary>`__run NAME`: this process is the machine's owner until it has stopped.</summary>
        async Task<int> OwnAsync(string[] words)
        {
            var name = new Arguments(words).MachineName(store.DefaultName);
            var machine = Find(name);
            IHostClipboard clipboard = TestClipboard.IsWanted ? new TestClipboard(store) : realClipboard?.Invoke() ?? new NoClipboard();
            services = new(store, new MachineSwitches(store), clipboard);
            await using var host = MachineHost.Open(name, seams.Kinds(machine.Guest), services);
            using var signals = OnSignals((_, again) => Task.Run(() => LeaveAsync(host, politely: !again)), $"“{machine.Title}” is shutting down.");
            await host.StartAsync();
            await host.Stopped;
            if (host.Error is { } error) throw new Failure(error);
            return 0;
        }

        /// <summary>
        /// The computer is logging out or shutting down: the machine gets a minute to shut down, then it is turned off. One that is
        /// shutting down already (`sparehost stop`) gets that minute too.
        /// </summary>
        static async Task LeaveAsync(MachineHost host, bool politely)
        {
            if (politely)
            {
                var asked = true;
                // A refusal means that it is on its way already, or that it can't be asked at all; then a minute would change nothing.
                try { await host.RequestStopAsync(); } catch (Exception) { asked = host.State == RunState.Stopping; }
                if (asked) await Task.WhenAny(host.Stopped, Task.Delay(TimeSpan.FromMinutes(1)));
            }
            if (!host.Stopped.IsCompleted) await host.TurnOffAsync();
        }

        async Task StatusAsync(string[] words)
        {
            var name = new Arguments(words).MachineName(store.DefaultName);
            FindForOwner(name);
            if (!store.IsRunning(name)) { Print(("name", name), ("state", "stopped")); return; }
            Print(await AskOwnerAsync(name, "status"));
        }

        async Task StopAsync(string[] words)
        {
            var given = new Arguments(words, ["force"]);
            var name = given.MachineName(store.DefaultName);
            FindForOwner(name, running: true);
            var force = given.Has("force");
            var answer = await AskOwnerAsync(name, "stop", new() { ["force"] = force ? "true" : "false" }, 30);
            // "stopped" is said once it can be started again.
            for (var i = 0; force && i < 50 && store.IsRunning(name); i++) await Task.Delay(100);
            // Another program shuts these down and can fail at it, minutes later: that is this command's failure. It waits a little longer than that program may take.
            GuestOS? guest = null;
            try { guest = store.Load(name).Guest; }
            catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or Failure) { }   // a file that broke since it started: only asked, as before
            if (!force && guest is GuestOS.MacOS or GuestOS.IOS)
            {
                await MachineHost.ShutDownElsewhereAsync(store, name, canRefuse: true, TimeSpan.FromMinutes(6));
                if (!store.IsRunning(name)) answer = new Dictionary<string, string> { ["state"] = "stopped" };
            }
            Print(answer);
        }

        // MARK: Settings

        async Task SettingsAsync(string[] words)
        {
            var given = new Arguments(words);
            if (given.Plain.Count > 1) throw new Failure("Usage: sparehost settings [NAME]");
            var all = new Dictionary<string, string>();
            if (given.Plain.Count == 0)
            {
                using var app = new AppSettings(store);
                foreach (var setting in SettingsCatalog.All.Where(setting => setting.Scope == SettingScope.App)) all[setting.Name] = app.IsOn(setting.Name) ? "on" : "off";
                all["virtual-machines"] = all["virtual-macs"] = string.Join(", ", store.All().Select(machine => machine.Name));   // the second is the Mac app's older name for it
                all["version"] = AppVersion.Text;
                all["hint"] = "sparehost settings NAME lists a virtual machine's; sparehost set SETTING on|off changes one.";
                Print(all);
                return;
            }
            var name = given.MachineName("");
            var machine = Find(name);
            var running = store.IsRunning(name);
            all["name"] = name; all["title"] = machine.Title; all["running"] = running ? "true" : "false";
            all["memory"] = $"{machine.MemoryGiB} GB"; all["cores"] = machine.Cpu.ToString(); all["os"] = machine.Guest.Word();
            if (KnowsStorage(machine)) all["disk"] = $"up to {machine.DiskGiB} GB";
            var settings = SettingsCatalog.Of(machine.Guest);
            foreach (var setting in settings) if (MachineSettings.Current(machine, setting, Host.Switches) is { } value) all[setting.Name] = value;
            var inside = settings.Where(setting => setting.Kind == SettingKind.Guest).ToList();
            if (inside.Count > 0)
            {
                var state = running ? await GuestSwitches.StateAsync(store, name) : null;
                foreach (var setting in inside)
                    all[setting.Name] = state is not null ? (state.IsOn(setting.Name) ? "on" : "off")
                        : running ? $"unknown: {SystemName.Of(machine.Guest)} is still starting" : $"unknown: start it first (sparehost start {name})";
                if (state is not null) all["has-password"] = state.HasPassword ? "true" : "false";
            }
            Print(all);
        }

        async Task SetAsync(string[] words)
        {
            var (name, setting, value) = SettingsCatalog.ParseSet(new Arguments(words).Plain);
            if (name is null)
            {
                using var app = new AppSettings(store);
                app.Set(setting.Name, value == "on");
                Print(("setting", setting.Name), ("value", app.IsOn(setting.Name) ? "on" : "off"));
                return;
            }
            var machine = Find(name);
            if (SettingsCatalog.Refusal(setting.Name, machine.Guest) is { } why) throw new Failure(why);
            if (setting.Kind == SettingKind.Guest) { await SetInsideAsync(machine, setting.Name, value == "on"); return; }
            var change = await MachineSettings.SetAsync(Host, name, setting.Name, value);
            var all = new Dictionary<string, string> { ["name"] = name, ["setting"] = setting.Name, ["value"] = change.Value };
            if (change.Note is { } note) all["note"] = note;
            // A machine started here, with no window, has no desktop clipboard to share with.
            else if (setting.Name == Switches.Clipboard && change.Value == "on" && !AppControl.IsRunning(store))
                all["note"] = $"The clipboard is shared while “{name}” is open in Sparehost's window. A machine started with sparehost start, without the window, has none.";
            Print(all);
        }

        /// <summary>Passwordless and awake: Sparehost's helper changes them inside the running machine.</summary>
        async Task SetInsideAsync(Machine machine, string setting, bool on)
        {
            var state = await GuestSwitches.ReadyAsync(store, machine, Error.WriteLine);
            var command = $"sparehost set {machine.Name} {setting} {(on ? "on" : "off")}";
            var needs = GuestSwitches.Needs(machine, setting, on, state);
            string password = needs.Current ? Secret($"Password of “{machine.Name}” (not kept): ", command) : "", fresh = "";
            if (needs.New)
            {
                fresh = Secret($"New password for “{machine.Name}”: ", command);
                if (fresh.Length == 0) throw new Failure("The new password can't be blank.");
                if (Secret("Again: ", command) != fresh) throw new Failure("The two didn't match. Nothing was changed.");
            }
            Error.WriteLine($"Changing it inside “{machine.Name}”…");
            var (after, steps) = await GuestSwitches.ChangeAsync(store, machine.Name, setting, on, password, fresh);
            Print(("name", machine.Name), ("setting", setting), ("value", after.IsOn(setting) ? "on" : "off"), ("steps", string.Join("\n", steps)));
        }

        /// <summary>Only on a real terminal, for the person to type, and never shown.</summary>
        string Secret(string prompt, string command)
        {
            if (Console.IsInputRedirected)
                throw new Failure($"This needs its password, and agents never type passwords. Ask the user to run `{command}` in a terminal themselves, or to use its settings in Sparehost.");
            Error.Write(prompt);
            var typed = new System.Text.StringBuilder();
            while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
                if (key.Key == ConsoleKey.Backspace) { if (typed.Length > 0) typed.Length--; }
                else if (key.KeyChar != '\0') typed.Append(key.KeyChar);
            Error.WriteLine();
            return typed.ToString();
        }

        /// <summary>
        /// `updates` says what is known; `--check` looks now, and downloads a newer version if updates install by themselves.
        /// `--install` isn't in the help: it does what quitting the app does with a waiting update, for tests without a screen.
        /// </summary>
        async Task UpdatesAsync(string[] words)
        {
            var given = new Arguments(words, ["check", "install"]);
            if (given.Plain.Count > 0) throw new Failure("Usage: sparehost updates [--check]");
            if (OperatingSystem.IsWindows()) { await UpdatesOnWindowsAsync(given); return; }
            using var settings = new AppSettings(store);
            using var updater = new Updater(store, settings);
            if (given.Has("check"))
            {
                var said = -1;
                updater.Changed += () =>
                {
                    // A line for every tenth is enough.
                    if (updater.State is { Stage: UpdateStage.Downloading } state) lock (settings) if (state.Percent / 10 != said) { said = state.Percent / 10; Error.WriteLine(state.Text); }
                };
                await updater.CheckNowAsync();
            }
            if (given.Has("install"))
            {
                if (updater.InstallAtQuit() is { } why) throw new Failure(why);
                Print(("state", "installing"), ("version", updater.Version));
                return;
            }
            var state = updater.State;
            var all = new Dictionary<string, string>
            {
                ["version"] = updater.Version, ["check-updates"] = settings.CheckUpdates ? "on" : "off", ["install-updates"] = settings.InstallUpdates ? "on" : "off",
                ["state"] = UpdateWords.Of(state.Stage),
                ["note"] = state.Text,
            };
            if (updater.LastCheck is { } last) all["last-checked"] = last.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
            if (state.Version is { } newer) all["new-version"] = newer;
            Print(all);
        }

        /// <summary>
        /// On Windows the app updates itself (its installer does that), so it is asked while it is open. Closed, only what it wrote
        /// down is known: when it last looked, and the newer version it found (AppSettings.UpdateFound).
        /// </summary>
        async Task UpdatesOnWindowsAsync(Arguments given)
        {
            if (given.Has("install")) throw new Failure("On Windows an update installs when Sparehost quits.");
            var open = AppControl.IsRunning(store);
            if (given.Has("check") && !open) throw new Failure("Open Sparehost first: on Windows the app itself looks for updates. Then run sparehost updates --check again.");
            var answer = open ? await AppControl.UpdatesAsync(store, given.Has("check")) : null;
            using var settings = new AppSettings(store);
            var all = new Dictionary<string, string>
            {
                ["version"] = AppVersion.Text, ["check-updates"] = settings.CheckUpdates ? "on" : "off", ["install-updates"] = settings.InstallUpdates ? "on" : "off",
            };
            if (settings.LastCheck is { } last) all["last-checked"] = last.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
            if (answer is not null) foreach (var (key, value) in answer) all[key] = value;
            else if (settings.UpdateFound is { } newer)
                (all["state"], all["note"], all["new-version"]) = (UpdateWords.Of(UpdateStage.Available), $"Version {newer} is available. Open Sparehost to get it.", newer);
            else if (settings.LastCheck is { } looked)
                (all["state"], all["note"]) = (UpdateWords.Of(UpdateStage.UpToDate), $"Sparehost {AppVersion.Text} is the newest version. Last checked {Updater.When(looked.ToLocalTime(), DateTimeOffset.Now)}.");
            else (all["state"], all["note"]) = (UpdateWords.Of(UpdateStage.NotChecked), "Not checked yet. Open Sparehost to check for updates.");
            Print(all);
        }

        /// <summary>`doctor` (Windows): what this computer needs before machines run well, as the app's own check says it.</summary>
        void Doctor(string[] words)
        {
            if (new Arguments(words).Plain.Count > 0) throw new Failure("Usage: sparehost doctor");
            var list = new JsonArray();
            var findings = HostCheck.Run().ToList();
            // Sparehost makes its folder for this person only. One that was there before is somebody's own choice, so it is left as it is.
            if (OperatingSystem.IsWindows() && Files.IsOpenToOthers(store.Root))
                findings.Add(new("data-folder", false, "Others can open Sparehost's folder", $"{store.Root} was there before Sparehost used it and keeps its own permissions, so other people on this computer can open Sparehost's settings and logs in it. Take the others out under Properties ▸ Security, or use another folder (SPAREHOST_HOME).", null, null));
            foreach (var finding in findings)
            {
                var entry = new JsonObject { ["detail"] = finding.Detail };
                if (finding.Fix is { } fix)
                    entry["fix"] = new JsonObject { ["arguments"] = fix.Arguments, ["label"] = finding.FixLabel, ["needs-admin"] = fix.NeedsAdmin, ["needs-restart"] = fix.NeedsRestart, ["program"] = fix.Program };
                entry["id"] = finding.Id; entry["ok"] = finding.Ok; entry["title"] = finding.Title;
                list.Add(entry);
            }
            Out.WriteLine(list.ToJsonString(Pretty));
        }

        // MARK: Actions

        async Task ActionAsync(string[] words)
        {
            var given = new Arguments(words, ["double"], ["x", "y", "x2", "y2", "dx", "dy", "text", "key", "button", "output", "timeout"]);
            var plain = new Queue<string>(given.Plain);
            string name;
            if (plain.TryPeek(out var first) && GuestDrive.Verbs.Contains(first)) name = store.DefaultName;
            else if (!plain.TryDequeue(out name!)) throw new Failure("Usage: sparehost action [NAME] screenshot|click|type|key|scroll|status");
            Store.ValidateName(name);
            store.Load(name);
            if (!plain.TryDequeue(out var verb) || !GuestDrive.Verbs.Contains(verb)) throw new Failure("Unknown or missing guest action");
            var arguments = given.Options.Where(pair => pair.Key is not ("output" or "timeout")).ToDictionary();
            if (verb == "type" && plain.Count > 0) { arguments["text"] = string.Join(' ', plain); plain.Clear(); }
            string[] places = (verb, plain.Count) switch { ("key", 1) => ["key"], ("click" or "move", 2) => ["x", "y"], ("drag", 4) => ["x", "y", "x2", "y2"], _ => [] };
            foreach (var place in places) arguments[place] = plain.Dequeue();
            if (plain.Count > 0) throw new Failure("Unexpected action arguments");
            if (given.Has("double")) arguments["double"] = "true";
            var seconds = given.Integer("timeout", 1, 120) ?? (verb == "type" ? GuestDrive.TypingTime(arguments.GetValueOrDefault("text") ?? "").TotalSeconds : 15);
            Find(name, running: true);

            var id = Mailbox.NewId();
            arguments["verb"] = verb; arguments["requestID"] = id;
            var values = (await AskOwnerAsync(name, "drive", arguments, seconds)).ToDictionary();
            if (verb is "screenshot" or "snapshot")
            {
                var exchange = new Mailbox(Path.Combine(store.Directory(name), "exchange"));
                var image = $"image-{id}.png";
                var png = values.GetValueOrDefault("image") == image ? exchange.Read(image, 32 << 20) : null;
                exchange.Remove(image);
                if (png is null) throw new Failure("Invalid guest image response");
                var output = CreateArguments.FullPath(given["output"] ?? $"sparehost-{name}.png");
                File.WriteAllBytes(output, png);
                values["image"] = output;
            }
            Print(values);
        }

        /// <summary>
        /// `ask NAME ACTION`: a question only one kind of machine knows, such as a macOS machine's finish-install. Only for those
        /// machines: what the others are asked this way has commands of its own.
        /// </summary>
        async Task AskAsync(string[] words)
        {
            var given = new Arguments(words);
            if (given.Plain.Count != 2) throw new Failure("Usage: sparehost ask NAME ACTION (a macOS machine knows finish-install)");
            var (name, action) = (given.Plain[0], given.Plain[1]);
            var machine = Find(name);
            if (machine.Guest is not (GuestOS.MacOS or GuestOS.IOS)) throw new Failure($"“{name}” has nothing to ask. sparehost settings {name} lists what can be changed.");
            if (!store.IsRunning(name)) { Print(await Kinds.AskWhileOffAsync(seams.Kinds(machine.Guest), machine, Host, action)); return; }
            // These are the mailbox's own words, and have commands of their own.
            if (action is "stop" or "set" or "drive" or "companion") throw new Failure($"“{name}” can't be asked “{action}”. Run sparehost help.");
            Print(await AskOwnerAsync(name, action, seconds: 60));
        }

        /// <summary>`adb NAME` says where adb is and what this phone is called; with more words it runs adb on it.</summary>
        async Task<int> AdbAsync(string[] words)
        {
            if (words.Length == 0 || words[0].StartsWith('-')) throw new Failure("Usage: sparehost adb NAME [ADB ARGUMENTS…]");
            var name = words[0];
            if (!Find(name).IsAndroid) throw new Failure($"“{name}” isn't an Android phone.");
            if (!store.IsRunning(name)) throw new Failure($"“{name}” is off. Start it first: sparehost start {name}");
            var status = await AskOwnerAsync(name, "status");
            if (!status.TryGetValue("serial", out var serial) || !status.TryGetValue("adb", out var adb)) throw new Failure($"“{name}” doesn't say how to reach it.");
            if (words.Length == 1) { Print(("name", name), ("state", status.GetValueOrDefault("state") ?? ""), ("adb", adb), ("serial", serial)); return 0; }
            using var process = Process.Start(new ProcessStartInfo(adb, ["-s", serial, .. words[1..]]) { UseShellExecute = false }) ?? throw new Failure("Couldn't run adb.");
            using var signals = OnSignals((_, _) => { });   // Ctrl+C is adb's: it gets it from the terminal too, and its exit code is ours
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
    }

    static string HelpOnWindows => Help.Replace("\n    updates [--check]           Version and update settings; --check looks for a newer version now",
        "\n    updates [--check]           Version and update settings; --check looks for a newer version now (while the app is open)"
        + "\n    doctor                      What this computer needs to run virtual machines well, as JSON")
        .Replace("Use a phone you made with vphone-linux (its name there, or its folder)", "Use a phone you made with vphone-windows (its name there, or its folder);\n                                        with --device iPhone17,3 instead of --phone, the tool makes a new one");

    internal const string Help = """
        sparehost (Sparehost) — separate Ubuntu, Windows and macOS desktops, and Android and iPhone phones, for computer-use agents

            sparehost                   Opens the app

            create NAME --ubuntu [--version 26.04]
                                        Install Ubuntu Desktop with no window, from Canonical's own disk
              [--display-name NAME --cpus 4 --memory 4 --disk 64 --width 1440 --height 900]
              [--keep-installer]        Keep the downloaded disk for the next one
            create NAME --android [--version 14] [--device "Pixel 8"]
                                        Make an Android phone with Google Play, from Google's emulator
              [--display-name NAME --memory 3 --disk 16]  (agree to Google's terms in the app first)
            create NAME --windows --iso PATH | --iso-url URL
                                        Install Windows 11 with no window (your own license);
                                        the disc is Microsoft's, from their Windows 11 download page
              [--display-name NAME --cpus 4 --memory 8 --disk 64 --width 1440 --height 900 --offline]
              [--keep-installer]        Keep the downloaded disc for the next one
            create NAME --macos [--version tahoe]
                                        Make a macOS machine with reims-ctl, which you install yourself (tahoe, sequoia or
                                        sonoma). A person then goes through Apple's installer in reims-ctl's own window
              [--display-name NAME --cpus 4 --memory 8 --disk 128]
            create NAME --ios --phone PHONE
                                        Use a phone you made with vphone-linux (its name there, or its folder)
              [--display-name NAME --cpus 8 --memory 8]
                                        macOS and iPhone: experimental, never started on a real PC. They need an Intel or AMD
                                        processor, and a person agrees to Apple's notice in the app first
            start [NAME] [--window]     Start in the background, or in the app if it is open (--window shows it there)
            status [NAME]               Whether it is on
            stop [NAME] [--force]       Request guest shutdown (or immediately power off)
            ls                          List VMs as JSON, each with its os (windows, android, ubuntu, macos, ios)
            adb NAME [ARGUMENTS…]       A running Android phone's adb path and device id as JSON;
                                        with arguments, runs adb on it (adb NAME shell input tap 10 20)

            ask NAME finish-install     A macOS machine: Apple's installer is done, take it out

            action [NAME] status
            action [NAME] screenshot [--output PATH]
            action [NAME] click X Y [--button right] [--double]
            action [NAME] move X Y
            action [NAME] drag X Y X2 Y2
            action [NAME] type 'text'
            action [NAME] key ctrl+alt+t   (super alone opens Activities; Windows: win, win+r, ctrl+alt+delete;
                                        Android: home, back, recents, lock)
            action [NAME] scroll --dy -300 [--dx 0 --x 640 --y 400]
                                        Not for macOS and iPhone: their screens are in their tools' own windows

            settings [NAME]             Sparehost's settings, or one virtual machine's, as JSON
            set NAME SETTING on|off     An Ubuntu or Windows machine has clipboard, sound, microphone, passwordless and awake
                                        An Android phone has clipboard (text), sound, microphone and camera
                                        A macOS machine has sound, microphone and camera. An iPhone has clipboard (text)
                                        The clipboard is shared while the machine is open in Sparehost's window
            set NAME memory GB          Its memory, such as 8; applies the next time it starts
            set NAME storage GB         Its storage, such as 96: only up, and its files stay. Applies the next time it starts
            set SETTING on|off          Sparehost's: toolbar-in-full-screen, ask-before-closing-tab,
                                        check-updates, install-updates
            updates [--check]           Version and update settings; --check looks for a newer version now

        Actions go straight to the virtual machine; nothing needs to be installed inside it.
        SPAREHOST_HOME overrides the host data directory.
        """;
}
