using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sparehost.Engine;
using Sparehost.Engine.Apple;

namespace Sparehost;

/// <summary>
/// A machine's tab: a bar with its switches and actions, and under it its screen while it runs, a ring while it starts, and a
/// page with Start while it is off. A macOS or iPhone machine has no screen here: its page says whose window it is in, and what
/// is left to do.
/// </summary>
public sealed class MachinePage : UserControl
{
    // Linux's numbers for a phone's own buttons (KEY_BACK, KEY_HOMEPAGE, KEY_APPSELECT, KEY_POWER); the phone's screen
    // takes the same ones in IScreen.Key.
    static readonly (string Name, string Icon, int Code)[] PhoneKeys = [("Back", "\uE72B", 158), ("Home", "\uE80F", 172), ("Recents", "\uE7C4", 580), ("Lock", "\uE72E", 116)];

    readonly AppServices services;
    readonly MainWindow window;
    readonly ScreenView screen = new();
    readonly Grid root, body;
    readonly Grid barPlace;
    readonly CommandBar bar;
    readonly TextBlock state = Ui.Text("", "SecondaryTextStyle", wrap: false);
    readonly InfoBar slow;
    readonly StackPanel off, starting;
    readonly ContentControl wayOut = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0), IsTabStop = false };
    readonly TextBlock offTitle = Ui.Text("", "TitleTextBlockStyle"), offText = Ui.Text("", "SecondaryTextStyle"), startingTitle = Ui.Text("", "SubtitleTextBlockStyle"), startingText = Ui.Text("", "SecondaryTextStyle");
    readonly Button start;
    readonly StackPanel? ends;
    readonly ToDoList? toDo;
    readonly Border? phoneBar;
    readonly Dictionary<string, AppBarToggleButton> switches = [];
    readonly AppBarButton fullScreen, menuStart, menuKeys, menuShot, menuShutDown, menuRestart, menuTurnOff;
    readonly AppBarToggleButton menuWindowsKeys;
    readonly DispatcherQueueTimer clock;
    IRunningMachine? running;
    LibraryEntry entry;
    string? problem;
    DateTime? stoppingSince;
    bool wantsKeyboard, closed, shown;

    public MachinePage(AppServices services, MainWindow window, LibraryEntry entry)
    {
        (this.services, this.window, this.entry) = (services, window, entry);
        var os = entry.Machine.Guest;

        // The bar. Buttons don't take the keyboard: typing goes on in the machine.
        state.VerticalAlignment = VerticalAlignment.Center;
        state.Margin = new Thickness(16, 0, 0, 0);
        bar = new CommandBar { DefaultLabelPosition = CommandBarDefaultLabelPosition.Collapsed, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Content = state, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(bar, "Virtual machine");
        foreach (var name in Words.Switches(os))
        {
            var (words, icon) = Words.Switch(name);
            var button = new AppBarToggleButton { Label = name == Switches.Clipboard ? "Clipboard" : words, Icon = new FontIcon { Glyph = icon }, AllowFocusOnInteraction = false };
            button.Click += async (_, _) => await ApplySwitch(services, window, Machine, name, button.IsChecked == true, tell: true);
            button.AccessKey = name switch { Switches.Clipboard => "C", Switches.Sound => "O", Switches.Microphone => "M", Switches.Camera => "R", _ => "" };
            bar.PrimaryCommands.Add(button);
            switches[name] = button;
        }
        if (switches.Count > 0 && HasScreen) bar.PrimaryCommands.Add(new AppBarSeparator());
        fullScreen = Command("Full screen", "\uE740", window.ToggleFullScreen);
        fullScreen.KeyboardAcceleratorTextOverride = "F11";
        fullScreen.AccessKey = "F";
        if (HasScreen) bar.PrimaryCommands.Add(fullScreen);

        menuStart = Command("Start", "\uE768", Start);
        menuKeys = new AppBarButton { Label = "Send keys", Icon = new FontIcon { Glyph = "\uE765" }, Flyout = KeysMenu() };
        menuWindowsKeys = new AppBarToggleButton { Label = "Send Windows shortcuts", IsChecked = true, Icon = new FontIcon { Glyph = "\uE7C4" } };
        menuWindowsKeys.Click += (_, _) => { screen.WindowsKeys = menuWindowsKeys.IsChecked == true; screen.TakeKeyboard(); };
        ToolTipService.SetToolTip(menuWindowsKeys, "The Windows key, Alt+Tab and Ctrl+Esc work inside it while it has the keyboard");
        menuShot = Command("Take screenshot", "\uE8B9", Screenshot);
        menuShot.KeyboardAcceleratorTextOverride = "Ctrl+Shift+S";
        menuShutDown = Command("Shut down…", "\uE71A", () => window.ShutDown(Machine.Name));
        menuRestart = Command("Restart…", "\uE72C", () => window.Restart(Machine.Name));
        menuTurnOff = Command("Turn off…", "\uE7E8", () => window.TurnOff(Machine.Name));
        bar.SecondaryCommands.Add(menuStart);
        if (HasScreen && !Machine.IsPhone) { bar.SecondaryCommands.Add(menuKeys); bar.SecondaryCommands.Add(menuWindowsKeys); }
        if (HasScreen) bar.SecondaryCommands.Add(menuShot);
        // Without a screen, only Start can stand above these, and it goes away while they are here.
        if (HasScreen) bar.SecondaryCommands.Add(new AppBarSeparator());
        bar.SecondaryCommands.Add(menuShutDown);
        bar.SecondaryCommands.Add(menuRestart);
        bar.SecondaryCommands.Add(menuTurnOff);
        bar.SecondaryCommands.Add(new AppBarSeparator());
        bar.SecondaryCommands.Add(Command("Settings", "\uE713", () => window.OpenSettings(Machine.Name)));

        slow = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false, CornerRadius = new CornerRadius(0) };
        slow.ActionButton = Ui.Button("Turn off…", () => window.TurnOff(Machine.Name));

        var offPicture = Ui.Art(os, new FontIcon { Glyph = Words.Icon(os), FontSize = 40 });
        (offPicture.Width, offPicture.Height, offPicture.HorizontalAlignment, offPicture.Margin) = (96, 96, HorizontalAlignment.Center, new Thickness(0, 0, 0, 12));
        start = Ui.Button("Start", Start, accent: true);
        start.AccessKey = "T";   // S is Settings, in the title bar
        start.MinWidth = 120;
        start.HorizontalAlignment = HorizontalAlignment.Center;
        start.Margin = new Thickness(0, 12, 0, 0);
        off = Middle(offPicture, offTitle, offText, wayOut, start);
        if (!HasScreen)
        {
            // The same page while it is on: its buttons take Start's place, and the steps stand under them.
            ends = Ui.Row(8, Ui.Button("Shut down…", () => window.ShutDown(Machine.Name)), Ui.Button("Turn off…", () => window.TurnOff(Machine.Name)));
            ends.HorizontalAlignment = HorizontalAlignment.Center;
            ends.Margin = new Thickness(0, 12, 0, 0);
            toDo = new ToDoList(FinishInstall);
            off.Children.Add(ends);
            off.Children.Add(toDo.Widget);
            off.MaxWidth = 640;
        }
        var ring = new ProgressRing { IsActive = true, Width = 40, Height = 40, Margin = new Thickness(0, 0, 0, 12) };
        AutomationProperties.SetName(ring, "Working");
        starting = Middle(ring, startingTitle, startingText);

        screen.Visibility = Visibility.Collapsed;
        if (Machine.IsAndroid) screen.Margin = new Thickness(12);
        body = new Grid();
        body.Children.Add(HasScreen ? off : new ScrollViewer { Content = Ui.Wide(off) });
        body.Children.Add(starting);
        body.Children.Add(screen);
        barPlace = new Grid();
        barPlace.Children.Add(bar);
        root = Ui.Rows("auto,auto,*,auto", barPlace, slow, body);
        if (Machine.IsAndroid)
        {
            var keys = Ui.Row(4);
            keys.HorizontalAlignment = HorizontalAlignment.Center;
            foreach (var (name, icon, code) in PhoneKeys)
            {
                var button = Ui.IconButton(icon, name, () => screen.Press(code));
                (button.Width, button.Height, button.AllowFocusOnInteraction) = (48, 40, false);
                keys.Children.Add(button);
            }
            phoneBar = new Border { Style = Ui.Style("BottomBarStyle"), Child = keys, Padding = new Thickness(0, 4, 0, 4) };
            root.Children.Add(phoneBar.At(row: 3));
        }
        Content = root;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;

        SizeChanged += (_, e) => bar.DefaultLabelPosition = e.NewSize.Width < 1008 ? CommandBarDefaultLabelPosition.Collapsed : CommandBarDefaultLabelPosition.Right;
        services.Ready.Changed += ShowState;
        screen.KeyboardChanged += taken => { if (taken) window.SayHowToLeave(); else window.KeyboardIsBack(); };
        screen.KeyboardReleased += () => bar.Focus(FocusState.Keyboard);
        screen.FirstPicture += ShowState;
        clock = Ui.Every(TimeSpan.FromSeconds(5), () => { CheckSlowStop(); return !closed; });
        Update(entry);
    }

    public Machine Machine => entry.Machine;
    /// <summary>False when the machine shows in another program's window.</summary>
    public bool HasScreen => !Words.HasOwnWindow(Machine.Guest);
    /// <summary>What F6 goes through.</summary>
    public IReadOnlyList<UIElement> Parts => [barPlace, body];

    static AppBarButton Command(string label, string glyph, Action run)
    {
        var button = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph }, AllowFocusOnInteraction = false };
        button.Click += (_, _) => run();
        return button;
    }

    static StackPanel Middle(params FrameworkElement[] parts)
    {
        var middle = Ui.Column(4, parts);
        middle.HorizontalAlignment = HorizontalAlignment.Center;
        middle.VerticalAlignment = VerticalAlignment.Center;
        middle.MaxWidth = 520;
        middle.Margin = new Thickness(24);
        foreach (var part in parts)
            if (part is TextBlock text) { text.TextAlignment = TextAlignment.Center; text.HorizontalAlignment = HorizontalAlignment.Center; }
        return middle;
    }

    /// <summary>The keys a machine may not get by itself: Windows never hands over Ctrl+Alt+Delete, and F11 is this app's.</summary>
    MenuFlyout KeysMenu()
    {
        var menu = new MenuFlyout();
        void Add(string label, params int[] codes)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => { screen.Press(codes); screen.TakeKeyboard(); };
            menu.Items.Add(item);
        }
        Add("Ctrl+Alt+Delete", 29, 56, 111);
        Add(Machine.IsWindows ? "Windows key" : "Super", 125);
        Add(Machine.IsWindows ? "Windows+L" : "Super+L", 125, 38);
        Add("Alt+Tab", 56, 15);
        if (Machine.IsWindows) Add("Ctrl+Shift+Esc", 29, 42, 1);
        Add("F11", 87);
        return menu;
    }

    // MARK: Bars

    /// <summary>In full screen the bars are away, or lie over the picture while the pointer is at the top edge.</summary>
    /// <param name="over">How far down the window's own tabs reach while they lie over the page.</param>
    public void ShowBars(bool there, bool overPicture, double over, bool full)
    {
        barPlace.Show(there);
        barPlace.Style = overPicture ? Ui.Style("SolidSurfaceStyle") : null;
        barPlace.Margin = new Thickness(0, overPicture ? over : 0, 0, 0);
        Canvas.SetZIndex(barPlace, overPicture ? 1 : 0);
        Grid.SetRow(body, overPicture ? 0 : 2);
        Grid.SetRowSpan(body, overPicture ? 3 : 1);
        barPlace.VerticalAlignment = overPicture ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        phonesBarsAway = full && (!there || overPicture);
        fullScreen.Label = full ? "Leave full screen" : "Full screen";
        ((FontIcon)fullScreen.Icon).Glyph = full ? "\uE73F" : "\uE740";
        ShowPhoneBar();
    }

    bool phonesBarsAway;
    void ShowPhoneBar() => phoneBar?.Show(!phonesBarsAway && screen.Visibility == Visibility.Visible);

    // MARK: State

    /// <summary>Its tab came to the front, or went behind another.</summary>
    public void InFront(bool front)
    {
        shown = front;
        screen.Visible = front && screen.Visibility == Visibility.Visible;
    }

    public bool WindowActive { set => screen.WindowActive = value; }
    /// <summary>Windows took the screen for itself: whatever was held down in the machine is let go.</summary>
    public void KeysLost() => screen.KeysLost();

    public void Update(LibraryEntry now)
    {
        var was = entry.State;
        entry = now;
        if (now.State == EntryState.Starting) problem = null;
        if (now.State != EntryState.Stopping) { stoppingSince = null; slow.IsOpen = false; } else stoppingSince ??= DateTime.UtcNow;
        var next = now.State == EntryState.RunningElsewhere ? null : services.Library.Running(Machine.Name);
        if (!ReferenceEquals(next, running))
        {
            if (running is not null) running.Changed -= RunningChanged;
            running = next;
            if (running is not null) running.Changed += RunningChanged;
        }
        if (was != EntryState.Starting && now.State == EntryState.Starting) wantsKeyboard = true;
        foreach (var (name, button) in switches) button.IsChecked = services.Switches.IsOn(Machine, name);
        ShowState();
    }

    void RunningChanged() => Ui.Post(ShowState);

    void ShowState()
    {
        if (closed) return;
        screen.Show(running?.Screen, Words.Title(Machine));
        var picture = running?.Screen is not null && entry.State is (EntryState.Running or EntryState.Stopping);
        var canStart = entry.State == EntryState.Stopped && Machine.Installed;
        menuStart.Show(canStart);
        menuShutDown.Show(entry.State is EntryState.Running or EntryState.RunningElsewhere);
        menuRestart.Show(entry.State == EntryState.Running);
        menuTurnOff.Show(entry.State is EntryState.Running or EntryState.Starting or EntryState.Stopping);
        foreach (var command in new UIElement[] { menuShot, menuKeys, menuWindowsKeys }) command.Show(picture);

        // What kept it from starting is here now: it can start, and the old reason would be wrong.
        if (missing is not null && services.Ready.Trouble.All(finding => finding.Id != missing)) problem = missing = null;
        state.Text = $"{Words.State(entry)} · {Words.Version(Machine)}";
        offTitle.Text = problem is null ? Words.Title(Machine) : $"“{Words.Title(Machine)}” didn't start";
        start.Show(canStart);
        start.Content = problem is null ? "Start" : "Try again";
        ShowWayOut();
        offText.Text = problem ?? (entry.State == EntryState.RunningElsewhere ? "It was started from the command line. Shut it down to start it here."
            : canStart ? $"{(Words.Version(Machine) == Words.Title(Machine) ? "" : Words.Version(Machine) + "\n")}{Machine.Cpu} cores, {Machine.MemoryGiB} GB memory{(Machine.Guest == GuestOS.IOS ? "" : $", {Machine.DiskGiB} GB storage")}" : Words.State(entry));
        startingTitle.Text = entry.State == EntryState.Stopping ? $"Shutting down “{Words.Title(Machine)}”" : $"Starting “{Words.Title(Machine)}”";
        startingText.Text = entry.State == EntryState.Stopping ? "" : !HasScreen ? $"It opens in {Words.Tool(Machine.Guest)}'s own window" : Machine.IsPhone ? "The phone's screen appears here" : "Its screen appears here";

        var away = !HasScreen && entry.State == EntryState.Running;   // on, in the tool's own window
        if (!HasScreen)
        {
            if (away) offText.Text = $"{Words.State(entry)}\n{AppleWords.OwnWindow(Words.Tool(Machine.Guest))}";
            offText.Text += "\n" + AppleWords.Experimental;
            startingText.Text = $"{startingText.Text}\n{AppleWords.Experimental}".TrimStart('\n');
            ends!.Show(away);
            toDo!.Show(services.Apple.ToDo(Machine, running), services.Apple.InstallPending(Machine));
        }

        var busy = !picture && !away && entry.State is (EntryState.Starting or EntryState.Running or EntryState.Stopping);
        screen.Show(picture);
        starting.Show(busy);
        off.Show(!picture && !busy);
        screen.Visible = shown && picture;
        ShowPhoneBar();
        if (picture && wantsKeyboard && shown) { wantsKeyboard = false; Ui.PostLast(TakeKeyboard); }
    }

    /// <summary>The tool takes the installer out, and this can't be put back from here: so it asks first.</summary>
    async void FinishInstall()
    {
        var tool = Words.Tool(Machine.Guest);
        var ask = Ui.Question("Is macOS installed?", $"{tool} then takes Apple's installer out of “{Words.Title(Machine)}”. Do this only after you have seen the macOS desktop.", "macOS is installed", risky: true);
        toDo!.Busy = true;   // from here on: a second click would ask again
        try
        {
            if (!await Ui.AskAsync(root, ask)) return;
            window.Tell(InfoBarSeverity.Success, "macOS is installed", $"{tool} says: {await services.Apple.FinishInstallAsync(Machine.Name)}");
        }
        catch (Exception error) { window.ShowError(error); }
        finally { toDo.Busy = false; ShowState(); }
    }

    /// <summary>The finding whose button is offered here.</summary>
    string? missing;

    /// <summary>It didn't start because something is missing on this computer: the button that puts it right comes first, and trying again second.</summary>
    void ShowWayOut()
    {
        // An iPhone's tool needs none of these, and macOS's brings its own QEMU: a button for those would put nothing right.
        var trouble = services.Ready.Trouble.Where(finding => HasScreen || Machine.Guest == GuestOS.MacOS && finding.Id is not ("qemu" or "android")).ToList();
        var finding = problem is null ? null : trouble.Find(finding => finding.Fix is not null) ?? trouble.Find(finding => HomePage.Help(finding) is not null);
        if (finding?.Fix is not null) missing = finding.Id;
        wayOut.Show(finding is not null);
        start.Style = Ui.Style(finding?.Fix is null ? "AccentButtonStyle" : "DefaultButtonStyle");
        wayOut.Content = finding is null ? null : finding.Fix is null ? HomePage.Help(finding) : HomePage.FixButton(services, window, finding, accent: true);
    }

    /// <summary>The keyboard goes to the screen, or to Start when it is off.</summary>
    public void TakeKeyboard()
    {
        if (closed) return;
        if (screen.Visibility == Visibility.Visible) screen.TakeKeyboard();
        else if (start.Visibility == Visibility.Visible) start.Focus(FocusState.Programmatic);
        else Ui.FocusFirstIn(bar, FocusState.Programmatic);   // the bar itself can't have it
    }

    void Start()
    {
        problem = missing = null;
        if (start.HasKeyboard()) Ui.FocusFirstIn(bar, FocusState.Programmatic);   // the button goes now, and the keyboard would jump to the tabs
        window.Start(Machine.Name);
    }

    public void Failed(Exception error)
    {
        problem = Ui.Say(error);
        ShowState();
        if (shown) Ui.PostLast(TakeKeyboard);
        _ = services.Ready.CheckAsync();   // what is missing may have gone missing since the last look
    }

    /// <summary>
    /// Asked to shut down a minute ago and still on: it may be finishing an update or asking something. The notice says so and
    /// stays until it has stopped; it never interrupts.
    /// </summary>
    void CheckSlowStop()
    {
        if (closed || slow.IsOpen || stoppingSince is not { } since || DateTime.UtcNow - since < TimeSpan.FromMinutes(1)) return;
        slow.Title = "It hasn't shut down.";
        slow.Message = Machine.IsWindows
            ? "Windows may be finishing an update, or asking something. Turning it off loses anything unsaved."
            : "It may be asking something. Turning it off loses anything unsaved.";
        slow.IsOpen = true;
    }

    public void Close()
    {
        closed = true;
        clock.Stop();
        if (running is not null) running.Changed -= RunningChanged;
        services.Ready.Changed -= ShowState;
        screen.Close();
    }

    // MARK: Switches

    /// <summary>Changes a switch. From the toolbar it says so when it can't work at once; Settings has that written under the switch.</summary>
    public static async Task ApplySwitch(AppServices services, MainWindow window, Machine machine, string name, bool on, bool tell = false)
    {
        var words = Words.Switch(name).Title;
        try { if (await services.SetSwitch(machine, name, on) is { } note && tell) window.Tell(InfoBarSeverity.Informational, $"{words} is {(on ? "on" : "off")}", note, about: machine.Name); }
        catch (Exception error) { window.ShowError(error, words); services.Library.Refresh(); }
    }

    // MARK: Screenshot

    public async void Screenshot()
    {
        if (running?.Screen is not { } from) return;
        try
        {
            var png = await ScreenView.PictureAsync(from);
            // Beside Windows' own; a test keeps its pictures in its own folder.
            var pictures = services.Store.IsDefault ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) : services.Store.Root;
            var folder = Path.Combine(pictures, "Screenshots");
            var title = string.Concat(Words.Title(Machine).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));
            var path = Path.Combine(folder, $"{title} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
            await Task.Run(() => { Directory.CreateDirectory(folder); File.WriteAllBytes(path, png); });
            window.ScreenshotSaved(path);
        }
        catch (Exception error) { window.ShowError(error); }
    }
}

