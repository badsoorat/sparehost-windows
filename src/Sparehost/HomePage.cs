using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Sparehost.Engine;
using VirtualKey = Windows.System.VirtualKey;

namespace Sparehost;

/// <summary>Home: a dashed "New virtual machine" card, then every machine as a card in a grid that fits any width; an invitation when there is none.</summary>
public sealed class HomePage : UserControl
{
    const double CardMinWidth = 246, Gap = 8;
    static readonly string[] Sorts = ["Last used", "Name", "Size"];

    readonly AppServices services;
    readonly MainWindow window;
    readonly Grid grid = new() { ColumnSpacing = Gap, RowSpacing = 16, Margin = new Thickness(-8, 0, -8, 0) };
    readonly StackPanel notices = new();
    readonly InfoBar update = new() { Margin = new Thickness(0, 0, 0, 16), Severity = InfoBarSeverity.Informational, IsClosable = true };
    readonly TextBlock summary = Ui.Text("", "SecondaryTextStyle");
    readonly ComboBox sort = new() { ItemsSource = Sorts, SelectedIndex = 0, MinWidth = 120, AccessKey = "B", TabIndex = 0 };
    readonly TextBlock can = Ui.Text("", "SecondaryTextStyle");   // what can be made on this computer
    readonly Grid header;
    readonly StackPanel empty;
    readonly Button newCard, invite;
    readonly Dictionary<string, Card> cards = [];
    readonly DispatcherQueueTimer clock;
    List<string> order = [];
    Dictionary<string, long> sizes = [];
    int columns;
    bool front = true, measuring;

    public HomePage(AppServices services, MainWindow window)
    {
        (this.services, this.window) = (services, window);
        if (Array.IndexOf(Sorts, services.Settings.Remembered("homeOrder")) is >= 0 and var kept) sort.SelectedIndex = kept;
        var sortBy = Ui.Text("Sort by", wrap: false);
        sortBy.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLabeledBy(sort, sortBy);
        sort.SelectionChanged += (_, _) => { services.Settings.Remember("homeOrder", Sorts[sort.SelectedIndex]); Update(services.Library.Entries, services.Library.Setups); };

        var title = Ui.Text("Virtual machines", "TitleTextBlockStyle");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        var sorting = Ui.Row(12, sortBy, sort);
        sorting.VerticalAlignment = VerticalAlignment.Bottom;
        header = Ui.Columns("*,auto", Ui.Column(4, Marked(title), summary), sorting);
        header.ColumnSpacing = 16;
        header.Margin = new Thickness(0, 0, 0, 16);

        newCard = NewCard();
        invite = Ui.Button("New virtual machine", () => window.New(null), accent: true);
        invite.HorizontalAlignment = HorizontalAlignment.Center;
        invite.Margin = new Thickness(0, 16, 0, 0);
        invite.AccessKey = "N";
        var art = Ui.Art(GuestOS.Windows, new FontIcon { Glyph = "\uE7F4", FontSize = 40 });
        (art.Width, art.Height, art.Margin, art.HorizontalAlignment) = (96, 96, new Thickness(0, 0, 0, 12), HorizontalAlignment.Center);
        var heading = Ui.Text("Create a virtual machine", "TitleTextBlockStyle");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        heading.TextAlignment = can.TextAlignment = TextAlignment.Center;
        empty = Ui.Column(4, art, Marked(heading), can, invite);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.Margin = new Thickness(0, 72, 0, 0);

        update.Closed += (_, _) => { updateSeen = services.Updates.ReadyVersion; update.Show(false); };
        services.Updates.Changed += () => Ui.Post(ShowUpdate);
        services.Ready.Changed += ShowNotices;
        ShowUpdate();
        ShowNotices();

        var above = Ui.Column(0, update, notices);   // each notice brings the space under it, so none leaves none
        var page = Ui.Column(0, above, header, grid, empty);
        page.Margin = new Thickness(32, 28, 32, 32);
        page.MaxWidth = 1600;
        page.SizeChanged += (_, e) => Relayout(e.NewSize.Width + 16);
        Content = new ScrollViewer { Content = page };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        grid.TabFocusNavigation = KeyboardNavigationMode.Local;
        grid.KeyDown += (_, e) => e.Handled = e.Handled || Walk(e.Key);

        // Pictures of running machines, now and then: Home is a glance, not a second screen.
        clock = Ui.Every(TimeSpan.FromSeconds(2), () => { if (front) TakePictures(); return true; });
        _ = services.Ready.CheckAsync();
    }

