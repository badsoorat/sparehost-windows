using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sparehost.Engine;
using Sparehost.Engine.Apple;
using Windows.System;

namespace Sparehost;

/// <summary>New virtual machine, in a tab: pick a system, then only what that system needs. Create hands it to the library and Home shows its progress.</summary>
public sealed partial class NewMachinePage : UserControl
{
    // The experimental ones come last. On a computer that can't have them they stay, and say why.
    static readonly GuestOS[] Systems = [GuestOS.Ubuntu, GuestOS.Windows, GuestOS.Android, GuestOS.MacOS, GuestOS.IOS];

    readonly AppServices services;
    readonly MainWindow window;
    readonly StackPanel form = new() { Spacing = 4 };
    readonly GridView tiles;
    readonly Button create;
    GuestOS system;
    string? unavailable;
    bool ready, closed;

    // What was chosen. Kept while the person looks at another system.
    string name = "";
    bool nameEdited;
    readonly Dictionary<GuestOS, string?> versions = [];
    string? phone, discFile, discAddress;
    bool discIsFile = true, keepDownload;
    int? cores, memory, storage;

    /// <summary>Made or cancelled: its tab can go.</summary>
    public event Action? Done;

    public NewMachinePage(AppServices services, MainWindow window, GuestOS? first)
    {
        (this.services, this.window) = (services, window);
        var title = Ui.Text("New virtual machine", "TitleTextBlockStyle");
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        title.Margin = new Thickness(0, 0, 0, 16);
        tiles = new GridView { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = false, Margin = new Thickness(-4, 0, -4, 8), Padding = new Thickness(0) };
        ScrollViewer.SetVerticalScrollMode(tiles, ScrollMode.Disabled);
        AutomationProperties.SetName(tiles, "System");
        foreach (var os in Systems) tiles.Items.Add(Tile(os));
        tiles.SelectionChanged += (_, _) => { if (tiles.SelectedIndex >= 0) Choose(Systems[tiles.SelectedIndex]); };

        var page = Ui.Column(0, title, tiles, form);
        page.Margin = new Thickness(32, 28, 32, 32);
        page.MaxWidth = 720;
        page.HorizontalAlignment = HorizontalAlignment.Stretch;

        create = Ui.Button("Create", Create, accent: true);
        var cancel = Ui.Button("Cancel", () => Done?.Invoke());
        create.MinWidth = cancel.MinWidth = 120;
        (create.AccessKey, cancel.AccessKey) = ("C", "X");
        var buttons = Ui.Row(8, create, cancel);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.MaxWidth = 720;
        foot = new Grid { MaxWidth = 720, Margin = new Thickness(32, 16, 32, 16) };
        foot.Children.Add(buttons);
        Content = Ui.Rows("*,auto", scroller = new ScrollViewer { Content = Ui.Wide(page) }, footBar = new Border { Style = Ui.Style("BottomBarStyle"), Child = foot });
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;

        services.Ready.Changed += HostChanged;
        Pick(first ?? GuestOS.Ubuntu);
    }

    readonly Grid foot;
    readonly Border footBar;
    readonly ScrollViewer scroller;
    /// <summary>What F6 goes through.</summary>
    public IReadOnlyList<UIElement> Parts => [scroller, foot];
    /// <summary>The first thing to choose here is the system.</summary>
    public void TakeKeyboard() { if (!this.HasKeyboard()) (tiles.ContainerFromIndex(Math.Max(0, tiles.SelectedIndex)) as GridViewItem)?.Focus(FocusState.Programmatic); }

    public void Pick(GuestOS os) => tiles.SelectedIndex = Array.IndexOf(Systems, os);

    public void Close() { closed = true; leaving.Cancel(); services.Ready.Changed -= HostChanged; }

    /// <summary>Something missing on this computer was put right, or went.</summary>
    void HostChanged()
    {
        if (closed || (unavailable is null && services.Unavailable(system) is null)) return;
        unavailable = services.Unavailable(system);
        Rebuild();
    }

    // MARK: Systems

