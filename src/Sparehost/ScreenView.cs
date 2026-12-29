using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sparehost.Engine;
using Sparehost.Engine.Qemu;

namespace Sparehost;

/// <summary>
/// A machine's screen in the window: draws IScreen's newest picture at the right shape, and sends the keys and the pointer back.
/// </summary>
public sealed class ScreenView : UserControl
{
    /// <summary>The keyboard came to the machine (true) or went back to the app.</summary>
    public event Action<bool>? KeyboardChanged;
    /// <summary>Ctrl+Alt was pressed and let go with nothing in between: the person wants the keyboard back.</summary>
    public event Action? KeyboardReleased;
    /// <summary>The first picture is on the screen.</summary>
    public event Action? FirstPicture;

    readonly Image picture = new() { Stretch = Stretch.Fill };
    readonly Border glass;
    readonly HashSet<int> held = [];
    IScreen? screen;
    InputPump? pump;
    WriteableBitmap? shown;
    WinCursor? cursor;
    KeyboardHook? hook;
    byte[] buffer = [];
    PointerButtons buttons;
    double ratio = 1.6;
    int dirty, copying;
    long lastFrame;
    bool first, watched, windowActive = true, focused, hasKeyboard, windowsKeys = true;
    int releaseStep;

    public ScreenView()
    {
        glass = new Border { Child = picture, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // The whole place takes clicks, so one beside a phone's glass doesn't fall through to nothing.
        var place = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        place.Children.Add(glass);
        Content = place;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        FocusVisualMargin = new Thickness(-2);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetHelpText(this, "Keys go to the virtual machine while this has the keyboard. Press Ctrl and Alt together to take the keyboard back.");
        place.SizeChanged += (_, _) => Fit();
        AddKeys();
        AddPointer();
    }

    public void Show(IScreen? next, string name)
    {
        if (ReferenceEquals(next, screen)) return;
        Watch(false);
        if (screen is IPointerShape before) before.ShapeChanged -= PointerChanged;
        LetGo();
        pump?.Dispose();
        screen = next;
        pump = next is null ? null : new InputPump(next);
        first = true;
        if (next is null) { picture.Source = null; shown = null; return; }
        AutomationProperties.SetName(this, $"Screen of “{name}”");
        glass.CornerRadius = new CornerRadius(next.IsTouch ? 28 : 0);
        if (next is IPointerShape pointer) pointer.ShapeChanged += PointerChanged;
        ShowPointer();
        Watch(Visible);
    }

    // MARK: Drawing

    bool visible;
    /// <summary>Its tab is in front. A machine nobody looks at is asked for far fewer pictures.</summary>
    public bool Visible { get => visible; set { visible = value; Watch(value); } }

    void Watch(bool on)
    {
        if (screen is null) return;
        if (on && !watched) { watched = true; screen.Damaged += Damaged; Interlocked.Exchange(ref dirty, 1); Copy(); }
        else if (!on && watched) { watched = false; screen.Damaged -= Damaged; }
    }

    /// <summary>Raised on any thread, as often as the machine likes. Only notes that something changed.</summary>
    void Damaged(int x, int y, int width, int height)
    {
        if (Interlocked.Exchange(ref dirty, 1) == 0) Ui.Post(Copy);
    }

    /// <summary>Copies the picture on another thread, then shows it. One at a time and at most 60 a second: a slow one skips frames, not input.</summary>
    void Copy()
    {
        if (screen is not { } from || !watched || Interlocked.Exchange(ref copying, 1) == 1) return;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        int wantedWidth = (int)(glass.ActualWidth * scale), wantedHeight = (int)(glass.ActualHeight * scale);
        _ = Task.Run(async () =>
        {
            var early = lastFrame + 16 - Environment.TickCount64;
            if (early > 0) await Task.Delay((int)early);
            lastFrame = Environment.TickCount64;
            Volatile.Write(ref dirty, 0);
            int width = 0, height = 0;
            double shape = 0;
            try
            {
                (width, height) = from.CopyFrame(ref buffer);
                if (width > 0 && height > 0)
                {
                    shape = (double)width / height;
                    (width, height) = Pixels.FitTo(buffer, width, height, wantedWidth, wantedHeight);
                    Pixels.MakeSolid(buffer, width * height);
                }
            }
            catch (Exception e) when (e is Failure or ObjectDisposedException or IOException) { width = 0; }   // it stopped meanwhile
            // A fault: the last picture stays and the next change is tried again.
            catch (Exception e) { width = 0; App.LogOnce("picture", e); }
            Ui.Post(() =>
            {
                try { if (ReferenceEquals(from, screen) && width > 0 && height > 0) Draw(width, height, shape); }
                catch (Exception e) { App.LogOnce("drawing", e); }
                finally { Volatile.Write(ref copying, 0); }
                if (Volatile.Read(ref dirty) == 1) Copy();
            });
        });
    }

    void Draw(int width, int height, double shape)
    {
        var bitmap = Pixels.Bitmap(shown, buffer, width, height);
        if (!ReferenceEquals(bitmap, shown)) picture.Source = shown = bitmap;
        if (Math.Abs(ratio - shape) > 0.0005) { ratio = shape; Fit(); }
        if (first) { first = false; FirstPicture?.Invoke(); }
    }

    /// <summary>As large as fits, in the machine's own shape.</summary>
    void Fit()
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        if (width / height > ratio) width = height * ratio; else height = width / ratio;
        (glass.Width, glass.Height) = (Math.Floor(width), Math.Floor(height));
    }