    /// <summary>Made-up machines say so beside the title, so no picture of them passes for real ones.</summary>
    FrameworkElement Marked(TextBlock title)
    {
        if (services.Demo is null) return title;
        var mark = new Border { Style = Ui.Style("DemoMarkStyle"), Child = Ui.Text("Demo", "BadgeTextStyle", wrap: false) };
        var row = Ui.Row(12, title, mark);
        row.HorizontalAlignment = title.TextAlignment == TextAlignment.Center ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        return row;
    }

    public void InFront(bool now) { front = now; if (now) { TakePictures(); Measure(); } }

    /// <summary>The keyboard starts on what there is to do here, not on the title bar.</summary>
    public void FocusFirst(int tries = 5)
    {
        // The cards take their places only once the window knows its width.
        if (front && !(empty.Visibility == Visibility.Visible ? invite : newCard).Focus(FocusState.Programmatic) && tries > 0) Ui.After(TimeSpan.FromMilliseconds(60), () => FocusFirst(tries - 1));
    }

    /// <summary>F6 came here.</summary>
    public bool FocusCard() => (empty.Visibility == Visibility.Visible ? invite : newCard).Focus(FocusState.Keyboard);

    void TakePictures()
    {
        foreach (var card in cards.Values.OfType<MachineCard>()) card.TakePicture(services.Library.Running(card.Machine.Name)?.Screen);
    }

    // MARK: Notices

    string? updateSeen;
    void ShowUpdate()
    {
        var ready = services.Updates.ReadyVersion;
        update.Message = services.Updates.Status;
        update.Show(update.IsOpen = ready is not null && ready != updateSeen);
    }