    GridViewItem Tile(GuestOS os)
    {
        var here = services.Unavailable(os) is null;
        var apple = Words.HasOwnWindow(os);
        var from = here ? apple ? "Experimental" : From(os) : apple ? "Needs Intel or AMD" : "Not on this computer";
        FrameworkElement line = here && apple
            ? new Border { Style = Ui.Style("DemoMarkStyle"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0), Child = Ui.Text(from, "BadgeTextStyle", wrap: false) }
            : Ui.Text(from, "SecondaryCaptionStyle");
        var words = Ui.Column(2, Ui.Icon(Words.Icon(os), 28, "SecondaryIconStyle"), Ui.Text(Words.Kind(os), "BodyStrongTextBlockStyle", wrap: false), line);
        if (!here) words.Children[0].Opacity = words.Children[1].Opacity = 0.4;   // the reason under them stays readable
        ((FrameworkElement)words.Children[0]).Margin = new Thickness(0, 0, 0, 8);
        foreach (var part in words.Children.OfType<TextBlock>()) part.TextAlignment = TextAlignment.Center;
        // As wide as its words need at Windows' text size, and as high as they then are.
        var card = new Border { Style = Ui.Style("PictureStyle"), CornerRadius = new CornerRadius(4), Width = 120 * Ui.TextScale, MinHeight = 120, Padding = new Thickness(11), Child = words };
        var tile = new GridViewItem { Content = card, Margin = new Thickness(4) };
        AutomationProperties.SetName(tile, Words.Kind(os));
        AutomationProperties.SetHelpText(tile, here ? from : services.Unavailable(os)!);
        return tile;
    }

    static string From(GuestOS os) => os switch
    {
        GuestOS.Windows => "Your own license", GuestOS.Android => "Free, from Google", _ => "Free, from Canonical",
    };

    void Choose(GuestOS os)
    {
        system = os;
        unavailable = services.Unavailable(os);
        (cores, memory, storage) = (null, null, null);
        UsualName();
        Rebuild();
    }

    /// <summary>The phone's name says whether it is a tablet.</summary>
    string? Device => system switch { GuestOS.Android => phone, GuestOS.IOS => Making ? model.Name : linked?.ModelName, _ => null };

    /// <summary>A name that fits what is chosen, until the person writes one.</summary>
    void UsualName()
    {
        if (nameEdited) return;
        name = Unused(Words.Usual(system, Device));
        if (nameField is not null) nameField.Text = name;
    }

    TextBox? nameField;

    /// <summary>"Ubuntu", then "Ubuntu 2", "Ubuntu 3".</summary>
    string Unused(string wanted) => NameMaker.Unique(wanted, services.Library.Entries.Select(e => Words.Title(e.Machine))
        .Concat(services.Library.Setups.Select(s => services.RequestOf(s).DisplayName ?? Words.Usual(s.Os))).ToHashSet());

    /// <summary>The folder's name, from the name a person gave: "Work PC" gives "work-pc".</summary>
    string FolderName(string title) => NameMaker.Id(title, services.Library.Entries.Select(e => e.Machine.Name).Concat(services.Library.Setups.Select(s => s.Name)).ToHashSet());

    // MARK: The form

    void Rebuild()
    {
        form.Children.Clear();
        (ready, space, nameField) = (false, null, null);
        var apple = unavailable is null && IsApple;
        // The notice has its own two buttons, and nothing to create yet.
        footBar.Show(!apple || services.Apple.Agreed);
        if (unavailable is { } why) Explain(why);
        else if (apple && !services.Apple.Agreed) Notice();
        else if (apple) AppleForm();
        else if (system == GuestOS.Android && !services.AndroidTerms.Agreed) Terms();
        else Form();
        UpdateCreate();
    }

    /// <summary>Why it can't be made here, and what would change that.</summary>
    void Explain(string why)
    {
        if (!IsApple && services.Ready.Blocker is { } blocker) why = $"{blocker.Title}. {blocker.Detail}";
        var words = Ui.Column(4, Ui.Icon(Words.Icon(system), 40, "SecondaryIconStyle"), Ui.Text($"{Words.Kind(system)} can't be made here", "SubtitleTextBlockStyle"), Ui.Text(why, "SecondaryTextStyle"));
        ((FrameworkElement)words.Children[0]).Margin = new Thickness(0, 0, 0, 12);
        foreach (var part in words.Children.OfType<TextBlock>()) { part.TextAlignment = TextAlignment.Center; part.IsTextSelectionEnabled = true; }
        if (!IsApple)   // their reason is the processor: nothing here changes that
            foreach (var finding in services.Ready.Trouble.Where(finding => finding.Fix is not null))
            {
                var fix = HomePage.FixButton(services, window, finding);
                fix.HorizontalAlignment = HorizontalAlignment.Center;
                fix.Margin = new Thickness(0, 12, 0, 0);
                words.Children.Add(fix);
            }
        words.Margin = new Thickness(24, 40, 24, 24);
        form.Children.Add(words);
    }

