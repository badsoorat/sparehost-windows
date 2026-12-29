using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sparehost.Engine;
using Windows.System;

namespace Sparehost;

/// <summary>
/// The one window: Windows' own title bar with the tabs in it, as in Edge or Terminal. Home is the first tab and can't be
/// closed; each open machine, New virtual machine and Settings are tabs after it.
/// </summary>
public sealed class MainWindow : Window
{
    sealed record Tab(string Key, TabViewItem Item, FrameworkElement Page)
    {
        public MachinePage? Machine => Page as MachinePage;
    }
    const string HomeKey = "#home", NewKey = "#new", SettingsKey = "#settings", NewTitle = "New virtual machine";

    readonly AppServices services;
    readonly TabView strip = new();
    readonly Border drag = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), MinWidth = 80 };   // the window is dragged by it
    readonly Grid footer, top, pages = new(), root;
    readonly StackPanel messages = new();
    readonly Button settings;
    readonly List<Tab> tabs = [];
    readonly HomePage home;
    readonly WinSession session;
    readonly nint handle;
    /// <summary>Tabs that go when their machine has stopped.</summary>
    readonly HashSet<string> closing = [];
    HashSet<string> settingUp = [];
    bool saidHowToLeave, refreshing, active = true, barsPeek;
    /// <summary>Closing the window: a question about it is open; the machines were asked to shut down; they are off.</summary>
    bool asking, leaving, quitting;
    /// <summary>Windows itself is ending the session and waits for the machines.</summary>
    bool sessionEnds;
    ContentDialog? waiting;

    public MainWindow(AppServices services)
    {
        this.services = services;
        handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Title = "Sparehost";
        // Task View and Alt+Tab ask the window for its icon, not the program.
        if (ExtractIcon(0, Environment.ProcessPath!, 0) is > 1 and var icon) AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(icon));
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };   // the kind made for tabs in a title bar
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        if (AppWindow.Presenter is OverlappedPresenter usual) (usual.PreferredMinimumWidth, usual.PreferredMinimumHeight) = (500, 400);

        home = new HomePage(services, this);
        strip.IsAddTabButtonVisible = true;
        strip.TabWidthMode = TabViewWidthMode.Equal;
        strip.CanReorderTabs = strip.CanDragTabs = true;
        strip.TabDragStarting += (_, e) => e.Cancel = e.Tab == tabs[0].Item;   // Home stays first
        strip.TabDragCompleted += (_, _) => TabsMoved();
        strip.AddTabButtonClick += (_, _) => New(null);
        strip.TabCloseRequested += (_, e) => { if (tabs.FirstOrDefault(tab => tab.Item == e.Tab) is { } tab) CloseTab(tab); };
        strip.SelectionChanged += (_, _) => ShowFront();

        settings = Ui.IconButton("\uE713", "Settings", () => OpenSettings(null));
        Ui.Name(settings, "Settings", "Ctrl+Comma");
        settings.AccessKey = "S";
        settings.Width = 40;
        settings.VerticalAlignment = VerticalAlignment.Center;
        settings.Margin = new Thickness(0, 8, 0, 0);   // in line with the tabs, which stand on the strip's lower edge
        // Right of the tabs: Settings, then an empty strip the window can be dragged by.
        footer = Ui.Columns("auto,*", settings, drag);
        strip.TabStripFooter = footer;
        top = new Grid();
        top.Children.Add(strip);

        pages.Style = Ui.Style("PageSurfaceStyle");
        // Messages have a row of their own: they push the page down and never lie on it.
        root = Ui.Rows("auto,auto,*", top, messages, pages);
        AutomationProperties.SetName(strip, "Tabs");
        AutomationProperties.SetLandmarkType(strip, Microsoft.UI.Xaml.Automation.Peers.AutomationLandmarkType.Navigation);
        AutomationProperties.SetLandmarkType(pages, Microsoft.UI.Xaml.Automation.Peers.AutomationLandmarkType.Main);
        Content = root;
        SetTitleBar(drag);
        Add(HomeKey, "Home", new SymbolIconSource { Symbol = Symbol.Home }, home, closable: false);
        strip.SelectedIndex = 0;

        strip.Loaded += (_, _) => NameAddButton();
        root.SizeChanged += (_, e) => FitTabs(e.NewSize.Width);
        root.Loaded += (_, _) => { KeepClearOfCaptionButtons(); FollowTheme(); home.FocusFirst(); if (services.Demo?.Show is { } place) Ui.After(TimeSpan.FromMilliseconds(400), () => Go(place)); };
        root.ActualThemeChanged += (_, _) => FollowTheme();
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(EdgeMoved), handledEventsToo: true);
        AppWindow.Changed += (_, args) => { KeepClearOfCaptionButtons(); if (args.DidPresenterChange) UpdateBars(); };
        Activated += (_, args) =>
        {
            active = args.WindowActivationState != WindowActivationState.Deactivated;
            ShowActive();
            foreach (var tab in tabs) if (tab.Machine is { } page) page.WindowActive = active;
            // The person may have just put right what was missing.
            if (active) _ = services.Ready.CheckAsync();
        };
        AddShortcuts();
        RestoreSize();

        session = new WinSession(handle, SessionMayEnd, SessionEnded, () => { foreach (var tab in tabs) tab.Machine?.KeysLost(); });
        AppWindow.Closing += (_, args) => { if (!MayClose()) args.Cancel = true; };
        Closed += (_, _) => { foreach (var tab in tabs) { tab.Machine?.Close(); (tab.Page as SettingsPage)?.Close(); } session.Dispose(); Ui.End(); };
        services.Library.Changed += RefreshSoon;
        Refresh();
    }

    // MARK: Window

    void KeepClearOfCaptionButtons()
    {
        if (root.XamlRoot is not { } place) return;
        footer.Margin = new Thickness(0, 0, IsFullScreen ? 0 : AppWindow.TitleBar.RightInset / place.RasterizationScale, 0);
    }

    void FollowTheme()
    {
        AppWindow.TitleBar.PreferredTheme = root.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = Contrast ? null : Windows.UI.Color.FromArgb(255, 140, 140, 140);
        ShowActive();
    }

    Microsoft.UI.System.ThemeSettings? theme;
    bool Contrast => (theme ??= Microsoft.UI.System.ThemeSettings.CreateForWindowId(AppWindow.Id)).HighContrast;

    /// <summary>Another window is in front: what stands in the title bar goes pale, as in Windows' own apps. A contrast theme keeps its colours.</summary>
    void ShowActive()
    {
        var there = active || Contrast ? 1 : 0.5;
        settings.Opacity = there;
        if (AddButton is { } add) add.Opacity = there;
        foreach (var tab in tabs)
            foreach (var part in new[] { "IconBox", "ContentPresenter", "CloseButton" })
                if (Ui.Find<FrameworkElement>(tab.Item, element => element.Name == part) is { } one) one.Opacity = there;
    }

    Button? AddButton => Ui.Find<Button>(strip, button => button.Name == "AddButton");

    void NameAddButton() { if (AddButton is { } add) Ui.Name(add, "New virtual machine", "Ctrl+T"); }

    /// <summary>In a narrow window the tabs behind are only icons, and the one in front keeps its name and stays in sight.</summary>
    void FitTabs(double width)
    {
        var mode = width < 720 ? TabViewWidthMode.Compact : TabViewWidthMode.Equal;
        if (strip.TabWidthMode != mode) strip.TabWidthMode = mode;
        drag.MinWidth = width < 1008 ? 80 : 188;
        // The longest name of a tab: beside Home's icon there is no room for it.
        if (tabs.FirstOrDefault(tab => tab.Key == NewKey) is { } made) made.Item.Header = width < 720 ? "New" : NewTitle;
        Ui.PostLast(() => Front.Item.StartBringIntoView());
    }

    double Scale => GetDpiForWindow(handle) / 96.0;
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(nint window);
    [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "ExtractIconW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern nint ExtractIcon(nint instance, string file, uint index);

    /// <summary>The size it had last time, or a usual one, never larger than the screen.</summary>
    void RestoreSize()
    {
        double width = 1280, height = 800;
        var full = false;
        if (services.Demo?.Size is { } given) (width, height) = given;
        else if (services.Settings.Remembered("window")?.Split(' ') is [var w, var h, var state] && double.TryParse(w, CultureInfo.InvariantCulture, out var keptWidth) && double.TryParse(h, CultureInfo.InvariantCulture, out var keptHeight) && keptWidth >= 500 && keptHeight >= 400)
            (width, height, full) = (keptWidth, keptHeight, state == "maximized");
        var room = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var size = new Windows.Graphics.SizeInt32((int)Math.Min(width * Scale, room.Width), (int)Math.Min(height * Scale, room.Height));
        AppWindow.MoveAndResize(new(room.X + (room.Width - size.Width) / 2, room.Y + (room.Height - size.Height) / 2, size.Width, size.Height));
        if (full && AppWindow.Presenter is OverlappedPresenter usual) usual.Maximize();
    }

    void RememberSize()
    {
        if (services.Demo is not null || AppWindow.Presenter is not OverlappedPresenter usual || usual.State == OverlappedPresenterState.Minimized) return;
        var maximized = usual.State == OverlappedPresenterState.Maximized;
        // Maximized, the size to go back to isn't known here: the one from before stays.
        var before = services.Settings.Remembered("window")?.Split(' ');
        var (width, height) = maximized && before is [var w, var h, _] ? (w, h)
            : ((AppWindow.Size.Width / Scale).ToString("0", CultureInfo.InvariantCulture), (AppWindow.Size.Height / Scale).ToString("0", CultureInfo.InvariantCulture));
        try { services.Settings.Remember("window", $"{width} {height} {(maximized ? "maximized" : "normal")}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Failure) { }   // only a window's size
    }

    public void ComeForward()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } usual) usual.Restore();
        Activate();
        WinSession.ComeForward(handle);
    }

    // MARK: Messages

    /// <summary>Something failed. It says so above the page until the person closes it.</summary>
    public void ShowError(Exception error, string? title = null) => Tell(InfoBarSeverity.Error, title, Ui.Say(error));

    /// <summary>A line above the page, for as long as it is true or until the person closes it. The same one isn't said twice.</summary>
    /// <param name="about">The machine it is about: it goes with that machine's next stop (Refresh).</param>
    public void Tell(InfoBarSeverity severity, string? title, string text, string? about = null, string? act = null, Action? run = null)
    {
        foreach (var old in messages.Children.OfType<InfoBar>().Where(old => old.Title == (title ?? "") && old.Message == text).ToList()) messages.Children.Remove(old);
        while (messages.Children.Count > 2) messages.Children.RemoveAt(0);
        var bar = new InfoBar { Severity = severity, Title = title ?? "", Message = text, IsOpen = true, Tag = about, CornerRadius = new CornerRadius(0) };
        if (act is not null) bar.ActionButton = Ui.Button(act, () => { messages.Children.Remove(bar); run?.Invoke(); });
        bar.Closed += (_, _) => { messages.Children.Remove(bar); FocusPage(); };
        messages.Children.Add(bar);
    }

    TeachingTip? tip;

    /// <summary>A hint or a small "done" at the lower edge. It takes no place on the page, and goes with a click or when it isn't true any more.</summary>
    void Hint(string title, string text, bool light, string? act = null, Action? run = null)
    {
        CloseHint();
        var mine = tip = new TeachingTip { Title = title, Subtitle = text, PreferredPlacement = TeachingTipPlacementMode.Bottom, IsLightDismissEnabled = light,
            PlacementMargin = new Thickness(12, 12, 12, Front.Machine?.Machine.IsAndroid == true ? 60 : 12) };   // a phone's own buttons stand there
        if (act is not null)
        {
            mine.ActionButtonContent = act;
            mine.ActionButtonClick += (_, _) => { mine.IsOpen = false; run?.Invoke(); };
        }
        mine.Closed += (_, e) =>
        {
            root.Children.Remove(mine);
            if (tip == mine) tip = null;
            if (e.Reason != TeachingTipCloseReason.Programmatic) FocusPage();   // the person closed it, and goes on where they were
        };
        root.Children.Add(mine);
        mine.IsOpen = true;
    }

    void CloseHint() { if (tip is { } old) old.IsOpen = false; }

    // MARK: Tabs

    Tab Front => tabs.FirstOrDefault(tab => tab.Item.Equals(strip.SelectedItem)) ?? tabs[0];

    Tab Add(string key, string title, IconSource icon, FrameworkElement page, bool closable = true)
    {
        // The page stands in `pages`. The empty content is for the strip: it knows a dragged tab by its content.
        var tab = new Tab(key, new TabViewItem { Header = title, IconSource = icon, IsClosable = closable, Content = new Grid() }, page);
        page.Visibility = Visibility.Collapsed;
        pages.Children.Add(page);
        tabs.Add(tab);
        if (closable)
        {
            var menu = new MenuFlyout();
            var close = Ui.Item("Close", "\uE711", () => CloseTab(tab));
            close.KeyboardAcceleratorTextOverride = "Ctrl+W";
            menu.Items.Add(close);
            tab.Item.ContextFlyout = menu;
        }
        strip.TabItems.Add(tab.Item);
        tab.Item.Loaded += (_, _) => ShowActive();
        return tab;
    }

    /// <summary>The person dragged a tab along the strip.</summary>
    void TabsMoved()
    {
        var front = Front.Item;
        if (strip.TabItems.IndexOf(tabs[0].Item) != 0)
        {
            strip.TabItems.Remove(tabs[0].Item);
            strip.TabItems.Insert(0, tabs[0].Item);
            // The strip counts the widths while Home is out and leaves them small: count again.
            var mode = strip.TabWidthMode;
            strip.TabWidthMode = TabViewWidthMode.SizeToContent;
            Ui.PostLast(() => strip.TabWidthMode = mode);
        }
        var order = strip.TabItems.ToList();
        tabs.Sort((a, b) => order.IndexOf(a.Item).CompareTo(order.IndexOf(b.Item)));
        strip.SelectedItem = front;
    }

    void Remove(Tab tab)
    {
        if (!tabs.Contains(tab)) return;
        var at = tabs.IndexOf(tab);
        var wasFront = Front == tab;
        tabs.Remove(tab);
        closing.Remove(tab.Key);
        tab.Machine?.Close();
        (tab.Page as SettingsPage)?.Close();
        (tab.Page as NewMachinePage)?.Close();
        // Home rather than a neighbour when the neighbour would be a surprise: the tab before it, as everywhere on Windows.
        if (wasFront) strip.SelectedItem = tabs[Math.Min(at, tabs.Count - 1)].Item;
        strip.TabItems.Remove(tab.Item);
        pages.Children.Remove(tab.Page);
        if (IsFullScreen && Front.Machine is not { HasScreen: true }) ToggleFullScreen();
    }

    /// <summary>The page of the tab in front, and the keyboard to it.</summary>
    void ShowFront()
    {
        if (tabs.Count == 0) return;
        var front = Front;
        foreach (var tab in tabs) { tab.Page.Show(tab == front); tab.Machine?.InFront(tab == front); }
        Title = front.Machine is { } page ? $"{Words.Title(page.Machine)} – Sparehost" : "Sparehost";
        if (IsFullScreen && front.Machine is not { HasScreen: true }) ToggleFullScreen();
        home.InFront(front.Key == HomeKey);
        Ui.PostLast(() => { if (Front != front) return; front.Item.StartBringIntoView(); FocusPage(); });
    }

    /// <summary>The keyboard goes to what the tab in front is for.</summary>
    void FocusPage()
    {
        if (messages.HasKeyboard()) return;   // the person is reading a message
        switch (Front.Page)
        {
            case MachinePage machine: machine.TakeKeyboard(); break;
            case NewMachinePage page: page.TakeKeyboard(); break;
            case SettingsPage page: page.TakeKeyboard(); break;
            default: home.FocusFirst(); break;
        }
    }

    /// <summary>F6 goes round the parts of the window: the tabs, a message, the page's own bar or list, and the page.</summary>
    void NextPart(int step)
    {
        List<(UIElement Place, Func<bool> Take)> parts = [(strip, () => Front.Item.Focus(FocusState.Keyboard))];
        if (messages.Children.Count > 0) parts.Add((messages, () => Ui.FocusFirstIn(messages)));
        foreach (var place in Front.Page switch { MachinePage page => page.Parts, NewMachinePage page => page.Parts, SettingsPage page => page.Parts, _ => (IReadOnlyList<UIElement>)[home] })
            parts.Add((place, () => place == home ? home.FocusCard() : Ui.FocusFirstIn(place)));
        var at = parts.FindIndex(part => part.Place.HasKeyboard());
        for (var i = 1; i <= parts.Count; i++)
            if (parts[((at < 0 ? 0 : at) + step * i + parts.Count * i) % parts.Count].Take()) return;
    }

    void CloseTab(Tab tab)
    {
        if (tab.Key == HomeKey) return;
        if (tab.Machine is null) { Remove(tab); return; }
        var name = tab.Key;
        var state = Entry(name)?.State;
        if (state is EntryState.Running or EntryState.Starting && services.Library.Running(name) is not null)
        {
            // Closing a tab shuts its machine down, as on the Mac. The tab goes when the machine has stopped.
            ShutDown(name, thenClose: true);
            return;
        }
        if (state == EntryState.Stopping) { closing.Add(name); return; }
        Remove(tab);
    }

    public void New(GuestOS? system)
    {
        var there = tabs.FirstOrDefault(tab => tab.Key == NewKey);
        if (there is null)
        {
            var page = new NewMachinePage(services, this, system);
            there = Add(NewKey, root.ActualWidth < 720 ? "New" : NewTitle, new SymbolIconSource { Symbol = Symbol.Add }, page);
            Ui.Name(there.Item, NewTitle);
            page.Done += () => { if (tabs.FirstOrDefault(tab => tab.Page == page) is { } tab) Remove(tab); };
        }
        else if (system is { } wanted) ((NewMachinePage)there.Page).Pick(wanted);
        strip.SelectedItem = there.Item;
    }

    /// <param name="machine">Opens this machine's settings; null opens Sparehost's own.</param>
    public void OpenSettings(string? machine)
    {
        if (IsFullScreen) ToggleFullScreen();
        var there = tabs.FirstOrDefault(tab => tab.Key == SettingsKey)
            ?? Add(SettingsKey, "Settings", new SymbolIconSource { Symbol = Symbol.Setting }, new SettingsPage(services, this));
        ((SettingsPage)there.Page).Go(machine);
        strip.SelectedItem = there.Item;
    }

    public void GoHome() => strip.SelectedItem = tabs[0].Item;

    // MARK: Machines

    public LibraryEntry? Entry(string name) => services.Library.Entries.FirstOrDefault(e => e.Machine.Name == name);

    /// <summary>Shows a machine's tab, making it if it has none.</summary>
    public void Open(string name, bool toFront = true)
    {
        if (Entry(name) is not { } entry) return;
        var tab = tabs.FirstOrDefault(tab => tab.Key == name);
        if (tab is null)
        {
            tab = Add(name, Words.Title(entry.Machine), new ImageIconSource { ImageSource = Ui.Square(entry.Machine.Guest) }, new MachinePage(services, this, entry) { WindowActive = active });
            UpdateTab(tab, entry);
            UpdateBars();
        }
        if (toFront) strip.SelectedItem = tab.Item;
    }

    /// <summary>Said once: while a machine's screen has the keyboard every key goes to it.</summary>
    public void SayHowToLeave()
    {
        if (saidHowToLeave) return;
        saidHowToLeave = true;
        Hint("The keyboard is in the virtual machine", "Press Ctrl+Alt to take it back.", light: false);
    }

    /// <summary>The keyboard left the machine: the hint has done its work.</summary>
    public void KeyboardIsBack() => CloseHint();

    public async void Start(string name, bool toFront = true)
    {
        Open(name, toFront);
        try { await services.Library.StartAsync(name); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (tabs.FirstOrDefault(tab => tab.Key == name)?.Machine is { } page) page.Failed(error); else ShowError(error); }
    }

    static string AskedToShutDown(GuestOS os) => os switch
    {
        GuestOS.MacOS => $"{Words.Tool(os)} asks macOS to shut down, and turns it off if that takes more than 90 seconds. If macOS asks anything first, you'll see it in {Words.Tool(os)}'s own window.",
        GuestOS.IOS => $"It shuts down by itself, as from its own menu. {Words.Tool(os)}'s own window closes then.",
        _ => "It shuts down by itself, as from its own menu. If it asks anything first, you'll see it in its tab.",
    };

    /// <summary>Asks, unless the person said not to, then shuts it down. Its tab stays unless it is being closed.</summary>
    public async void ShutDown(string name, bool thenClose = false)
    {
        if (Entry(name) is not { } entry) return;
        if (services.Settings.AskBeforeClosingTab && !await ConfirmShutDown($"Shut down “{Words.Title(entry.Machine)}”?", AskedToShutDown(entry.Machine.Guest), "Shut down")) return;
        if (thenClose) closing.Add(name);
        if (!await StopOrOffer(name, entry)) closing.Remove(name);
    }

    /// <summary>Shuts it down and starts it again when it is off. When it can't be shut down, it isn't started again either, not even after a turning off.</summary>
    public async void Restart(string name)
    {
        if (Entry(name) is not { } entry) return;
        if (services.Settings.AskBeforeClosingTab && !await ConfirmShutDown($"Restart “{Words.Title(entry.Machine)}”?", entry.Machine.Guest == GuestOS.MacOS ? AskedToShutDown(GuestOS.MacOS) + " Then it starts again." : "It shuts down by itself, as from its own menu, and then starts again.", "Restart")) return;
        if (await StopOrOffer(name, entry, turnedOffCounts: false) && !leaving) Start(name);
    }

    /// <summary>True when it is off. A machine that can't be asked can be turned off, if the person wants that.</summary>
    async Task<bool> StopOrOffer(string name, LibraryEntry entry, bool turnedOffCounts = true)
    {
        try { await services.Library.StopAsync(name); return true; }
        catch (Exception error)
        {
            var dialog = Ui.Question($"“{Words.Title(entry.Machine)}” can't be asked to shut down now", $"It may still be starting. Turning it off loses anything unsaved inside it.\n({Ui.Say(error)})", "Turn off", risky: true);
            return await Ui.AskAsync(root, dialog) && await TurnOffNow(name) && turnedOffCounts;
        }
    }

    async Task<bool> ConfirmShutDown(string heading, string body, string act)
    {
        var never = new CheckBox { Content = "Don't ask again" };
        if (!await Ui.AskAsync(root, Ui.Question(heading, body, act, risky: true, more: never))) return false;
        if (never.IsChecked == true) services.Settings.AskBeforeClosingTab = false;
        return true;
    }

    public async void TurnOff(string name)
    {
        if (Entry(name) is not { } entry) return;
        var dialog = Ui.Question($"Turn off “{Words.Title(entry.Machine)}”?", "Like holding the power button: anything unsaved inside it is lost.", "Turn off", risky: true);
        if (await Ui.AskAsync(root, dialog)) await TurnOffNow(name);
    }

    async Task<bool> TurnOffNow(string name)
    {
        try { await services.Library.StopAsync(name, force: true); return true; }
        catch (Exception error) { ShowError(error); return false; }
    }

    public async void Rename(string name)
    {
        if (Entry(name) is not { } entry) return;
        var usual = Words.Unnamed(entry.Machine);
        var box = new TextBox { Text = entry.Machine.DisplayName ?? "", PlaceholderText = usual, MaxLength = 40 };
        AutomationProperties.SetName(box, "Name");
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        var dialog = Ui.Question($"Rename “{Words.Title(entry.Machine)}”", $"The name its tab shows. Leave it empty to show its system (“{usual}”).", "Rename", more: box);
        if (await Ui.AskAsync(root, dialog)) SetName(name, box.Text);
    }

    /// <summary>False when it couldn't be saved; the window says why.</summary>
    public bool SetName(string name, string wanted)
    {
        try { services.Library.Rename(name, string.IsNullOrWhiteSpace(wanted) ? null : wanted.Trim()); return true; }
        catch (Exception error) { ShowError(error); return false; }
    }

    public async void Delete(string name)
    {
        if (Entry(name) is not { } entry) return;
        var called = Words.Title(entry.Machine);
        var dialog = Ui.Question($"Delete “{called}”?", entry.Machine.Guest == GuestOS.IOS && !services.Apple.IsInside(entry.Machine)
            ? $"This takes it out of Sparehost. The phone itself stays in {Words.Tool(GuestOS.IOS)}, and you can link it again."
            : "This deletes its disk: files, apps and settings. You can't undo this.", "Delete", risky: true);
        if (!await Ui.AskAsync(root, dialog)) return;
        try { await services.Library.DeleteAsync(name); }
        catch (Exception error) { ShowError(error); }
    }

    void UpdateTab(Tab tab, LibraryEntry entry)
    {
        tab.Machine!.Update(entry);
        tab.Item.Header = Words.Title(entry.Machine);
        ToolTipService.SetToolTip(tab.Item, $"{Words.Title(entry.Machine)}, {Words.State(entry)}");
    }

    /// <summary>Many changes at once are drawn once. Called on any thread.</summary>
    void RefreshSoon() => Ui.Post(() =>
    {
        if (refreshing) return;
        refreshing = true;
        Ui.PostLast(() => { refreshing = false; if (!quitting) Refresh(); });
    });

    void Refresh()
    {
        var entries = services.Library.Entries;
        var setups = services.Library.Setups;
        home.Update(entries, setups);
        foreach (var tab in tabs.Where(tab => tab.Machine is not null).ToList())
        {
            var entry = entries.FirstOrDefault(e => e.Machine.Name == tab.Key);
            if (entry is null || (closing.Contains(tab.Key) && entry.State == EntryState.Stopped)) Remove(tab);
            else UpdateTab(tab, entry);
        }
        var now = setups.Select(s => s.Name).ToHashSet();
        foreach (var name in settingUp.Except(now))
            if (entries.FirstOrDefault(e => e.Machine.Name == name) is { Machine.Installed: true } made) MadeReady(made.Machine);
        settingUp = now;
        foreach (var bar in messages.Children.OfType<InfoBar>().Where(bar => bar.Tag is string name && entries.FirstOrDefault(e => e.Machine.Name == name) is not { State: not EntryState.Stopped }).ToList()) messages.Children.Remove(bar);
        if (Front.Machine is { } page) Title = $"{Words.Title(page.Machine)} – Sparehost";
        HoldSession();
    }

    /// <summary>
    /// A machine that has just been made starts by itself, in a tab behind the one in front. It took many minutes, so the person is
    /// busy with something else by now: a message says it, and when they are in another app the taskbar button asks for a look.
    /// </summary>
    void MadeReady(Machine machine)
    {
        // These run in another program's window, and macOS still has to be installed by hand: the person starts them.
        var starts = !Words.HasOwnWindow(machine.Guest);
        if (starts) Start(machine.Name, toFront: false); else Open(machine.Name, toFront: false);
        Tell(InfoBarSeverity.Success, $"“{Words.Title(machine)}” is ready", starts ? "It is starting in its own tab." : machine.Guest == GuestOS.MacOS ? "Start it to install macOS in it." : "Start it when you want to use it.", act: "Show", run: () => Open(machine.Name));
        if (!active) WinSession.Flash(handle);
    }

    public void ScreenshotSaved(string path) => Hint("Screenshot saved", Path.GetFileName(path), light: true, act: "Show in folder", () =>
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose(); }
        catch (Exception error) { ShowError(error); }
    });

    // MARK: Full screen

    bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    public void ToggleFullScreen()
    {
        if (IsFullScreen) AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        else if (Front.Machine is { HasScreen: true }) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        else return;
        barsPeek = false;
        UpdateBars();
        Front.Machine?.TakeKeyboard();
    }

    /// <summary>
    /// In full screen the bars stay, or are away until the pointer touches the top edge; then they lie over the picture, so it
    /// doesn't jump each time they come and go.
    /// </summary>
    void UpdateBars()
    {
        var full = IsFullScreen;
        var away = full && !services.Settings.KeepToolbarInFullScreen;
        top.Show(!away || barsPeek);
        top.Style = away ? Ui.Style("SolidSurfaceStyle") : null;
        top.VerticalAlignment = away ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        Canvas.SetZIndex(top, away ? 1 : 0);
        Grid.SetRow(top, away ? 2 : 0);
        foreach (var tab in tabs) tab.Machine?.ShowBars(!away || barsPeek, away, TopHeight, full);
        KeepClearOfCaptionButtons();
    }

    double topHeight;
    double TopHeight => topHeight = top.ActualHeight > 0 ? top.ActualHeight : topHeight;

    void EdgeMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!IsFullScreen || services.Settings.KeepToolbarInFullScreen) return;
        var y = args.GetCurrentPoint(root).Position.Y;
        var peek = y < 3 || (barsPeek && y < TopHeight + 72);
        if (peek == barsPeek) return;
        barsPeek = peek;
        UpdateBars();
    }

    // MARK: Shortcuts

    /// <summary>The app's own. While a machine's screen has the keyboard only F11 stays: every other key goes to it.</summary>
    void AddShortcuts()
    {
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        void Add(VirtualKey key, VirtualKeyModifiers with, Action run)
        {
            var shortcut = new KeyboardAccelerator { Key = key, Modifiers = with };
            shortcut.Invoked += (_, args) => { args.Handled = true; run(); };
            root.KeyboardAccelerators.Add(shortcut);
        }
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control;
        Add(VirtualKey.N, ctrl, () => New(null));
        Add(VirtualKey.T, ctrl, () => New(null));
        Add(VirtualKey.W, ctrl, () => CloseTab(Front));   // Home stays; Alt+F4 closes the window
        Add(VirtualKey.F4, ctrl, () => CloseTab(Front));
        Add((VirtualKey)188, ctrl, () => OpenSettings(null));   // the comma
        Add(VirtualKey.F6, VirtualKeyModifiers.None, () => NextPart(1));
        Add(VirtualKey.F6, VirtualKeyModifiers.Shift, () => NextPart(-1));
        Add(VirtualKey.F11, VirtualKeyModifiers.None, ToggleFullScreen);
        Add(VirtualKey.S, ctrl | VirtualKeyModifiers.Shift, () => Front.Machine?.Screenshot());
        Add(VirtualKey.Tab, ctrl, () => Next(1));
        Add(VirtualKey.Tab, ctrl | VirtualKeyModifiers.Shift, () => Next(-1));
        for (var i = 1; i <= 9; i++)
        {
            var place = i;   // Ctrl+9 is the last one, as in Edge
            Add(VirtualKey.Number0 + i, ctrl, () => strip.SelectedItem = tabs[place == 9 ? tabs.Count - 1 : Math.Min(place, tabs.Count) - 1].Item);
        }
        void Next(int step) => strip.SelectedItem = tabs[(tabs.IndexOf(Front) + step + tabs.Count) % tabs.Count].Item;
    }

    // MARK: Closing the window

    List<LibraryEntry> On => [.. services.Library.Entries.Where(e => services.Library.Running(e.Machine.Name) is not null)];

    /// <summary>This app owns the machines it runs, so they shut down before it goes. Setups are their own processes and go on.</summary>
    bool MayClose()
    {
        SaveSettings();
        if (quitting) return true;
        RememberSize();
        var on = On;
        if (on.Count == 0) { quitting = true; return true; }
        AskToQuit(on);
        return false;
    }

    /// <summary>Settings keeps a change a moment after it was made: now, when there may be no moment left.</summary>
    void SaveSettings() { foreach (var tab in tabs) (tab.Page as SettingsPage)?.Save(); }

    static string Called(List<LibraryEntry> on) => on.Count == 1 ? $"“{Words.Title(on[0].Machine)}”" : $"{on.Count} virtual machines";

    /// <summary>
    /// Nothing is sent to a machine before the first question has its answer. After that there is no way back (a machine that is
    /// shutting down can't be told to stop doing so), so the second question only offers to wait or to turn off now.
    /// </summary>
    async void AskToQuit(List<LibraryEntry> on)
    {
        if (asking) return;
        asking = true;
        try
        {
            Ui.CancelQuestion();   // "Delete “Ubuntu”?" was open: closing the window answers it with Cancel
            var what = Called(on);
            if (!leaving)
            {
                // Home's "4 running" counts these too, so say what becomes of them.
                string[] others = [.. services.Library.Entries.Where(e => e.State == EntryState.RunningElsewhere).Select(e => $"“{Words.Title(e.Machine)}”")];
                var stay = others.Length == 0 ? "" : $"\n{string.Join(", ", others)} {(others.Length == 1 ? "was" : "were")} started from the command line and {(others.Length == 1 ? "keeps" : "keep")} running.";
                var ask = Ui.Question($"Shut down {what} and quit?", (on.Count == 1 ? "It is running. It shuts down by itself, as from its own menu, and then Sparehost quits." : "They are running. They shut down by themselves, as from their own menus, and then Sparehost quits.") + stay, "Shut down", risky: true, back: "Keep open");
                if (!await Ui.AskAsync(root, ask)) return;
                leaving = true;
                QuitWhenOff();
                if (quitting) return;   // they went off by themselves while the question was open
            }
            waiting = Ui.Question($"Shutting down {what}", "Sparehost quits when that is done. Turning off now loses anything unsaved inside.", "Turn off now", risky: true, back: "Wait", more: new ProgressBar { IsIndeterminate = true });
            // It stands where "Shut down" just was: the second half of a double click must not turn machines off.
            var (asked, late) = (waiting, waiting.IsPrimaryButtonEnabled = false);
            Ui.After(TimeSpan.FromSeconds(1), () => asked.IsPrimaryButtonEnabled = !late);
            if (await Ui.AskAsync(root, waiting))
                await Task.WhenAll(On.Select(e => services.Library.StopAsync(e.Machine.Name, force: true)));
        }
        catch (Exception error) { ShowError(error); }
        finally { asking = false; waiting = null; }
    }

    /// <summary>Shuts down what is on, also a machine that was started meanwhile, and closes the window.</summary>
    async void QuitWhenOff()
    {
        try
        {
            while (On is { Count: > 0 } on) await Task.WhenAll(on.Select(e => services.Library.StopAsync(e.Machine.Name)));
            quitting = true;
        }
        catch (Exception error) { leaving = false; ShowError(error); }
        waiting?.Hide();
        if (quitting) Close();
    }

    // MARK: Signing out and shutting Windows down

    /// <summary>What a machine gets to shut down when Windows ends the session, before it is turned off. `sparehost start` gives the same.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    /// <summary>While a machine is on, Windows asks before it signs out or shuts down, and says why.</summary>
    void HoldSession()
    {
        var on = On;
        session.Hold(on.Count == 0 ? null : sessionEnds ? $"Shutting down {Called(on)}" : on.Count == 1 ? "A virtual machine is running" : $"{on.Count} virtual machines are running");
    }

    /// <summary>Windows wants to end the session. With a machine on it is asked to wait, and the machines shut down.</summary>
    bool SessionMayEnd()
    {
        if (On.Count == 0) return true;
        if (!sessionEnds)
        {
            sessionEnds = true;
            HoldSession();
            LetGoWhenOff();
        }
        return false;
    }

    async void LetGoWhenOff()
    {
        try { while (On is { Count: > 0 } on) await Task.WhenAll(on.Select(e => ShutDownWithin(e.Machine.Name))); }
        catch (Exception error) { App.Log(error); }
        session.Hold(null);
        // Called off meanwhile: the machines are off, but the app stays.
        if (!sessionEnds) return;
        quitting = true;
        Close();
    }

    async Task ShutDownWithin(string name)
    {
        try { await services.Library.StopAsync(name).WaitAsync(Patience); return; }
        catch (TimeoutException) { }
        catch (Exception e) { App.Log(e); }
        try { await services.Library.StopAsync(name, force: true); }
        catch (Exception e) { App.Log(e); await Task.Delay(1000); }
    }

    /// <summary>Windows ends now ("Shut down anyway"), or the person called it off.</summary>
    void SessionEnded(bool now)
    {
        if (!now) { sessionEnds = false; HoldSession(); return; }
        SaveSettings();
        // Windows gives a few seconds: better a clean "off" than files cut off in the middle.
        var off = On.Select(e => Task.Run(() => services.Library.StopAsync(e.Machine.Name, force: true))).ToArray();
        try { Task.WaitAll(off, TimeSpan.FromSeconds(4)); } catch (AggregateException e) { App.Log(e); }
    }

    // MARK: Demo

    /// <summary>Opens a place by its name, for pictures (see DemoOptions).</summary>
    void Go(string place)
    {
        var parts = place.Split(':', 2);
        var rest = parts.Length > 1 ? parts[1] : "";
        switch (parts[0])
        {
            case "machine": Open(rest); break;
            case "settings": OpenSettings(rest.Length > 0 ? rest : null); break;
            case "new": New(GuestOSWords.Parse(rest)); break;
            case "delete": Delete(rest); break;
            case "rename": Rename(rest); break;
            case "shutdown": Open(rest); ShutDown(rest); break;
            case "message": Tell(InfoBarSeverity.Error, "It couldn't be saved", rest); break;
            case "ready": if (Entry(rest) is { } made) MadeReady(made.Machine); break;
        }
    }
}