    /// <summary>What this computer still needs. The button says what it does, and nothing runs before it is pressed.</summary>
    void ShowNotices()
    {
        notices.Children.Clear();
        string[] kinds = [.. new[] { (GuestOS.Ubuntu, "Ubuntu"), (GuestOS.Windows, "Windows"), (GuestOS.Android, "an Android phone") }.Where(k => services.Unavailable(k.Item1) is null).Select(k => k.Item2)];
        var list = kinds.Length < 2 ? string.Concat(kinds) : string.Join(", ", kinds[..^1]) + " or " + kinds[^1];
        newKinds.Text = kinds.Length == 0 ? "See why for each system" : list.Replace("an Android phone", "Android", StringComparison.Ordinal);
        can.Text = kinds.Length == 0 ? "This computer can't run any yet. New virtual machine says why for each system."
            : $"Run {list} on this computer, in a tab of its own";
        if (services.Ready.RestartNeeded)
            notices.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Title = "Restart this computer", Message = "Restart to finish turning it on. Shut down your virtual machines first." });
        foreach (var finding in services.Ready.Trouble)
        {
            // What the engine finds missing keeps machines from running at all; only a phone's helper makes them just slower.
            var bar = new InfoBar { IsOpen = true, IsClosable = false, Severity = finding.Id == "android" ? InfoBarSeverity.Warning : InfoBarSeverity.Error, Title = finding.Title, Message = finding.Detail };
            if (finding.Fix is not null) bar.ActionButton = FixButton(services, window, finding);
            else if (Help(finding) is { } help) bar.ActionButton = help;
            notices.Children.Add(bar);
        }
        foreach (var bar in notices.Children.OfType<InfoBar>()) bar.Margin = new Thickness(0, 0, 0, 16);
    }

    internal static Button FixButton(AppServices services, MainWindow window, HostFinding finding, bool accent = false)
    {
        var button = Ui.Button(finding.FixLabel ?? "Fix it", async () =>
        {
            try { await services.Ready.FixAsync(finding); }
            catch (Exception error) { window.ShowError(error); }
        });
        if (accent) button.Style = Ui.Style("AccentButtonStyle");
        button.IsEnabled = services.Ready.Fixing is null;
        // The shield says Windows will ask for an administrator.
        if (services.Ready.Fixing == finding.Id) button.Content = Ui.Row(8, new ProgressRing { Width = 20, Height = 20, MinWidth = 20, MinHeight = 20 }, Ui.Text(finding.FixLabel ?? "Fix it", wrap: false));
        else if (finding.Fix is { NeedsAdmin: true }) button.Content = Ui.Row(8, Ui.Icon("\uEA18"), Ui.Text(finding.FixLabel ?? "Fix it", wrap: false));
        AutomationProperties.SetName(button, finding.FixLabel ?? "Fix it");
        return button;
    }

    /// <summary>What only the person can do, in the computer's firmware: Microsoft's own instructions for it.</summary>
    internal static HyperlinkButton? Help(HostFinding finding) => finding.Id == "virtualization" && !finding.Title.Contains("virtual machine", StringComparison.Ordinal)
        ? new() { Content = "How to turn it on", NavigateUri = new Uri("https://support.microsoft.com/windows/experience/enable-virtualization-on-windows") } : null;

    // MARK: Cards

    public void Update(IReadOnlyList<LibraryEntry> entries, IReadOnlyList<ISetupJob> setups)
    {
        // A setup that runs or failed shows as one card, whether or not its machine is in the folder already.
        var jobs = setups.ToDictionary(s => s.Name);
        var names = jobs.Keys.Concat(Sorted(entries.Where(e => !jobs.ContainsKey(e.Machine.Name)))).ToList();
        foreach (var name in cards.Keys.ToList())
            if (!names.Contains(name) || cards[name] is SetupCard != jobs.ContainsKey(name) || cards[name] is SetupCard old && !old.Shows(jobs[name])) { cards[name].Close(); cards.Remove(name); order.Remove(name); }
        foreach (var entry in entries.Where(e => !jobs.ContainsKey(e.Machine.Name)))
        {
            if (!cards.TryGetValue(entry.Machine.Name, out var card)) cards[entry.Machine.Name] = card = new MachineCard(entry, services, window);
            ((MachineCard)card).Update(entry, sizes.TryGetValue(entry.Machine.Name, out var size) ? size : null);
        }
        foreach (var job in setups)
            if (!cards.ContainsKey(job.Name)) cards[job.Name] = new SetupCard(job, services, window);

        order = names;
        Place();
        var none = names.Count == 0;
        empty.Show(none);
        header.Show(!none);
        grid.Show(!none);
        ShowSummary(entries);
        Measure();
    }

    IEnumerable<string> Sorted(IEnumerable<LibraryEntry> entries) => sort.SelectedIndex switch
    {
        1 => entries.OrderBy(e => Words.Title(e.Machine), StringComparer.CurrentCultureIgnoreCase).Select(e => e.Machine.Name),
        2 => entries.OrderByDescending(e => sizes.GetValueOrDefault(e.Machine.Name)).ThenBy(e => Words.Title(e.Machine), StringComparer.CurrentCultureIgnoreCase).Select(e => e.Machine.Name),
        _ => HomeOrder.Sorted(entries.Select(e => { var (used, made) = services.Times(e.Machine.Name); return new HomeOrder.Entry(e.Machine.Name, Words.Title(e.Machine), used, made); })).Select(e => e.Name),
    };

    void ShowSummary(IReadOnlyList<LibraryEntry> entries) =>
        summary.Text = HomeSummary.Line(entries.Count, sizes.Values.Sum(), free, entries.Count(e => e.State is EntryState.Running or EntryState.RunningElsewhere));

    long free;
    /// <summary>How much each machine takes: read on another thread, since a machine's folder can hold many files.</summary>
    async void Measure()
    {
        if (measuring || !front) return;
        measuring = true;
        try
        {
            var names = services.Library.Entries.Select(e => e.Machine.Name).ToList();
            var (found, room) = await Task.Run(() => (names.ToDictionary(name => name, name => services.SpaceUsed(name)), services.FreeSpace()));
            var changed = found.Count != sizes.Count || found.Any(pair => sizes.GetValueOrDefault(pair.Key) != pair.Value);
            (sizes, free) = (found, room);
            if (changed) Update(services.Library.Entries, services.Library.Setups);
            ShowSummary(services.Library.Entries);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Failure) { }
        finally { measuring = false; }
    }

    // MARK: Grid

    /// <summary>As many columns as fit, as on the Mac.</summary>
    void Relayout(double width)
    {
        var fit = Math.Max(1, (int)((width + Gap) / (CardMinWidth + Gap)));
        if (columns == fit) return;
        columns = fit;
        grid.ColumnDefinitions.Clear();
        for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Place();
    }

    /// <summary>Cards that stay keep their place in the window, so the keyboard stays on its card.</summary>
    void Place()
    {
        if (columns == 0) return;
        List<FrameworkElement> wanted = [newCard, .. order.Select(name => cards[name].Widget)];
        for (var i = grid.Children.Count - 1; i >= 0; i--) if (!wanted.Contains((FrameworkElement)grid.Children[i])) grid.Children.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            Grid.SetColumn(wanted[i], i % columns);
            Grid.SetRow(wanted[i], i / columns);
            // The Tab key goes through them as they are seen, not as they came.
            foreach (var button in Card.Buttons(wanted[i], all: true)) button.TabIndex = i + 1;   // 0: the box that sorts them
            if (!grid.Children.Contains(wanted[i])) grid.Children.Add(wanted[i]);
        }
        var rows = (wanted.Count + columns - 1) / columns;
        while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
    }

    /// <summary>
    /// The arrow keys go through the cards as they are seen: left and right also stop at the buttons on a card, up and down keep
    /// to the column. The Tab key stops once at each card.
    /// </summary>
    bool Walk(VirtualKey key)
    {
        List<UIElement> places = [newCard, .. order.Select(name => cards[name].Widget)];
        var at = places.FindIndex(card => card.HasKeyboard());
        if (at < 0 || XamlRoot is null) return false;
        var stops = places.SelectMany(Stops).ToList();
        var now = stops.IndexOf(FocusManager.GetFocusedElement(XamlRoot) as Control ?? newCard);
        if (now < 0) return false;
        var next = key switch
        {
            VirtualKey.Left => stops.ElementAtOrDefault(now - 1), VirtualKey.Right => stops.ElementAtOrDefault(now + 1),
            VirtualKey.Up => First(at - columns), VirtualKey.Down => First(at + columns),
            VirtualKey.Home => First(0), VirtualKey.End => First(places.Count - 1),
            _ => null,
        };
        if (next is null) return false;
        next.StartBringIntoView();
        next.IsTabStop = true;
        return next.Focus(FocusState.Keyboard);

        Control? First(int place) => places.ElementAtOrDefault(place) is { } card ? Stops(card).FirstOrDefault() : null;
        static IEnumerable<Control> Stops(UIElement card) => Card.Buttons(card);
    }

    /// <summary>Under the first card: what can be made here.</summary>
    readonly TextBlock newKinds = Ui.Text("", "CardDetailStyle");

    Button NewCard()
    {
        var inside = new Grid();
        inside.Children.Add(new Rectangle { Style = Ui.Style("DashedStyle"), StrokeDashArray = [4, 3] });
        var label = Ui.Column(4, Ui.Icon("\uE710", 24, "CardIconStyle"), Ui.Text("New virtual machine", "BodyStrongTextBlockStyle"));
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        inside.Children.Add(label);
        var button = new Button { Style = Ui.Style("CardButtonStyle"), Content = Ui.Column(8, Card.Frame(inside), newKinds) };
        Ui.Name(button, "New virtual machine", "Ctrl+N");
        button.AccessKey = "N";
        button.Click += (_, _) => window.New(null);
        return button;
    }
}