/// <summary>What the person has to do inside macOS, line by line, and the button for when Apple's installer is done.</summary>
sealed class ToDoList
{
    readonly StackPanel lines = new() { Spacing = 4 };
    readonly Button done;
    IReadOnlyList<string> shown = [];

    public ToDoList(Action finished)
    {
        done = Ui.Button("macOS is installed", finished);
        var title = Ui.Text("To do in macOS", "BodyStrongTextBlockStyle");
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        title.VerticalAlignment = VerticalAlignment.Center;
        Widget = Ui.Column(8, Ui.Columns("*,auto", title, done), lines);
        Widget.Margin = new Thickness(0, 24, 0, 0);
        Widget.Show(false);
    }

    public StackPanel Widget { get; }
    public bool Busy { set => done.IsEnabled = !value; }

    public void Show(IReadOnlyList<string> now, bool pending)
    {
        done.Show(pending);
        Widget.Show(now.Count > 0);
        if (shown.SequenceEqual(now)) return;
        shown = now;
        lines.Children.Clear();
        foreach (var line in now)
        {
            var text = Ui.Text(line);
            text.IsTextSelectionEnabled = true;   // some of them are commands
            var card = new Grid { Style = Ui.Style("SettingCardStyle"), MinHeight = 0 };
            card.Children.Add(text);
            lines.Children.Add(card);
        }
    }
}