    // MARK: Keyboard

    /// <summary>The keys Windows keeps for itself (the Windows key, Alt+Tab, Ctrl+Esc) go to the machine too.</summary>
    public bool WindowsKeys { get => windowsKeys; set { windowsKeys = value; HookKeys(); } }

    /// <summary>The app's window is in front of the others.</summary>
    public bool WindowActive { set { windowActive = value; KeyboardMoved(); } }

    public void TakeKeyboard() => Focus(FocusState.Programmatic);

    /// <summary>
    /// Windows showed its lock screen or the Ctrl+Alt+Delete screen: keys that were down are let go there, and nobody tells this
    /// window. The hook is made anew too, since Windows drops one without a word when it thinks it slow; until then keys still
    /// come by the window's own messages (AddKeys).
    /// </summary>
    public void KeysLost()
    {
        LetGo();
        hook?.Dispose();
        hook = null;
        HookKeys();
    }

    /// <summary>Presses these keys together, as Send keys does, and lets them go.</summary>
    public void Press(params int[] codes)
    {
        foreach (var code in codes) pump?.Key(code, true);
        foreach (var code in codes.Reverse()) pump?.Key(code, false);
    }

    void AddKeys()
    {
        // "Preview": before the app's own shortcuts look at the key, so Ctrl+W closes a window inside the machine and not its tab.
        PreviewKeyDown += (_, e) => e.Handled = Take(WinKeys.Linux((int)e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey), true);
        PreviewKeyUp += (_, e) => e.Handled = Take(WinKeys.Linux((int)e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey), false);
        GotFocus += (_, _) => { focused = true; KeyboardMoved(); };
        LostFocus += (_, _) => { focused = false; KeyboardMoved(); };
        Unloaded += (_, _) => { focused = false; KeyboardMoved(); };
    }

    void KeyboardMoved()
    {
        var now = focused && windowActive && screen is not null;
        if (now == hasKeyboard) return;
        hasKeyboard = now;
        if (!now) LetGo();
        HookKeys();
        KeyboardChanged?.Invoke(now);
    }

    void HookKeys()
    {
        if (hasKeyboard && windowsKeys) hook ??= new KeyboardHook((scan, extended, down) => Take(WinKeys.Linux(scan, extended), down));
        else { hook?.Dispose(); hook = null; }
    }

    /// <summary>True when the machine got it.</summary>
    bool Take(int code, bool down)
    {
        // F11 stays the app's, or a machine that fills the screen could never be left. Send keys has it for the machine.
        if (code is 0 or WinKeys.F11 || pump is null) return false;
        if (down)
        {
            // The system inside repeats a held key by itself.
            if (held.Add(code)) pump.Key(code, true);
            releaseStep = held.Count == 2 && held.Contains(WinKeys.LeftAlt) && (held.Contains(WinKeys.LeftCtrl) || held.Contains(WinKeys.RightCtrl)) ? 1 : 0;
            return true;
        }
        // Pressed before the machine had the keyboard: whoever got the press gets the release too.
        if (!held.Remove(code)) return false;
        pump.Key(code, false);
        if (releaseStep == 1 && held.Count == 0) { releaseStep = 0; Ui.Post(() => KeyboardReleased?.Invoke()); }
        return true;
    }

