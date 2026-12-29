using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Sparehost.Engine.Qemu;

namespace Sparehost;

/// <summary>One machine's page in Settings: its name, its switches and its sizes. Which it has, the engine's catalog says.</summary>
sealed class MachineSettings
{
    readonly AppServices services;
    readonly MainWindow window;
    readonly Machine machine;
    readonly List<(string Name, Action<bool> Show, ToggleSwitch Toggle, FrameworkElement End)> inside = [];
    readonly Dictionary<string, (SettingRow Row, Action<bool> Show)> sharing = [];
    readonly InfoBar insideNote = new() { IsClosable = false, Severity = InfoBarSeverity.Informational };
    readonly List<NumberBox> numbers = [];
    Action keepName = () => { }, showName = () => { };
    bool closed;

    public StackPanel Rows { get; } = new() { Spacing = 4 };
    public event Action<string>? Renamed;

    public MachineSettings(AppServices services, MainWindow window, Machine machine)
    {
        (this.services, this.window, this.machine) = (services, window, machine);
        AboutRows();
        if (Words.Switches(machine.Guest).Count > 0) SharingRows();
        if (Words.InsideSwitches(machine.Guest).Count > 0) InsideRows();
        SizeRows();
        ReadInside();
    }

    IRunningMachine? Running => services.Library.Running(machine.Name);
    EntryState? State => window.Entry(machine.Name)?.State;
    void Add(FrameworkElement row) => Rows.Children.Add(row);

    public void Close()
    {
        Save();   // what was typed just before leaving is kept too
        closed = true;
    }

    /// <summary>Keeps now what would be kept in a moment, or when its box is left. More storage isn't among it: that is asked first.</summary>
    public void Save()
    {
        keepName();
        foreach (var box in numbers) Sizes.TakeTyped(box);
        foreach (var save in later.Values) save();
        later.Clear();
    }

    /// <summary>It started, stopped, or a switch changed elsewhere (the toolbar, or a terminal).</summary>
    public void Refresh()
    {
        if (closed) return;
        showName();
        foreach (var (name, (row, show)) in sharing) { show(services.Switches.IsOn(machine, name)); row.Detail = SharingWords(name); }
        if (inside.Count > 0 && !asking && state is not null && State is not (EntryState.Running or EntryState.RunningElsewhere)) { state = null; ShowState(); ReadInside(); }
        else if (inside.Count > 0 && state is null) ShowState();
    }

