using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sparehost.Engine;

namespace Sparehost;

/// <summary>Small helpers every screen uses.</summary>
public static class Ui
{
    static DispatcherQueue? queue;
    static DispatcherQueue Queue => queue ?? throw new InvalidOperationException("no window thread yet");
    public static void Begin() => queue = DispatcherQueue.GetForCurrentThread();
    static bool ended;
    /// <summary>The window is gone: news that still comes in from a machine or a setup has no controls to go to.</summary>
    public static void End() => ended = true;

    /// <summary>Runs this on the window's thread. The engine raises its events on any thread; controls may only be touched there.</summary>
    public static void Post(Action action) => queue?.TryEnqueue(() => Run(action));
    /// <summary>The same, after everything that waits to be drawn or pressed.</summary>
    public static void PostLast(Action action) => queue?.TryEnqueue(DispatcherQueuePriority.Low, () => Run(action));

    static void Run(Action action) { if (ended) return; try { action(); } catch (Exception error) { App.Log(error); } }

    /// <summary>Again and again until it returns false.</summary>
    public static DispatcherQueueTimer Every(TimeSpan time, Func<bool> action)
    {
        var timer = Queue.CreateTimer();
        timer.Interval = time;
        timer.Tick += (_, _) => { if (!action()) timer.Stop(); };
        timer.Start();
        return timer;
    }
    public static void After(TimeSpan time, Action action) => Every(time, () => { action(); return false; });

    // MARK: Pieces

    public static Style Style(string key) => (Style)Application.Current.Resources[key];

    public static TextBlock Text(string text, string style = "BodyTextBlockStyle", bool wrap = true) =>
        new() { Text = text, Style = Style(style), TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis };

    /// <summary>For a page narrower than its window: a scroller centres it by its widest row, a grid by its own width.</summary>
    public static Grid Wide(FrameworkElement page) { var grid = new Grid(); grid.Children.Add(page); return grid; }

    public static FontIcon Icon(string glyph, double size = 16, string? style = null)
    {
        // Its button or card has room for this size only; the words beside it grow with Windows' text size.
        var icon = new FontIcon { Glyph = glyph, FontSize = size, IsTextScaleFactorEnabled = false };
        if (style is not null) icon.Style = Style(style);
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return icon;
    }

    public static Button Button(string label, Action clicked, bool accent = false)
    {
        var button = new Button { Content = label };
        if (accent) button.Style = Style("AccentButtonStyle");
        button.Click += (_, _) => clicked();
        return button;
    }

    /// <param name="size">40 is comfortable for a finger; the title bar has room for 32.</param>
    public static Button IconButton(string glyph, string name, Action? clicked = null, double size = 32)
    {
        var button = new Button { Content = Icon(glyph), Style = Style("SubtleButtonStyle"), Padding = new Thickness(0), Width = size, Height = size };
        Name(button, name);
        if (clicked is not null) button.Click += (_, _) => clicked();
        return button;
    }

    public static MenuFlyoutItem Item(string label, string glyph, Action run)
    {
        var item = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => run();
        return item;
    }

    /// <summary>What a screen reader says for a control without a text of its own, and what the pointer shows over it.</summary>
    /// <param name="keys">Its shortcut: "Ctrl+N".</param>
    public static void Name(FrameworkElement control, string name, string? keys = null)
    {
        AutomationProperties.SetName(control, name);
        ToolTipService.SetToolTip(control, keys is null ? name : $"{name} ({keys})");
        if (keys is not null) AutomationProperties.SetAcceleratorKey(control, keys);
    }

    /// <summary>How much larger than usual the person has Windows' text: 1 to 2.25. For the few places where words decide a width.</summary>
    public static double TextScale { get; } = new Windows.UI.ViewManagement.UISettings().TextScaleFactor;
    /// <summary>Lines longer than about 60 letters are hard to follow.</summary>
    public static double Paragraph => 440 * TextScale;

