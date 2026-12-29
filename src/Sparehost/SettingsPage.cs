using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sparehost.Engine;

namespace Sparehost;

/// <summary>Settings, in a tab: Sparehost's own, a page for each machine, and About. Every change applies at once.</summary>
public sealed class SettingsPage : UserControl
{
    const string General = "#general", About = "#about";
    public const string Website = "https://github.com/badsoorat/sparehost-windows";

    readonly AppServices services;
    readonly MainWindow window;
    readonly NavigationView view = new()
    {
        IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, PaneTitle = "Settings", OpenPaneLength = 280,
        PaneDisplayMode = NavigationViewPaneDisplayMode.Auto, ExpandedModeThresholdWidth = 860, CompactModeThresholdWidth = 640,
    };
    readonly NavigationViewItemHeader machinesTitle = new() { Content = "Virtual machines" };
    readonly NavigationViewItem general, about;
    readonly ContentControl header = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    MachineSettings? machine;
    ScrollViewer? page;
    Action? leave;

    public SettingsPage(AppServices services, MainWindow window)
    {
        (this.services, this.window) = (services, window);
        general = Item(General, "General", "\uE713");
        about = Item(About, "About", "\uE946");
        view.MenuItems.Add(general);
        view.MenuItems.Add(machinesTitle);
        view.FooterMenuItems.Add(about);
        view.SelectionChanged += (_, args) => { if (args.SelectedItem is NavigationViewItem { Tag: string place }) Show(place); };
        // The title stands in the view's own header, beside the menu button when the list is away; its place is ours (Fit).
        view.Header = header;
        view.AlwaysShowHeader = true;
        view.Resources["NavigationViewHeaderMargin"] = view.Resources["NavigationViewMinimalHeaderMargin"] = new Thickness(0);
        view.DisplayModeChanged += (_, _) => Fit();
        FillList();
        services.Library.Changed += LibraryChanged;
        Content = view;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
    }

    /// <summary>What F6 goes through: the list, and the page.</summary>
    public IReadOnlyList<UIElement> Parts => page is null ? [view] : view.DisplayMode == NavigationViewDisplayMode.Minimal ? [page] : [(UIElement?)Ui.Find<FrameworkElement>(view, part => part.Name == "PaneContentGrid") ?? view, page];

    /// <summary>The keyboard starts on the chosen page's line in the list, or on the page when the list is away.</summary>
    public void TakeKeyboard()
    {
        if (this.HasKeyboard()) return;
        if (view.DisplayMode == NavigationViewDisplayMode.Minimal || view.SelectedItem is not NavigationViewItem item || !item.Focus(FocusState.Programmatic))
            if (page is not null) Ui.FocusFirstIn(page);
    }

    /// <summary>Windows' margins: 12 while the list is away, and more room beside it.</summary>
    void Fit()
    {
        var narrow = view.DisplayMode == NavigationViewDisplayMode.Minimal;
        header.Margin = narrow ? new Thickness(12, 8, 12, 4) : new Thickness(24, 24, 24, 0);
        if (page?.Content is FrameworkElement inside) inside.Margin = narrow ? new Thickness(12, 0, 12, 12) : new Thickness(24, 0, 24, 24);
    }

    static NavigationViewItem Item(string place, string title, string glyph) => new() { Tag = place, Content = title, Icon = new FontIcon { Glyph = glyph } };

    /// <param name="name">A machine's page; null: Sparehost's own.</param>
    public void Go(string? name)
    {
        FillList();
        view.SelectedItem = name is null ? view.SelectedItem ?? general : Items.FirstOrDefault(item => (string)item.Tag == name) ?? general;
        if (name is null) view.SelectedItem = general;
    }

    /// <summary>What was changed a moment ago, or is still in a box, is kept now.</summary>
    public void Save() => machine?.Save();

    public void Close()
    {
        services.Library.Changed -= LibraryChanged;
        Leave();
    }

    void Leave() { leave?.Invoke(); leave = null; machine = null; }

    // MARK: The list

    IEnumerable<NavigationViewItem> Items => view.MenuItems.OfType<NavigationViewItem>().Where(item => item != general);

    void LibraryChanged() => Ui.Post(() => { FillList(); machine?.Refresh(); });