    static ComboBox Combo(IEnumerable<string> items, int selected, Action<int> chosen)
    {
        var box = new ComboBox { ItemsSource = items.ToList(), SelectedIndex = Math.Max(0, selected), MinWidth = 220 };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) chosen(box.SelectedIndex); };
        return box;
    }

    void Add(FrameworkElement row) => form.Children.Add(row);

    void Form()
    {
        ready = true;
        var nameBox = new TextBox { Text = name, MinWidth = 220, MaxLength = 40 };
        nameBox.TextChanged += (_, _) => { if (nameBox.Text == name) return; name = nameBox.Text; nameEdited = name.Length > 0; UpdateCreate(); };
        nameBox.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter && create.IsEnabled) { e.Handled = true; Create(); } };
        nameField = nameBox;
        Add(new SettingRow("Name", "", nameBox));

        if (system == GuestOS.Android)
        {
            var phones = services.Catalog.Phones;
            phone ??= phones[0];
            Add(new SettingRow("Device", "", Combo(phones, phones.ToList().IndexOf(phone), i =>
            {
                phone = phones[i];
                UsualName();
            })));
        }
        var choices = services.Catalog.Versions(system);
        if (choices.Count > 0)
        {
            var chosen = versions[system] = versions.GetValueOrDefault(system) ?? (choices.FirstOrDefault(c => c.Recommended) ?? choices[0]).Version;
            string Advice(string? version) => choices.Any(c => c.Version == version && c.Recommended) ? "Recommended" : "";
            SettingRow? row = null;
            row = new SettingRow("Version", Advice(chosen), Combo(choices.Select(c => c.Title), choices.ToList().FindIndex(c => c.Version == chosen), i =>
            {
                versions[system] = choices[i].Version;
                row!.Detail = Advice(choices[i].Version);
                UpdateSpace();
            }));
            Add(row);
        }
        if (system == GuestOS.Windows) Disc();
        if (system == GuestOS.IOS) Phone(looks[system]);
        else Add(system switch
        {
            GuestOS.Android => new SettingRow("With Google Play", "Sign in with a Google Account on the phone to get apps. No lock screen, so it is always ready.", icon: "\uE73E"),
            GuestOS.Windows => new SettingRow("Automatic setup", "Installs in the background. Local account, no password.", icon: "\uE73E"),
            GuestOS.MacOS => new SettingRow("Apple's installer needs you", $"Sparehost makes the virtual machine. You then install macOS in it, in {Words.Tool(system)}'s own window. The steps are shown.", icon: "\uE946"),
            _ => new SettingRow("Automatic setup", "Installs in the background, from Canonical's own disk. Its own account, no password.", icon: "\uE73E"),
        });
        if (system == GuestOS.Windows && services.WindowsNotice is { } notice)
            Add(new InfoBar { Severity = InfoBarSeverity.Informational, IsClosable = false, IsOpen = true, Message = notice });
        Space();
        Options();
    }

    // MARK: Windows' disc

    static string DiscPage(HostInfo host) => host.IsArm64 ? "https://www.microsoft.com/software-download/windows11arm64" : "https://www.microsoft.com/software-download/windows11";
    string Processor => services.Host.IsArm64 ? "Arm64" : "x64";

    void Disc()
    {
        SettingRow? file = null;
        file = new SettingRow("Disc file", discFile is null ? "No file chosen" : Path.GetFileName(discFile), Ui.Button("Choose…", () => ChooseDisc(file!)));
        AutomationProperties.SetName(file.End!, "Choose a disc file");
        var box = new TextBox { Text = discAddress ?? "", MinWidth = 300, PlaceholderText = "https://…" };
        box.InputScope = new Microsoft.UI.Xaml.Input.InputScope { Names = { new Microsoft.UI.Xaml.Input.InputScopeName(Microsoft.UI.Xaml.Input.InputScopeNameValue.Url) } };
        box.TextChanged += (_, _) => { discAddress = box.Text.Trim(); UpdateCreate(); };
        var address = new SettingRow("Address of the disc (.iso)", "", box);

        void ShowSource() { file.Show(discIsFile); address.Show(!discIsFile); }
        Add(new SettingRow("Windows installer", "", Combo(["From a file", "From an address"], discIsFile ? 0 : 1, i => { discIsFile = i == 0; ShowSource(); Rebuild(); })));
        Add(file);
        Add(address);
        ShowSource();
        Add(new SettingRow("Get Windows 11 from Microsoft", $"Choose the disc image (ISO) for {Processor} devices and your language",
            new HyperlinkButton { Content = "Open the page", NavigateUri = new Uri(DiscPage(services.Host)) }));
    }

    async void ChooseDisc(SettingRow row)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id) { CommitButtonText = "Choose" };
            picker.FileTypeFilter.Add(".iso");
            if (await picker.PickSingleFileAsync() is not { } chosen) return;
            discFile = chosen.Path;
            row.Detail = Path.GetFileName(discFile);
            UpdateSpace();
        }
        catch (Exception error) { window.ShowError(error); }
    }

    // MARK: Google's terms

    async void Terms()
    {
        var heading = Ui.Text("Google's terms for Android", "SubtitleTextBlockStyle");
        var intro = Ui.Text("Google makes its emulator for developing and testing apps. You are asked this once.", "SecondaryTextStyle");
        var text = Ui.Text("Asking Google for its terms…");
        text.IsTextSelectionEnabled = true;
        text.MaxWidth = 480 * Ui.TextScale;
        text.HorizontalAlignment = HorizontalAlignment.Left;
        var scroll = new ScrollViewer { Content = text, Height = 260, Padding = new Thickness(16), IsTabStop = true };
        AutomationProperties.SetName(scroll, "Google's terms");
        var card = new Border { Style = Ui.Style("PictureStyle"), CornerRadius = new CornerRadius(4), Child = scroll, Margin = new Thickness(0, 12, 0, 12) };
        var agree = Ui.Button("I agree", () => { try { services.AndroidTerms.Agree(); Rebuild(); } catch (Exception error) { window.ShowError(error); } }, accent: true);
        agree.IsEnabled = false;   // not before the text is there to read
        var again = Ui.Button("Try again", Rebuild);
        again.Show(false);
        Add(Ui.Column(4, heading, intro, card, Ui.Row(8, agree, again, new HyperlinkButton { Content = "Read them on Google's website", NavigateUri = new Uri(services.AndroidTerms.Address) })));
        try
        {
            var words = await services.AndroidTerms.TextAsync();
            if (closed) return;
            // Agreed to before: Google's list had to be read first to know that.
            if (services.AndroidTerms.Agreed) { if (system == GuestOS.Android) Rebuild(); return; }
            text.Text = words;
            agree.IsEnabled = true;
        }
        catch (Exception error) { text.Text = Ui.Say(error); again.Show(true); }
    }

    // MARK: Space and options

    SettingRow? space;
    InfoBar? diskNote, memoryNote;
    ProgressBar? level;
    TextBlock? need;

    SizePlan Plan => services.Sizes.ForNew(system, versions.GetValueOrDefault(system), system == GuestOS.IOS ? !Making : system == GuestOS.Windows && discIsFile);

    void Space()
    {
        level = new ProgressBar { Maximum = 1, Width = 220 };
        AutomationProperties.SetName(level, "Space it takes of what's free");
        need = Ui.Text("", "SecondaryCaptionStyle", wrap: false);
        need.HorizontalAlignment = HorizontalAlignment.Right;
        space = new SettingRow("Disk space", "", Ui.Column(8, need, level));
        diskNote = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        memoryNote = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false };
        if (system != GuestOS.IOS || Making) Add(space);   // a phone that exists takes no room and no download
        Add(diskNote);
        Add(memoryNote);
        UpdateSpace();
    }

    void UpdateSpace()
    {
        if (space is null || need is null || level is null) return;
        var plan = Plan;
        var from = system switch { GuestOS.Windows => "Microsoft", GuestOS.Android => "Google", GuestOS.IOS => "Apple", _ => "Canonical" };
        space.Detail = system == GuestOS.MacOS ? "Downloads about 1 GB from Apple now, the rest while you install macOS" : plan.DownloadBytes == 0 ? "Nothing to download" : $"Downloads about {Words.Gb(plan.DownloadBytes)} from {from}";
        need.Text = $"Needs {Math.Ceiling(plan.NeededBytes / 1e9):0} GB · {Math.Floor(plan.FreeBytes / 1e9):0} GB available";
        level.Value = plan.FreeBytes > 0 ? Math.Min(1, (double)plan.NeededBytes / plan.FreeBytes) : 1;
        level.ShowError = plan.Blocked;
        // What stops an iPhone or a macOS machine the engine says in its own words. macOS' stands with its tool already.
        var trouble = Making && looks.TryGetValue(system, out var look) && look.Problem is null ? look.MakingProblem ?? plan.DiskWarning : IsApple && plan.Blocked ? null : plan.DiskWarning;
        diskNote!.Message = trouble ?? "";
        diskNote.IsOpen = trouble is not null;
        var caution = memory is { } chosen ? services.Sizes.MemoryCaution(chosen) : plan.MemoryWarning;
        memoryNote!.Message = caution ?? "";
        memoryNote.IsOpen = caution is not null;
        UpdateCreate();
    }

    void Options()
    {
        var plan = Plan;
        var title = Ui.Text("Options");
        var chosen = Ui.Text("", "SecondaryCaptionStyle");
        void Summary() => chosen.Text = $"{cores ?? plan.Cores.Recommended} cores, {memory ?? plan.MemoryGiB.Recommended} GB memory{(system == GuestOS.IOS ? "" : $", {storage ?? plan.StorageGiB.Recommended} GB storage")}";
        Summary();
        var words = Ui.Column(0, title, chosen);
        words.Margin = new Thickness(0, 12, 0, 12);
        var rows = Ui.Column(0,
            Sizes.Row("Cores", "", plan.Cores, cores ?? plan.Cores.Recommended, 1, v => { cores = v; Summary(); }).Inside(),
            Sizes.Row("Memory", " GB", plan.MemoryGiB, memory ?? plan.MemoryGiB.Recommended, 1, v => { memory = v; Summary(); UpdateSpace(); }).Inside());
        var disk = Sizes.Row("Storage", " GB", plan.StorageGiB, storage ?? plan.StorageGiB.Recommended, system == GuestOS.Android ? 2 : 16, v => { storage = v; Summary(); }).Inside();
        disk.Detail += "\n" + (system == GuestOS.Android ? "Takes only what the phone uses. It can be raised once later, not lowered." : "Takes only what it uses. It can be raised later, not lowered.")
            + (system == GuestOS.MacOS ? " macOS then needs three commands typed inside it." : "");
        if (system != GuestOS.IOS) rows.Children.Add(disk);   // every phone gets the tool's own
        if (system == GuestOS.Ubuntu || (system == GuestOS.Windows && !discIsFile))
            rows.Children.Add(SettingRow.Switch("Keep the installer", "Skips the download next time", keepDownload, on => keepDownload = on).Row.Inside());
        var expander = new Expander { Header = words, Content = rows, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(expander, "Options");
        Add(expander);
    }

    // MARK: Create

    void UpdateCreate()
    {
        var disc = system != GuestOS.Windows || (discIsFile ? discFile is not null
            : Uri.TryCreate(discAddress, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps);
        create.IsEnabled = ready && name.Trim().Length > 0 && disc && !Plan.Blocked && (!IsApple || AppleReady);
    }

    void Create()
    {
        var title = name.Trim();
        var windows = system == GuestOS.Windows;
        var request = new CreateRequest(FolderName(title), system)
        {
            DisplayName = title, Version = versions.GetValueOrDefault(system), Device = system == GuestOS.Android ? phone : Making ? model.Id : null,
            Cpus = cores, MemoryGiB = memory, DiskGiB = storage, KeepInstaller = keepDownload,
            IsoPath = windows && discIsFile ? discFile : null, IsoUrl = windows && !discIsFile ? discAddress : null,
        };
        if (system == GuestOS.IOS && !Making) request = request.Linking(linked!.Folder);
        try
        {
            services.Library.Create(request);
            window.GoHome();
            Done?.Invoke();
        }
        catch (Exception error) { window.ShowError(error); }
    }
}

/// <summary>A row for a size: its range and what Sparehost would choose are written under its name.</summary>
static class Sizes
{
    public static SettingRow Row(string title, string unit, SizeRange range, int now, int step, Action<int> changed) => new(title, Range(unit, range), Box(range, now, step, changed));

    /// <summary>A number box takes what was typed when it is left or at Enter. This takes it now.</summary>
    public static void TakeTyped(NumberBox box)
    {
        if (Ui.Find<TextBox>(box, _ => true) is { } typed && double.TryParse(typed.Text, out var number) && number != box.Value) box.Value = Math.Clamp(Math.Round(number), box.Minimum, box.Maximum);
    }

    public static NumberBox Box(SizeRange range, int now, int step, Action<int> changed)
    {
        var box = new NumberBox
        {
            Minimum = range.Least, Maximum = Math.Max(range.Most, range.Least), Value = now, SmallChange = step, LargeChange = step * 4,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten, MinWidth = 160,
        };
        box.ValueChanged += (_, e) =>
        {
            if (double.IsNaN(e.NewValue)) box.Value = double.IsNaN(e.OldValue) ? now : e.OldValue;   // emptied
            else if (e.NewValue != Math.Round(e.NewValue)) box.Value = Math.Round(e.NewValue);
            else changed((int)e.NewValue);
        };
        return box;
    }

    public static string Range(string unit, SizeRange range) =>
        range.Least >= range.Most ? $"{range.Most}{unit} is the most this computer can give"
        : $"{range.Least} to {range.Most}{unit}, {range.Recommended}{unit} recommended";
}