/// <summary>One card: a picture on top, the name and state under it, and what can be done with it.</summary>
public abstract class Card
{
    /// <summary>The picture keeps a 16:10 shape at any card width, and grows when the words on it need more.</summary>
    public static Grid Frame(params UIElement[] inside)
    {
        var frame = new Grid();
        foreach (var part in inside) frame.Children.Add(part);
        frame.SizeChanged += (_, e) => { if (e.NewSize.Width > 0) frame.MinHeight = Math.Floor(e.NewSize.Width * 10 / 16); };
        return frame;
    }

    public Grid Widget { get; } = new() { VerticalAlignment = VerticalAlignment.Top };

    /// <summary>The Tab key passes this button by; the arrow keys make it a stop for as long as they are on it (HomePage.Walk).</summary>
    protected static void ArrowsOnly(params Control[] buttons)
    {
        foreach (var button in buttons)
        {
            button.IsTabStop = false;
            button.LostFocus += (_, _) => button.IsTabStop = false;
        }
    }

    /// <summary>The buttons on a card that can be pressed now, in their order.</summary>
    public static IEnumerable<ButtonBase> Buttons(UIElement under, bool all = false) => under switch
    {
        { Visibility: Visibility.Collapsed } when !all => [],
        ButtonBase button => all || button.IsEnabled ? [button] : [],
        Panel panel => panel.Children.SelectMany(part => Buttons(part, all)),
        Border { Child: { } child } => Buttons(child, all),
        _ => [],
    };