    void FillList()
    {
        var entries = services.Library.Entries.Where(e => e.Machine.Installed).ToList();
        foreach (var gone in Items.Where(item => entries.All(e => e.Machine.Name != (string)item.Tag)).ToList())
        {
            if (ReferenceEquals(view.SelectedItem, gone)) view.SelectedItem = general;
            view.MenuItems.Remove(gone);
        }
        foreach (var entry in entries)
        {
            var item = Items.FirstOrDefault(item => (string)item.Tag == entry.Machine.Name);
            if (item is null) view.MenuItems.Add(item = Item(entry.Machine.Name, "", Words.Icon(entry.Machine.Guest)));
            if (item.Content as string != Words.Title(entry.Machine)) item.Content = Words.Title(entry.Machine);
        }
        machinesTitle.Show(entries.Count > 0);
    }

    void Show(string place)
    {
        Leave();
        var (title, rows) = place switch
        {
            General => ("General", GeneralRows()),
            About => ("About", AboutRows()),
            _ => window.Entry(place) is { } entry ? MachineRows(entry.Machine) : ("", new StackPanel()),
        };
        var heading = Ui.Text(title, "TitleTextBlockStyle");
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        if (machine is not null) machine.Renamed += name => heading.Text = name;
        // Both are as wide as Windows lets a settings page be, so the title stands over the cards at any width.
        var over = new Grid { MaxWidth = 1000 };
        over.Children.Add(heading);
        header.Content = over;
        rows.Margin = new Thickness(0, 12, 0, 0);
        rows.MaxWidth = 1000;
        view.Content = page = new ScrollViewer { Content = Ui.Wide(rows) };
        Fit();
    }

    (string, StackPanel) MachineRows(Machine which)
    {
        machine = new MachineSettings(services, window, which);
        leave = machine.Close;
        return (Words.Title(which), machine.Rows);
    }

