using System;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VoiceInput.Core;

namespace VoiceInput.UI;

/// <summary>
/// Floating pill near the bottom of the screen while dictating. It never takes focus and ignores the mouse,
/// so the paste still lands in the user's app.
/// </summary>
public partial class OverlayWindow : Window
{
    public enum Phase
    {
        Listening,
        Processing,
        Message,
    }

    private static readonly Color Ice = Color.FromRgb(0x60, 0xC8, 0xFF);
    private static readonly Color Orange = Color.FromRgb(0xFF, 0x9F, 0x0A);
    private const double LiveTextWidth = 260;

    private readonly DispatcherTimer clock;
    private readonly DispatcherTimer hideTimer;
    private DateTime startedAt = DateTime.Now;
    private Phase phase = Phase.Listening;
    private bool locked;
    private bool shown;
    private string placeholder = "Listening…";
    private double level;

    public OverlayWindow()
    {
        InitializeComponent();
        clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        clock.Tick += (_, _) => Timer.Text = Format.Elapsed(DateTime.Now - startedAt);
        // The window itself goes away once the collapse animation has played.
        hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        hideTimer.Tick += (_, _) =>
        {
            hideTimer.Stop();
            if (!shown) Hide();
        };
        SourceInitialized += (_, _) => MakeNonActivating();
        Pill.SizeChanged += (_, _) => ClipToPill();
    }

    public bool IsShowingPill => shown;

    public void Reset(string placeholderText)
    {
        startedAt = DateTime.Now;
        placeholder = placeholderText;
        locked = false;
        level = 0;
        LiveText.Text = "";
        Wave.Reset();
        SetPhase(Phase.Listening);
    }

    public bool Locked
    {
        get => locked;
        set
        {
            locked = value;
            ApplyOrbColor();
            Refresh();
        }
    }

    public void SetText(string text)
    {
        LiveText.Text = text;
        Refresh();
    }

    /// <summary>Loudness 0…1, roughly every 40 ms.</summary>
    public void PushLevel(float value)
    {
        // Ease toward the new value so bars move smoothly instead of flickering.
        level = level * 0.35 + value * 0.65;
        Wave.Push(level);
        var scale = 1 + level * 0.55;
        HaloScale.ScaleX = scale;
        HaloScale.ScaleY = scale;
    }

    public void SetPhase(Phase value, string? message = null, string glyph = "\uE946")
    {
        phase = value;
        if (value == Phase.Message)
        {
            MessageText.Text = message ?? "";
            MessageGlyph.Text = glyph;
        }
        Refresh();
    }

    private void Refresh()
    {
        var listening = phase == Phase.Listening;
        var processing = phase == Phase.Processing;
        var message = phase == Phase.Message;
        var hasText = LiveText.Text.Length > 0;

        Orb.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
        Dots.Visibility = processing ? Visibility.Visible : Visibility.Collapsed;
        Dots.IsAnimating = processing && shown;
        Shimmer.Visibility = Dots.Visibility;
        Shimmer.IsAnimating = processing && shown;
        MessageIcon.Visibility = message ? Visibility.Visible : Visibility.Collapsed;

        Wave.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
        Wave.IsAnimating = listening && shown;
        Placeholder.Visibility = (listening || processing) && !hasText ? Visibility.Visible : Visibility.Collapsed;
        Placeholder.Text = processing ? "Transcribing…" : locked ? "Hands-free · press again to finish, Esc to cancel" : placeholder;
        Placeholder.Foreground = new SolidColorBrush(Color.FromArgb(processing ? (byte)0xD9 : (byte)0x99, 0xFF, 0xFF, 0xFF));
        LiveTextHost.Visibility = (listening || processing) && hasText ? Visibility.Visible : Visibility.Collapsed;
        LiveTextHost.Opacity = processing ? 0.7 : 1;
        MessageText.Visibility = message ? Visibility.Visible : Visibility.Collapsed;
        Timer.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
        Glow.Opacity = listening ? 0.1 : 0;

        if (listening) clock.Start(); else clock.Stop();
        Timer.Text = Format.Elapsed(DateTime.Now - startedAt);
        LayoutLiveText();
        AnimateWidth();
    }