    /// <summary>The same menu under the pointer's second button and the keyboard's menu key, as everywhere on Windows.</summary>
    protected void Menu(MenuFlyout menu, Func<FrameworkElement> keyboardPlace) => Widget.ContextRequested += (_, e) =>
    {
        if (e.TryGetPosition(Widget, out var at)) menu.ShowAt(Widget, new FlyoutShowOptions { Position = at });
        else menu.ShowAt(keyboardPlace());
        e.Handled = true;
    };

    protected TextBlock Title { get; } = Ui.Text("", "BodyStrongTextBlockStyle", wrap: false);
    protected TextBlock Size { get; } = Ui.Text("", "CardDetailStyle", wrap: false);
    protected TextBlock Line { get; } = Ui.Text("", "CardDetailStyle", wrap: false);

    protected StackPanel Under()
    {
        Size.VerticalAlignment = VerticalAlignment.Center;
        var name = Ui.Columns("*,auto", Title, Size);
        name.ColumnSpacing = 8;
        return Ui.Column(0, name, Line);
    }

    public virtual void Close() { }
}

public sealed class MachineCard : Card
{
    readonly MainWindow window;
    readonly AppServices services;
    readonly Border picture, phone;
    readonly FontIcon icon;
    readonly Border badge;
    readonly Button open, start, more;
    readonly MenuFlyoutItem menuStart, menuShutDown, menuRestart, menuTurnOff, menuDelete;
    readonly MenuFlyoutSeparator menuPower = new();
    LibraryEntry entry;
    bool taking;
    DateTime keptAt;