    internal static TextBlock Section(string title)
    {
        var text = Ui.Text(title, "SectionTitleStyle");
        AutomationProperties.SetHeadingLevel(text, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return text;
    }

    // MARK: General

    StackPanel GeneralRows()
    {
        var settings = services.Settings;
        void Keep(Action change) { try { change(); } catch (Exception error) { window.ShowError(error); } }
        var rows = Ui.Column(4,
            SettingRow.Switch("Keep toolbar in full screen", "The tabs and buttons stay visible when the window fills the screen", settings.KeepToolbarInFullScreen, on => Keep(() => settings.KeepToolbarInFullScreen = on), "\uE740").Row,
            SettingRow.Switch("Ask before closing a tab", "Closing a tab shuts its virtual machine down", settings.AskBeforeClosingTab, on => Keep(() => settings.AskBeforeClosingTab = on), "\uE897").Row,
            Section("Updates"));

        var install = SettingRow.Switch("Install updates automatically", "Downloaded quietly, installed when Sparehost quits", settings.InstallUpdates, on => Keep(() => settings.InstallUpdates = on), "\uE896");
        install.Toggle.IsEnabled = settings.CheckForUpdates;
        var check = SettingRow.Switch("Check for updates automatically", "Once a day, from Sparehost's releases on GitHub", settings.CheckForUpdates, on => { Keep(() => settings.CheckForUpdates = on); install.Toggle.IsEnabled = on; }, "\uE895");
        rows.Children.Add(check.Row);
        rows.Children.Add(install.Row);
        rows.Children.Add(UpdateRow());

        rows.Children.Add(Section("Storage"));
        var folder = services.Store.Root;
        var place = new SettingRow("Where virtual machines are kept", $"{folder}\n{HomeSummary.Gb(services.FreeSpace())} free there", Ui.Button("Open folder", () =>
        {
            try { Directory.CreateDirectory(folder); Process.Start("explorer.exe", $"\"{folder}\"")?.Dispose(); }
            catch (Exception error) { window.ShowError(error); }
        }), "\uEDA2");
        rows.Children.Add(place);
        return rows;
    }

    SettingRow UpdateRow()
    {
        var updates = services.Updates;
        var busy = new ProgressRing { Width = 20, Height = 20, IsActive = false };
        Button? check = null;
        check = Ui.Button("Check now", async () =>
        {
            check!.AllowFocusWhenDisabled = true;
            check.IsEnabled = false;
            busy.IsActive = true;
            try { await updates.CheckAsync(); }
            catch (Exception error) { window.ShowError(error); }
            busy.IsActive = false;
            check.IsEnabled = true;
        });
        var row = new SettingRow($"Sparehost {updates.Version}", updates.Status, Ui.Row(12, busy, check), "\uE946");
        busy.VerticalAlignment = VerticalAlignment.Center;
        void Changed() => Ui.Post(() => row.Detail = updates.Status);
        updates.Changed += Changed;
        leave = () => updates.Changed -= Changed;
        return row;
    }

    // MARK: About

    StackPanel AboutRows()
    {
        var rows = Ui.Column(4, AboutCard(),
            Section("Keyboard shortcuts"));
        var shortcuts = Ui.Column(12);
        foreach (var (words, keys) in new[]
        {
            ("New virtual machine", "Ctrl+N"), ("Settings", "Ctrl+Comma"), ("Next tab, previous tab", "Ctrl+Tab, Ctrl+Shift+Tab"), ("Go to a tab", "Ctrl+1 to Ctrl+9"), ("Close tab", "Ctrl+W"), ("Show the keys for buttons", "Alt"),
            ("Full screen", "F11"), ("Take screenshot", "Ctrl+Shift+S"), ("Next part of the window", "F6"), ("Take the keyboard back from a virtual machine", "Ctrl+Alt"),
        }) shortcuts.Children.Add(Ui.Columns("*,auto", Ui.Text(words), Ui.Text(keys, "SecondaryTextStyle", wrap: false)));
        var card = new Grid { Style = Ui.Style("SettingCardStyle"), Padding = new Thickness(16) };
        card.Children.Add(shortcuts);
        rows.Children.Add(card);
        return rows;
    }

    /// <summary>What Sparehost is and what it is made with, as Windows' own About pages have it.</summary>
    Expander AboutCard()
    {
        static TextBlock Small(string text) { var words = Ui.Text(text, "SecondaryCaptionStyle"); words.MaxWidth = Ui.Paragraph; words.HorizontalAlignment = HorizontalAlignment.Left; return words; }
        static HyperlinkButton Link(string words, string address) => new() { Content = words, NavigateUri = new Uri(address), Margin = new Thickness(-12, 0, 0, 0) };

        var name = Ui.Column(0, Ui.Text("Sparehost"), Small("© 2026 badsoorat (Sparehost) · © 2026 Govijr (terminal-mac) · MIT License"));
        name.VerticalAlignment = VerticalAlignment.Center;
        var version = Ui.Text(services.Updates.Version, "SecondaryTextStyle", wrap: false);
        version.VerticalAlignment = VerticalAlignment.Center;
        var head = Ui.Columns("auto,*,auto", AppIcon(), name, version);
        head.ColumnSpacing = 16;
        head.Padding = new Thickness(0, 12, 0, 12);

        var inside = Ui.Column(4, Small("Ubuntu, Windows and Android on this computer, each in its own virtual machine."),
            Ui.Row(16, Link("Website", Website), Link("Report a problem", Website + "/issues")));
        var title = Ui.Text("Made with", "BodyStrongTextBlockStyle");
        title.Margin = new Thickness(0, 12, 0, 0);
        inside.Children.Add(title);
        foreach (var (what, address, words) in new[]
        {
            ("QEMU", "https://www.qemu.org", "© Fabrice Bellard and the QEMU project's developers. GPL 2. Runs the Ubuntu and Windows machines. Not part of Sparehost: it is installed on its own."),
            ("Android Emulator", "https://developer.android.com/studio/run/emulator", "© Google LLC and the Android Open Source Project. Not part of Sparehost: this computer downloads it from Google after you agree to Google's terms."),
            ("Windows App SDK", "https://github.com/microsoft/WindowsAppSDK", "© Microsoft Corporation. Microsoft's license terms."),
            (".NET", "https://dotnet.microsoft.com", "© .NET Foundation and Contributors. MIT License."),
            ("Velopack", "https://velopack.io", "© Velopack Ltd. and contributors. MIT License. Installs Sparehost and its updates."),
        }) inside.Children.Add(Ui.Column(0, Link(what, address), Small(words)));
        var names = Small("Ubuntu is a trademark of Canonical Ltd., Windows of Microsoft, Android of Google LLC, and macOS and iOS of their owners. Sparehost is not made or endorsed by any of them.");
        names.Margin = new Thickness(0, 16, 0, 0);
        inside.Children.Add(names);

        var card = new Expander { Header = head, Content = inside, IsExpanded = true, Padding = new Thickness(64, 12, 16, 16), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(card, $"Sparehost {services.Updates.Version}");
        return card;
    }

    /// <summary>The program's own icon, from its file.</summary>
    static Image AppIcon()
    {
        var image = new Image { Width = 32, Height = 32 };
        AutomationProperties.SetAccessibilityView(image, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        image.Loaded += async (_, _) =>
        {
            try
            {
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Environment.ProcessPath);
                using var picture = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 64);
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                await bitmap.SetSourceAsync(picture);
                image.Source = bitmap;
            }
            catch (Exception error) { App.Log(error); }
        };
        return image;
    }
}