    private void ApplyOrbColor()
    {
        var color = locked ? Orange : Ice;
        OrbDark.Color = color;
        OrbLight.Color = Lighten(color, 0.18);
        OrbGlow.Color = color;
        OrbHalo.Fill = new SolidColorBrush(Color.FromArgb(0x40, color.R, color.G, color.B));
        OrbGlyph.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)(c.R + (255 - c.R) * amount), (byte)(c.G + (255 - c.G) * amount), (byte)(c.B + (255 - c.B) * amount));

    /// <summary>Fixed width so the pill grows once when words appear; long text keeps its end visible and fades out on the left.</summary>
    private void LayoutLiveText()
    {
        if (LiveText.Text.Length == 0) return;
        var width = new FormattedText(LiveText.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(LiveText.FontFamily, LiveText.FontStyle, LiveText.FontWeight, LiveText.FontStretch),
            LiveText.FontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip).WidthIncludingTrailingWhitespace;
        var overflow = width > LiveTextWidth;
        LiveText.HorizontalAlignment = overflow ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (overflow)
        {
            var mask = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
            mask.GradientStops.Add(new GradientStop(Colors.Black, 0.14));
            LiveTextHost.OpacityMask = mask;
        }
        else
        {
            LiveTextHost.OpacityMask = null;
        }
    }

    /// <summary>The pill sizes to its content; animate the change instead of jumping.</summary>
    private void AnimateWidth()
    {
        Row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var target = Math.Ceiling(Row.DesiredSize.Width + 2);
        if (!shown || double.IsNaN(Pill.Width))
        {
            Pill.BeginAnimation(WidthProperty, null);
            Pill.Width = target;
            return;
        }
        if (Math.Abs(Pill.ActualWidth - target) < 1) return;
        Pill.BeginAnimation(WidthProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private void ClipToPill()
    {
        var radius = Pill.ActualHeight / 2;
        Clipped.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, Pill.ActualWidth - 2), Math.Max(0, Pill.ActualHeight - 2)), radius - 1, radius - 1);
    }

    public void ShowPill()
    {
        hideTimer.Stop();
        if (!IsVisible)
        {
            PlaceOnActiveScreen();
            Show();
        }
        KeepOnTop();
        if (!shown)
        {
            shown = true;
            Pill.Width = double.NaN;
            Refresh();
            Animate(1, 1, 0, TimeSpan.FromMilliseconds(340), new BackEase { Amplitude = 0.28, EasingMode = EasingMode.EaseOut });
        }
        Refresh();
    }

    public void HidePill()
    {
        if (!shown) return;
        shown = false;
        Wave.IsAnimating = false;
        Dots.IsAnimating = false;
        Shimmer.IsAnimating = false;
        clock.Stop();
        Animate(0, 0.86, 14, TimeSpan.FromMilliseconds(200), new CubicEase { EasingMode = EasingMode.EaseIn });
        hideTimer.Stop();
        hideTimer.Start();
    }

    private void Animate(double opacity, double scale, double offset, TimeSpan duration, IEasingFunction easing)
    {
        Pill.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, duration) { EasingFunction = easing });
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, duration) { EasingFunction = easing });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, duration) { EasingFunction = easing });
        PillOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offset, duration) { EasingFunction = easing });
    }

    /// <summary>Bottom-centre of the monitor under the mouse, just above the taskbar.</summary>
    private void PlaceOnActiveScreen()
    {
        Native.GetCursorPos(out var cursor);
        var monitor = Native.MonitorFromPoint(cursor, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return;
        Native.GetDpiForMonitor(monitor, 0, out var dpiX, out _);
        var scale = dpiX / 96.0;
        var width = (int)Math.Round(Width * scale);
        var height = (int)Math.Round(Height * scale);
        var work = info.rcWork;
        var x = work.Left + (work.Right - work.Left - width) / 2;
        var y = work.Bottom - height - (int)Math.Round(22 * scale);
        var handle = new WindowInteropHelper(this).EnsureHandle();
        Native.SetWindowPos(handle, Native.HWND_TOPMOST, x, y, width, height, Native.SWP_NOACTIVATE);
    }

    private void KeepOnTop()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
            Native.SetWindowPos(handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    private void MakeNonActivating()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = (long)Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE);
        style |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST;
        Native.SetWindowLongPtr(handle, Native.GWL_EXSTYLE, (IntPtr)style);
    }

    /// <summary>Renders the pill in a given state into a bitmap (for previews and the snapshot command).</summary>
    public void PrepareForSnapshot(Phase value, string text, bool isLocked, double[] levels, string? message = null, string glyph = "\uE946")
    {
        shown = true;
        Pill.BeginAnimation(OpacityProperty, null);
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PillOffset.BeginAnimation(TranslateTransform.YProperty, null);
        Pill.Opacity = 1;
        PillScale.ScaleX = PillScale.ScaleY = 1;
        PillOffset.Y = 0;
        startedAt = DateTime.Now - TimeSpan.FromSeconds(text.Length > 0 ? 7 : 1);
        Locked = isLocked;
        LiveText.Text = text;
        Wave.SetLevels(levels);
        HaloScale.ScaleX = HaloScale.ScaleY = 1 + levels[0] * 0.55;
        SetPhase(value, message, glyph);
        Pill.BeginAnimation(WidthProperty, null);
        Pill.Width = double.NaN;
        Wave.IsAnimating = false;
        Dots.IsAnimating = false;
        Shimmer.IsAnimating = false;
        clock.Stop();
    }
}