    public MachineCard(LibraryEntry entry, AppServices services, MainWindow window)
    {
        (this.entry, this.window, this.services) = (entry, window, services);
        var os = entry.Machine.Guest;
        icon = new FontIcon { Glyph = Words.Icon(os), FontSize = 40 };
        picture = new Border { CornerRadius = new CornerRadius(8) };
        phone = new Border { CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        badge = new Border
        {
            Style = Ui.Style("FloatingStyle"), Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = Ui.Row(8, new Ellipse { Style = Ui.Style("OnDotStyle") }, Ui.Text("Running", "BadgeTextStyle", wrap: false)),
        };
        var frame = Frame(Ui.Art(os, icon), picture, phone, badge);
        open = new Button { Style = Ui.Style("CardButtonStyle"), Content = Ui.Column(8, frame, Under()) };
        open.Click += (_, _) => window.Open(Machine.Name);
        Widget.Children.Add(open);

        // On the picture's corner, not in the big button: a button inside a button can't be reached by keyboard.
        start = Ui.IconButton("\uE768", "Start", () => window.Start(Machine.Name), 40);
        more = Ui.IconButton("\uE712", "More actions", size: 40);
        Border Floating(Button button) => new() { Style = Ui.Style("FloatingStyle"), Child = button };
        var corner = Ui.Row(8, startPlace = Floating(start), Floating(more));
        corner.HorizontalAlignment = HorizontalAlignment.Right;
        corner.VerticalAlignment = VerticalAlignment.Top;
        corner.Margin = new Thickness(0, 16, 16, 0);
        Widget.Children.Add(corner);

        ArrowsOnly(start, more);
        menuStart = Ui.Item("Start", "\uE768", () => window.Start(Machine.Name));
        menuShutDown = Ui.Item("Shut down…", "\uE71A", () => window.ShutDown(Machine.Name));
        menuRestart = Ui.Item("Restart…", "\uE72C", () => window.Restart(Machine.Name));
        menuTurnOff = Ui.Item("Turn off…", "\uE7E8", () => window.TurnOff(Machine.Name));
        menuDelete = Ui.Item("Delete…", "\uE74D", () => window.Delete(Machine.Name));
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var item in new MenuFlyoutItemBase[]
        {
            Ui.Item("Open", "\uE8A7", () => window.Open(Machine.Name)), menuPower, menuStart, menuShutDown, menuRestart, menuTurnOff, new MenuFlyoutSeparator(),
            Ui.Item("Rename…", "\uE8AC", () => window.Rename(Machine.Name)), Ui.Item("Settings", "\uE713", () => window.OpenSettings(Machine.Name)), new MenuFlyoutSeparator(), menuDelete,
        }) menu.Items.Add(item);
        more.Flyout = menu;
        Menu(menu, () => more);
        Update(entry, null);
    }

    readonly Border startPlace;
    public Machine Machine => entry.Machine;

    public void Update(LibraryEntry now, long? bytes)
    {
        entry = now;
        var state = Words.State(now);
        Title.Text = Words.Title(Machine);
        Size.Text = bytes is { } size ? HomeSummary.Gb(size) : "";
        Line.Text = now.State == EntryState.RunningElsewhere ? state : $"{state} · {Words.Version(Machine)}";
        AutomationProperties.SetName(open, $"{Words.Title(Machine)}, {state}, {Words.Version(Machine)}{(bytes is null ? "" : ", " + Size.Text)}");
        // Read aloud one by one, "Start" alone wouldn't say which.
        Ui.Name(start, $"Start {Words.Title(Machine)}");
        Ui.Name(more, $"More actions for {Words.Title(Machine)}");
        var stopped = now.State == EntryState.Stopped;
        startPlace.Show(stopped && Machine.Installed);
        menuStart.Show(stopped && Machine.Installed);
        menuShutDown.Show(now.State is EntryState.Running or EntryState.RunningElsewhere);
        menuRestart.Show(now.State == EntryState.Running);
        menuTurnOff.Show(now.State is EntryState.Running or EntryState.Starting or EntryState.Stopping);
        menuDelete.IsEnabled = stopped;
        badge.Show(now.State is EntryState.Running or EntryState.RunningElsewhere);
        if (now.State is not (EntryState.Running or EntryState.Stopping)) ShowKept();
        picture.Opacity = phone.Opacity = stopped ? 0.75 : 1;
    }

    /// <summary>The last picture of its screen, which whoever runs it leaves in its folder now and then.</summary>
    async void ShowKept()
    {
        try
        {
            if (services.Thumbnail(Machine.Name) is not { } file) { if (entry.State == EntryState.Stopped) Draw(null, 1); return; }
            var time = File.GetLastWriteTimeUtc(file);
            if (time == keptAt) return;
            keptAt = time;
            // Read whole first: the file is replaced while the machine runs.
            var bytes = await Task.Run(() => File.ReadAllBytes(file));
            var bitmap = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (bitmap.PixelHeight > 0) Draw(bitmap, (double)bitmap.PixelWidth / bitmap.PixelHeight);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Failure or System.Runtime.InteropServices.COMException) { keptAt = default; }   // half written: the next look has it
    }