    public static T At<T>(this T element, int column = 0, int row = 0) where T : FrameworkElement
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        return element;
    }

    public static StackPanel Column(double spacing, params UIElement[] parts) => Stack(Orientation.Vertical, spacing, parts);
    public static StackPanel Row(double spacing, params UIElement[] parts) => Stack(Orientation.Horizontal, spacing, parts);
    static StackPanel Stack(Orientation way, double spacing, UIElement[] parts)
    {
        var stack = new StackPanel { Orientation = way, Spacing = spacing };
        foreach (var part in parts) stack.Children.Add(part);
        return stack;
    }

    /// <summary>"auto,*,auto": a grid with these columns.</summary>
    public static Grid Columns(string widths, params FrameworkElement[] parts)
    {
        var grid = new Grid();
        foreach (var width in widths.Split(',')) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width == "*" ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        for (var i = 0; i < parts.Length; i++) grid.Children.Add(parts[i].At(i));
        return grid;
    }

    public static Grid Rows(string heights, params FrameworkElement[] parts)
    {
        var grid = new Grid();
        foreach (var height in heights.Split(',')) grid.RowDefinitions.Add(new RowDefinition { Height = height == "*" ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        for (var i = 0; i < parts.Length; i++) grid.Children.Add(parts[i].At(row: i));
        return grid;
    }

    public static void Show(this UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    public static LinearGradientBrush Gradient(GuestOS os)
    {
        var colors = Words.Colors(os);
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        for (var i = 0; i < colors.Length; i++) brush.GradientStops.Add(new GradientStop { Color = colors[i], Offset = i / (double)(colors.Length - 1) });
        return brush;
    }

    /// <summary>A machine's colours, with <paramref name="icon"/> on them. A contrast theme leaves the colours out.</summary>
    public static Border Art(GuestOS os, FontIcon icon)
    {
        icon.Style = Style("ArtIconStyle");
        icon.IsTextScaleFactorEnabled = false;
        var both = new Grid();
        both.Children.Add(new Border { Style = Style("ArtColorsStyle"), Background = Gradient(os) });
        both.Children.Add(icon);
        var art = new Border { Style = Style("ArtStyle"), Child = both };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return art;
    }

    /// <summary>The small square of a machine's tab: its card's colours. Drawn here because a tab's icon must be a picture or a letter.</summary>
    public static WriteableBitmap Square(GuestOS os)
    {
        const int size = 64;
        const double edge = 6, round = 13;
        var colors = Words.Colors(os);
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var place = (x + y) / (2.0 * (size - 1)) * (colors.Length - 1);
                var from = Math.Min((int)place, colors.Length - 2);
                var (a, b, part) = (colors[from], colors[from + 1], place - from);
                // How far outside the rounded square this pixel is, for a soft edge.
                double half = size / 2.0 - edge, dx = Math.Max(Math.Abs(x + 0.5 - size / 2.0) - half + round, 0), dy = Math.Max(Math.Abs(y + 0.5 - size / 2.0) - half + round, 0);
                var solid = Math.Clamp(round - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1);
                var i = (y * size + x) * 4;
                pixels[i] = (byte)((a.B + (b.B - a.B) * part) * solid);
                pixels[i + 1] = (byte)((a.G + (b.G - a.G) * part) * solid);
                pixels[i + 2] = (byte)((a.R + (b.R - a.R) * part) * solid);
                pixels[i + 3] = (byte)(255 * solid);
            }
        return Pixels.Bitmap(null, pixels, size, size);
    }

    // MARK: Questions

    static readonly SemaphoreSlim turn = new(1, 1);
    static ContentDialog? open;

    /// <summary>Windows shows one of these at a time; a second question waits for the first one's answer.</summary>
    public static async Task<bool> AskAsync(FrameworkElement on, ContentDialog dialog)
    {
        await turn.WaitAsync();
        try
        {
            dialog.XamlRoot = on.XamlRoot;
            open = dialog;
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { open = null; turn.Release(); }
    }

    /// <summary>Takes away the question that is open, as if it was cancelled: something more urgent has to be asked.</summary>
    public static void CancelQuestion() => open?.Hide();

    /// <summary>A question: what would be done on the left, the way back on the right, as Windows orders them.</summary>
    /// <param name="risky">Something that is hard to take back: Enter then means the way back.</param>
    public static ContentDialog Question(string heading, string body, string act, bool risky = false, string back = "Cancel", UIElement? more = null)
    {
        var words = Text(body);
        return new ContentDialog
        {
            Style = Style("DefaultContentDialogStyle"), Title = heading, PrimaryButtonText = act, CloseButtonText = back,
            DefaultButton = risky ? ContentDialogButton.Close : ContentDialogButton.Primary,
            Content = more is null ? words : Column(16, words, more),
        };
    }

    /// <summary>The first element under this one that is a T and fits.</summary>
    public static T? Find<T>(DependencyObject? under, Func<T, bool> fits) where T : DependencyObject
    {
        if (under is null) return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(under); i++)
        {
            var child = VisualTreeHelper.GetChild(under, i);
            if ((child is T one && fits(one) ? one : Find(child, fits)) is { } found) return found;
        }
        return null;
    }

    /// <summary>Whether the keyboard is on this element or something in it.</summary>
    public static bool HasKeyboard(this UIElement element)
    {
        if (element.XamlRoot is not { } place) return false;
        for (var at = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(place) as DependencyObject; at is not null; at = VisualTreeHelper.GetParent(at))
            if (ReferenceEquals(at, element)) return true;
        return false;
    }

    /// <summary>The keyboard to the first thing in it that takes keys.</summary>
    public static bool FocusFirstIn(DependencyObject place, FocusState how = FocusState.Keyboard) =>
        Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(place) is Control first && first.Focus(how);

    /// <summary>The words of an error for a person: ours are written for one, others get a plain sentence in front.</summary>
    public static string Say(Exception error)
    {
        if (error is Failure) return error.Message;
        App.Log(error);
        return $"Something went wrong: {error.Message}";
    }
}

/// <summary>One line of a settings page: a title, what it does, and its control at the end, on a card, as Windows' Settings has them.</summary>
public sealed class SettingRow : UserControl
{
    readonly TextBlock title, detail;
    readonly Grid card;

    public SettingRow(string title, string detail, FrameworkElement? control = null, string? icon = null)
    {
        this.title = Ui.Text(title);
        this.detail = Ui.Text("", "SecondaryCaptionStyle");
        this.detail.MaxWidth = Ui.Paragraph;
        this.detail.HorizontalAlignment = HorizontalAlignment.Left;
        var words = Ui.Column(0, this.title, this.detail);
        words.VerticalAlignment = VerticalAlignment.Center;
        card = Ui.Columns("auto,*,auto");
        card.Style = Ui.Style("SettingCardStyle");
        if (icon is not null) card.Children.Add(Ui.Icon(icon, 20, "PlainIconStyle"));
        else card.ColumnDefinitions.RemoveAt(0);
        card.Children.Add(words.At(icon is null ? 0 : 1));
        if (control is not null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            control.HorizontalAlignment = HorizontalAlignment.Right;
            if (control is Control && string.IsNullOrEmpty(AutomationProperties.GetName(control))) AutomationProperties.SetName(control, title);
            card.Children.Add(control.At(icon is null ? 1 : 2));
            End = control;
        }
        Content = card;
        IsTabStop = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Detail = detail;
    }

    /// <summary>Inside an expander, which has the card's edge already.</summary>
    public SettingRow Inside() { card.Style = Ui.Style("SettingLineStyle"); return this; }

    public FrameworkElement? End { get; }
    public string Title { get => title.Text; set => title.Text = value; }
    public string Detail
    {
        get => detail.Text;
        set
        {
            detail.Text = value;
            detail.Show(value.Length > 0);
            if (End is Control) AutomationProperties.SetHelpText(End, value);
        }
    }

    /// <param name="set">Told only of what the person does; use Show to change what it shows.</param>
    public static (SettingRow Row, Action<bool> Show, ToggleSwitch Toggle) Switch(string title, string detail, bool on, Action<bool> set, string? icon = null)
    {
        // "On" and "Off" stand before the switch, as in Windows' own Settings.
        var words = Ui.Text(on ? "On" : "Off", wrap: false);
        words.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(words, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var toggle = new ToggleSwitch { IsOn = on, OnContent = null, OffContent = null, MinWidth = 0, Margin = new Thickness(0, 0, -12, 0), VerticalAlignment = VerticalAlignment.Center };   // it keeps room for a text we don't use
        toggle.AllowFocusWhenDisabled = true;   // while a change goes in, the keyboard stays here and the page doesn't scroll to the next control
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetHelpText(toggle, detail);
        var showing = false;
        toggle.Toggled += (_, _) => { words.Text = toggle.IsOn ? "On" : "Off"; if (!showing) set(toggle.IsOn); };
        var row = new SettingRow(title, detail, Ui.Row(12, words, toggle), icon);
        return (row, now => { showing = true; toggle.IsOn = now; showing = false; }, toggle);
    }
}