    void AboutRows()
    {
        var usual = Words.Unnamed(machine);
        var box = new TextBox { Text = Words.Title(machine), MinWidth = 220, MaxLength = 40, PlaceholderText = usual };
        var kept = box.Text;
        void Keep()
        {
            var text = box.Text.Trim();
            if (text == kept) return;
            if (!window.SetName(machine.Name, text == usual ? "" : text)) return;   // tried again at Enter, or when the box is left
            kept = text;
            Renamed?.Invoke(text.Length == 0 ? usual : text);
        }
        // Changed elsewhere, such as in the tab's menu. What is being typed here stays.
        void Show()
        {
            if (window.Entry(machine.Name) is not { } entry || Words.Title(entry.Machine) is var now && now == kept) return;
            if (box.Text.Trim() == kept) box.Text = now;
            kept = now;
            Renamed?.Invoke(now);
        }
        (keepName, showName) = (Keep, Show);
        box.LostFocus += (_, _) => { if (!closed) Keep(); };
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Keep(); } };
        Add(new SettingRow("Name", "The name its tab shows", box));
        if (machine.DeviceName is { } device) Add(new SettingRow("Device", "", Ui.Text(device, "SecondaryTextStyle", wrap: false)));
        Add(new SettingRow("System", "", Ui.Text(Words.Version(machine), "SecondaryTextStyle", wrap: false)));
    }

    // MARK: Switches

    string SharingWords(string name)
    {
        var words = Words.Explain(name, machine.Guest);
        if (name == Switches.Microphone && services.Demo is null && !QemuHost.HasMicrophone) words = words.TrimEnd('.') + ". This computer has none connected.";
        // Sound and what it hears are wired up when a machine starts. A macOS machine takes its camera at once.
        return Running is null || name == Switches.Clipboard || (name == Switches.Camera && machine.Guest == GuestOS.MacOS) ? words : words.TrimEnd('.') + ". Applies the next time it starts.";
    }

    IReadOnlyList<AppleFeature> Features => AppleFeatures.Of(machine.Guest, services.Host);

    void SharingRows()
    {
        Add(SettingsPage.Section("Sharing"));
        foreach (var name in Words.Switches(machine.Guest))
        {
            var (title, icon) = Words.Switch(name);
            var (row, show, _) = SettingRow.Switch(title, SharingWords(name), services.Switches.IsOn(machine, name), async on => await MachinePage.ApplySwitch(services, window, machine, name, on), icon);
            sharing[name] = (row, show);
            Add(row);
        }
        // What the tool that runs it always does: shown as it is, with the reason why it can't be moved.
        foreach (var feature in Features.Where(feature => feature.State == FeatureState.AlwaysOn))
        {
            var (row, _, toggle) = SettingRow.Switch(feature.Name, feature.Words, true, _ => { }, Words.Switch(feature.Name.ToLowerInvariant()).Icon);
            toggle.IsEnabled = false;
            Add(row);
        }
    }

    /// <summary>The ones Sparehost changes inside the system, so only while it runs.</summary>
    void InsideRows()
    {
        Add(SettingsPage.Section($"Inside {Words.Short(machine.Guest)}"));
        Add(insideNote);
        foreach (var name in Words.InsideSwitches(machine.Guest))
        {
            var (title, icon) = Words.Switch(name);
            var (row, show, toggle) = SettingRow.Switch(title, Words.Explain(name, machine.Guest), false, on => ChangeInside(name, on), icon);
            inside.Add((name, show, toggle, row.End!));
            Add(row);
        }
    }

    GuestState? state;
    bool asking;

    void ShowState()
    {
        foreach (var (name, show, toggle, end) in inside)
        {
            toggle.IsEnabled = state is not null && !asking;
            show(state?.IsOn(name) == true);
            ((StackPanel)end).Children[0].Show(state is not null);   // "Off" would be a guess
        }
        insideNote.IsOpen = state is null;
        insideNote.Message = State is EntryState.Running or EntryState.RunningElsewhere or EntryState.Starting
            ? $"Waiting for “{Words.Title(machine)}” to finish starting…" : $"Start “{Words.Title(machine)}” to change these";
    }

    /// <summary>Asks the machine how its own switches stand; again in a while when it isn't ready to say.</summary>
    async void ReadInside()
    {
        if (inside.Count == 0 || asking || closed) return;
        asking = true;
        ShowState();
        try { state = await services.Inside.StateAsync(machine); }
        catch (Exception e) when (e is Failure or IOException or OperationCanceledException) { state = null; }
        asking = false;
        if (closed) return;
        ShowState();
        if (state is null) Ui.After(TimeSpan.FromSeconds(3), ReadInside);
    }

    async void ChangeInside(string name, bool on)
    {
        if (state is not { } before) return;
        asking = true;
        ShowState();
        try
        {
            var needs = services.Inside.Needs(machine, name, on, before);
            if (needs is (false, false)) state = await services.Inside.ChangeAsync(machine, name, on, "", "");
            else if (await Passwords(needs.Current, needs.New) is var (now, next)) state = await services.Inside.ChangeAsync(machine, name, on, now, next);
        }
        catch (Exception error) { window.ShowError(error); }
        asking = false;
        if (!closed) ShowState();
    }

    /// <summary>The passwords a change needs. They go straight to the machine and are kept nowhere here.</summary>
    async Task<(string Now, string Next)?> Passwords(bool needsNow, bool needsNext)
    {
        var system = Words.Short(machine.Guest);
        PasswordBox now = new() { Header = "Password it has now" }, next = new() { Header = "New password" }, again = new() { Header = "New password again" };
        var boxes = Ui.Column(12);
        if (needsNow) boxes.Children.Add(now);
        var differ = Ui.Text("The passwords don't match.", "ErrorCaptionStyle");
        AutomationProperties.SetLiveSetting(differ, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        AutomationProperties.GetDescribedBy(again).Add(differ);
        if (needsNext) { boxes.Children.Add(next); boxes.Children.Add(Ui.Column(4, again, differ)); }
        var question = needsNext
            ? Ui.Question($"A new password for “{Words.Title(machine)}”", $"{system} gets this password and asks for it when it starts. Sparehost doesn't keep it.", "Set password", more: boxes)
            : Ui.Question($"The password of “{Words.Title(machine)}”", $"{system} needs it once, to remove it. Sparehost doesn't keep it.", "Remove password", more: boxes);
        void Check()
        {
            question.IsPrimaryButtonEnabled = (!needsNow || now.Password.Length > 0) && (!needsNext || (next.Password.Length > 0 && next.Password == again.Password));
            differ.Show(again.Password.Length > 0 && next.Password != again.Password);
        }
        foreach (var box in new[] { now, next, again }) box.PasswordChanged += (_, _) => Check();
        Check();
        return await Ui.AskAsync(Rows, question) ? (now.Password, next.Password) : null;
    }

    // MARK: Sizes

    void SizeRows()
    {
        var plan = services.Sizes.ForExisting(machine);
        Add(SettingsPage.Section("Sizes"));
        var note = Ui.Text("Changes apply the next time it starts", "SecondaryCaptionStyle");
        note.Margin = new Thickness(0, 0, 0, 4);
        Add(note);
        var cores = Sizes.Row("Cores", "", plan.Cores, machine.Cpu, 1, v => Later("cores", () => services.Sizes.Save(machine.Name, cores: v)));
        Add(cores);
        SettingRow? memory = null;
        void Caution(int size) => memory!.Detail = Sizes.Range(" GB", plan.MemoryGiB) + (services.Sizes.MemoryCaution(size) is { } caution ? "\n" + caution : "");
        memory = Sizes.Row("Memory", " GB", plan.MemoryGiB, machine.MemoryGiB, 1, v => { Caution(v); Later("memory", () => services.Sizes.Save(machine.Name, memoryGiB: v)); });
        Caution(machine.MemoryGiB);
        Add(memory);
        numbers.AddRange([(NumberBox)cores.End!, (NumberBox)memory.End!]);
        Add(machine.Guest == GuestOS.IOS
            ? new SettingRow("Storage", Features.First(feature => feature.Name == "Storage").Words)   // not its number: a linked phone can have another
            : StorageRow(plan.StorageGiB));
    }

    /// <summary>Storage can't be taken back, so a new number does nothing by itself: the button asks, and only a yes is kept.</summary>
    SettingRow StorageRow(SizeRange range)
    {
        int has = machine.DiskGiB, wanted = has;
        var box = Sizes.Box(range, has, machine.IsAndroid ? 2 : 16, v => wanted = v);
        var words = machine.IsAndroid
            ? "The most it can fill. It can be raised once, not lowered: Android can't give storage back."
            : "The most it can fill. It can be raised, not lowered." + (machine.Guest == GuestOS.MacOS ? " macOS then needs three commands typed inside it." : "");
        AutomationProperties.SetName(box, "Storage");
        AutomationProperties.SetHelpText(box, words);
        var enlarge = Ui.Button("Enlarge…", async () =>
        {
            Sizes.TakeTyped(box);
            var size = wanted;
            if (size <= has) { box.Focus(FocusState.Programmatic); return; }   // no new number yet: it goes in there
            if (await Ui.AskAsync(Rows, Ui.Question($"Make the disk {size} GB?", "This can't be made smaller later.", "Enlarge", risky: true)))
            {
                try { services.Sizes.Save(machine.Name, storageGiB: size); box.Minimum = has = size; }
                catch (Exception error) { window.ShowError(error); }
            }
            box.Value = has;
        });
        enlarge.IsEnabled = range.Most > has;
        return new SettingRow("Storage", words, Ui.Row(8, box, enlarge));
    }

    readonly Dictionary<string, Action> later = [];

    /// <summary>Holding + down passes through many numbers: only the one the person stops at is kept.</summary>
    void Later(string what, Action save)
    {
        void Keep() { try { save(); } catch (Exception error) { window.ShowError(error); } }
        Action mine = Keep;
        later[what] = mine;
        Ui.After(TimeSpan.FromMilliseconds(700), () => { if (later.GetValueOrDefault(what) != mine) return; later.Remove(what); mine(); });
    }
}