    public void TakePicture(IScreen? screen)
    {
        if (entry.State == EntryState.RunningElsewhere) { ShowKept(); return; }
        if (screen is null || taking || entry.State is not (EntryState.Running or EntryState.Stopping)) return;
        taking = true;
        var scale = Widget.XamlRoot?.RasterizationScale ?? 1;
        int wantedWidth = (int)(Widget.ActualWidth * scale), wantedHeight = (int)(wantedWidth * 10 / 16);
        _ = Task.Run(() =>
        {
            byte[] pixels = [];
            int width = 0, height = 0;
            double shape = 1;
            try
            {
                (width, height) = screen.CopyFrame(ref pixels);
                if (width > 0 && height > 0)
                {
                    shape = (double)width / height;
                    // A phone is taller than the card: its height decides.
                    (width, height) = Pixels.FitTo(pixels, width, height, screen.IsTouch ? 1 : wantedWidth, wantedHeight);
                    Pixels.MakeSolid(pixels, width * height);
                }
            }
            catch (Exception e) when (e is Failure or IOException or ObjectDisposedException) { width = 0; }
            Ui.Post(() =>
            {
                taking = false;
                if (width > 0 && height > 0 && entry.State is (EntryState.Running or EntryState.Stopping)) Draw(shot = Pixels.Bitmap(shot, pixels, width, height), shape);
            });
        });
    }

    WriteableBitmap? shot;
    ImageSource? shown;

    void Draw(ImageSource? next, double shape)
    {
        icon.Show(next is null);
        if (ReferenceEquals(next, shown)) return;
        shown = next;
        var place = Machine.IsPhone ? phone : picture;
        place.Background = next is null ? null : new ImageBrush { ImageSource = next, Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Top };
        if (!Machine.IsPhone || next is null) return;
        // The whole phone, on its card's colours.
        var tall = Math.Max(60, ((FrameworkElement)phone.Parent).ActualHeight - 24);
        (phone.Height, phone.Width) = (tall, tall * shape);
    }
}

/// <summary>A machine being made: what is happening, how far it is, and a way out. A failed one says why and can be tried again.</summary>
public sealed class SetupCard : Card
{
    readonly ISetupJob job;
    readonly AppServices services;
    readonly MainWindow window;
    readonly ProgressBar bar = new() { Maximum = 100 };
    readonly TextBlock status = Ui.Text("", "CaptionTextBlockStyle"), amount = Ui.Text("", "SecondaryCaptionStyle"), why = Ui.Text("", "CaptionTextBlockStyle");
    readonly StackPanel work, failed;
    readonly Button stop;
    readonly HyperlinkButton details;
    readonly TextBlock all = Ui.Text("");
    readonly string title;
    bool closed;