    /// <summary>Lets go of every key: the window lost the keyboard while some were down, and their release went elsewhere.</summary>
    void LetGo()
    {
        foreach (var code in held) pump?.Key(code, false);
        held.Clear();
        releaseStep = 0;
    }

    // MARK: Pointer

    void PointerChanged() => Ui.Post(ShowPointer);

    /// <summary>
    /// The machine's own pointer in the place of the computer's. When a machine doesn't say what it looks like, its picture
    /// holds the pointer already, and a second one on top would only trail behind; a phone has none.
    /// </summary>
    void ShowPointer()
    {
        var before = cursor;
        cursor = null;
        var shape = (screen as IPointerShape)?.Shape;
        if (screen?.IsTouch == false) cursor = new WinCursor(shape is { Width: > 0, Height: > 0 } ? shape : null);
        ProtectedCursor = cursor?.Cursor ?? InputSystemCursor.Create(InputSystemCursorShape.Arrow);
        before?.Dispose();
    }

    void AddPointer()
    {
        PointerPressed += (_, e) =>
        {
            Focus(FocusState.Pointer);
            CapturePointer(e.Pointer);
            Move(e);
            e.Handled = true;
        };
        PointerMoved += (_, e) => Move(e);
        PointerReleased += (_, e) => { Move(e, lifted: true); if (buttons == 0) ReleasePointerCapture(e.Pointer); e.Handled = true; };
        // Taken away (another window came up in the middle of a press): let go where it was.
        PointerCaptureLost += (_, _) => { if (buttons != 0) { buttons = 0; pump?.Pointer(lastX, lastY, 0); } };
        PointerWheelChanged += (_, e) =>
        {
            var wheel = e.GetCurrentPoint(this).Properties;
            // A notch is 120; a touchpad sends many small parts of one.
            if (wheel.IsHorizontalMouseWheel) wheelX += wheel.MouseWheelDelta; else wheelY -= wheel.MouseWheelDelta;
            int dx = wheelX / 120, dy = wheelY / 120;
            wheelX -= dx * 120; wheelY -= dy * 120;
            if (dx != 0 || dy != 0) pump?.Scroll(dx, dy);
            e.Handled = true;
        };
    }

    int lastX, lastY, wheelX, wheelY;

    /// <summary>From the window's place to the machine's pixels. A finger that isn't on the glass is nowhere.</summary>
    void Move(PointerRoutedEventArgs e, bool lifted = false)
    {
        if (screen is not { } s) return;
        var point = e.GetCurrentPoint(glass);
        var now = PointerButtons.None;
        if (point.Properties.IsLeftButtonPressed) now |= PointerButtons.Left;
        if (point.Properties.IsMiddleButtonPressed) now |= PointerButtons.Middle;
        if (point.Properties.IsRightButtonPressed) now |= PointerButtons.Right;
        if (s.IsTouch) now &= PointerButtons.Left;
        double width = glass.ActualWidth, height = glass.ActualHeight;
        if (width == 0 || height == 0 || s.Width == 0 || s.Height == 0) return;
        // A press beside the picture isn't one on it.
        var inside = point.Position.X >= 0 && point.Position.Y >= 0 && point.Position.X < width && point.Position.Y < height;
        if (buttons == 0 && now != 0 && !inside) return;
        if (s.IsTouch && buttons == 0 && now == 0 && !lifted) return;
        buttons = now;
        lastX = (int)Math.Clamp(point.Position.X * s.Width / width, 0, s.Width - 1);
        lastY = (int)Math.Clamp(point.Position.Y * s.Height / height, 0, s.Height - 1);
        pump?.Pointer(lastX, lastY, buttons);
    }

    /// <summary>The newest picture at its full size, as PNG.</summary>
    public static Task<byte[]> PictureAsync(IScreen screen) => Task.Run(() =>
    {
        byte[] pixels = [];
        var (width, height) = screen.CopyFrame(ref pixels);
        if (width == 0 || height == 0) throw new Failure("It has nothing on its screen yet.");
        return Png.Encode(pixels, width, height);
    });

    /// <summary>For good: its tab is gone.</summary>
    public void Close()
    {
        Show(null, "");
        focused = false;
        KeyboardMoved();
        hook?.Dispose();
        cursor?.Dispose();
    }
}