    public SetupCard(ISetupJob job, AppServices services, MainWindow window)
    {
        (this.job, this.services, this.window) = (job, services, window);
        title = services.RequestOf(job).DisplayName ?? Words.Usual(job.Os);
        Title.Text = title;
        foreach (var label in new[] { status, why }) { label.TextAlignment = TextAlignment.Center; label.MaxLines = 3; label.TextTrimming = TextTrimming.CharacterEllipsis; }
        amount.TextAlignment = TextAlignment.Center;
        AutomationProperties.SetName(bar, $"Setting up “{title}”");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(why, AutomationLiveSetting.Assertive);
        work = Ui.Column(12, status, bar, amount);

        // A long reason is cut on the card and stands whole behind Details.
        all.IsTextSelectionEnabled = true;
        all.MaxWidth = Ui.Paragraph;
        details = new HyperlinkButton { Content = "Details", Padding = new Thickness(4, 0, 4, 0), HorizontalAlignment = HorizontalAlignment.Center };
        var whole = new Flyout { Content = all };
        details.Click += (_, _) => whole.ShowAt(details);
        details.Show(false);
        why.IsTextTrimmedChanged += (_, _) => details.Show(why.IsTextTrimmed);
        Button again = Ui.Button("Try again", TryAgain), remove = Ui.Button("Remove", Remove);
        AutomationProperties.SetName(again, $"Try setting up “{title}” again");
        AutomationProperties.SetName(remove, $"Remove “{title}”");
        AutomationProperties.SetName(details, $"Why “{title}” wasn't set up");
        ArrowsOnly(details, remove);
        var buttons = Ui.Row(8, again, remove);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        failed = Ui.Column(12, Ui.Icon("\uE7BA", 20, "ErrorIconStyle"), Ui.Column(0, why, details), buttons);
        foreach (var part in new[] { work, failed }) { part.VerticalAlignment = VerticalAlignment.Center; part.Margin = new Thickness(16, 8, 16, 8); }

        stop = Ui.IconButton("\uE711", $"Stop setting up “{title}”…", Stop, 40);
        MenuFlyoutItem menuStop = Ui.Item("Stop setting up…", "\uE711", Stop), menuAgain = Ui.Item("Try again", "\uE72C", TryAgain), menuRemove = Ui.Item("Remove", "\uE74D", Remove);
        var menu = new MenuFlyout();
        foreach (var item in new[] { menuStop, menuAgain, menuRemove }) menu.Items.Add(item);
        menu.Opening += (_, _) => { var broken = job.State.Error is not null; menuStop.Show(!broken); menuAgain.Show(broken); menuRemove.Show(broken); };
        Menu(menu, () => Buttons(Widget).FirstOrDefault() ?? stop);
        var under = Ui.Columns("*,auto", Under(), stop);
        under.ColumnSpacing = 8;
        Widget.Children.Add(Ui.Column(8, Frame(new Border { Style = Ui.Style("PictureStyle") }, work, failed), under));
        Widget.Padding = new Thickness(8);   // as a card that is a button
        job.Changed += Changed;
        Update();
    }

    void Changed() => Ui.Post(() => { if (!closed) Update(); });

    void Update()
    {
        var state = job.State;
        work.Show(state.Error is null);
        failed.Show(state.Error is not null);
        stop.Show(state.Error is null);
        if (why.Text != (state.Error ?? "")) { why.Text = all.Text = state.Error ?? ""; Say(why); }
        if (status.Text != state.Status) { status.Text = state.Status; Say(status); }
        amount.Text = state.Amount ?? "";
        amount.Show(state.Amount is not null);
        bar.IsIndeterminate = state.Percent is null;
        if (state.Percent is { } percent) bar.Value = Math.Clamp(percent, 0, 100);
        var line = state.Error is not null ? "Setup stopped" : "Setting up" + (state.Percent is { } p ? $" · {p:0}%" : "");
        Line.Text = $"{line} · {Words.Kind(job.Os)}";
        AutomationProperties.SetName(Widget, $"{title}, {line}, {Words.Kind(job.Os)}");
    }

    /// <summary>A screen reader says a new step or an error, and not every percent.</summary>
    static void Say(TextBlock text) => (FrameworkElementAutomationPeer.FromElement(text) ?? FrameworkElementAutomationPeer.CreatePeerForElement(text))?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    async void Stop()
    {
        var dialog = Ui.Question($"Stop setting up “{title}”?", Words.HasOwnWindow(job.Os) ? "You can set it up again later." : "This deletes the unfinished download. You can set it up again later.", "Stop", risky: true, back: "Keep going");
        if (await Ui.AskAsync(Widget, dialog)) job.Cancel();
    }

    async void Remove()
    {
        try { await services.DismissSetup(job); }
        catch (Exception error) { window.ShowError(error); }
    }

    void TryAgain()
    {
        if (services.Demo is not null) job.Cancel();   // the real library puts the new try in the failed one's place
        try { services.Library.Create(services.RequestOf(job)); }
        catch (Exception error) { window.ShowError(error); }
    }

    /// <summary>Trying again makes a new job with the same name, and that needs a new card.</summary>
    public bool Shows(ISetupJob other) => ReferenceEquals(job, other);

    public override void Close() { closed = true; job.Changed -= Changed; }
}
