using System;
using System.Windows;
using System.Windows.Media;

namespace VoiceInput.UI;

/// <summary>Base for small overlay visuals that redraw every frame while visible.</summary>
public abstract class AnimatedElement : FrameworkElement
{
    private bool animating;
    private TimeSpan lastFrame;

    public bool IsAnimating
    {
        get => animating;
        set
        {
            if (animating == value) return;
            animating = value;
            lastFrame = TimeSpan.Zero;
            if (value) CompositionTarget.Rendering += OnFrame;
            else CompositionTarget.Rendering -= OnFrame;
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        if (time == lastFrame) return;
        var dt = lastFrame == TimeSpan.Zero ? 0.016 : Math.Min(0.1, (time - lastFrame).TotalSeconds);
        lastFrame = time;
        Advance(dt);
        InvalidateVisual();
    }

    /// <summary>Moves the animation on by <paramref name="seconds"/>.</summary>
    protected abstract void Advance(double seconds);

    protected static readonly Color Ice = Color.FromRgb(0x60, 0xC8, 0xFF);
}

/// <summary>
/// Bars grow outward from the centre, newest sound in the middle, in ice blue that fades toward the ends.
/// Heights glide toward their targets every frame so the motion stays smooth between level updates.
/// </summary>
public sealed class Waveform : AnimatedElement
{
    public const int LevelCount = 11;
    private const double BarWidth = 3;
    private const double BarStep = 6;

    private readonly double[] targets = new double[LevelCount];
    private readonly double[] shown = new double[LevelCount];
    private readonly Brush fill;

    public Waveform()
    {
        fill = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x60, 0x60, 0xC8, 0xFF), 0),
            new(Color.FromRgb(0x9A, 0xDD, 0xFF), 0.5),
            new(Color.FromArgb(0x60, 0x60, 0xC8, 0xFF), 1),
        }, new Point(0, 0.5), new Point(1, 0.5));
        fill.Freeze();
    }

    public void Reset()
    {
        Array.Clear(targets);
        Array.Clear(shown);
        InvalidateVisual();
    }

    /// <summary>Newest level goes in the middle; older ones move outward.</summary>
    public void Push(double level)
    {
        Array.Copy(targets, 0, targets, 1, LevelCount - 1);
        targets[0] = Math.Clamp(level, 0, 1);
    }

    public void SetLevels(double[] levels)
    {
        for (var i = 0; i < LevelCount; i++) targets[i] = shown[i] = i < levels.Length ? levels[i] : 0;
        InvalidateVisual();
    }

    protected override void Advance(double seconds)
    {
        var k = 1 - Math.Exp(-seconds / 0.06);
        for (var i = 0; i < LevelCount; i++) shown[i] += (targets[i] - shown[i]) * k;
    }

    protected override Size MeasureOverride(Size availableSize) => new(LevelCount * 2 * BarStep - (BarStep - BarWidth), 30);

    protected override void OnRender(DrawingContext dc)
    {
        var height = ActualHeight;
        var middle = height / 2;
        var geometry = new GeometryGroup();
        for (var i = 0; i < LevelCount * 2; i++)
        {
            var index = i < LevelCount ? LevelCount - 1 - i : i - LevelCount;
            var bar = Math.Min(height, 4 + shown[index] * 26);
            geometry.Children.Add(new RectangleGeometry(new Rect(i * BarStep, middle - bar / 2, BarWidth, bar), BarWidth / 2, BarWidth / 2));
        }
        dc.DrawGeometry(fill, null, geometry);
    }
}

/// <summary>Three dots that brighten in turn while the transcript is being finalised.</summary>
public sealed class ThinkingDots : AnimatedElement
{
    private const double Radius = 3.2;
    private const double Step = 10;
    private double phase;

    protected override void Advance(double seconds) => phase = (phase + seconds / 1.1) % 1;

    protected override Size MeasureOverride(Size availableSize) => new(Step * 2 + Radius * 2, Radius * 2);

    protected override void OnRender(DrawingContext dc)
    {
        for (var i = 0; i < 3; i++)
        {
            // Each dot peaks a third of a cycle after the one before it.
            var t = (phase - i / 3.0 + 1) % 1;
            var glow = Math.Max(0, Math.Sin(t * Math.PI * 2));
            var alpha = (byte)(90 + 165 * glow);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(alpha, Ice.R, Ice.G, Ice.B)), null,
                new Point(Radius + i * Step, ActualHeight / 2), Radius, Radius);
        }
    }
}

/// <summary>A thin track with a highlight sweeping along it: "working", without pretending to know how far along.</summary>
public sealed class ShimmerBar : AnimatedElement
{
    private double position;

    protected override void Advance(double seconds) => position = (position + seconds / 1.4) % 1;

    protected override Size MeasureOverride(Size availableSize) => new(0, 3);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        var track = new RectangleGeometry(new Rect(0, 0, width, height), height / 2, height / 2);
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), null, track);
        dc.PushClip(track);
        // A soft-edged segment 45% of the track wide, entering on the left and leaving on the right.
        var segment = width * 0.45;
        var x = -segment + position * (width + segment);
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0, Ice.R, Ice.G, Ice.B), 0),
            new(Ice, 0.6),
            new(Color.FromArgb(0, Ice.R, Ice.G, Ice.B), 1),
        }, new Point(0, 0.5), new Point(1, 0.5));
        dc.DrawRectangle(brush, null, new Rect(x, 0, segment, height));
        dc.Pop();
    }
}

/// <summary>Decorative waveform ending in a text caret, for the home page's "hold to speak" panel.</summary>
public sealed class HeroWave : FrameworkElement
{
    private static readonly Color Ice = Color.FromRgb(0x60, 0xC8, 0xFF);

    public HeroWave()
    {
        Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Ice, BlurRadius = 18, ShadowDepth = 0, Opacity = 0.7 };
    }

    protected override void OnRender(DrawingContext dc)
    {
        const int count = 36;
        var width = ActualWidth;
        var height = ActualHeight;
        var middle = height / 2;
        var caretX = width - 10;
        var step = (caretX - 20) / count;
        var bar = Math.Max(2, step * 0.42);
        var fill = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x30, Ice.R, Ice.G, Ice.B), 0),
            new(Color.FromRgb(0x8E, 0xD8, 0xFF), 0.62),
            new(Color.FromArgb(0xC0, Ice.R, Ice.G, Ice.B), 1),
        }, new Point(0, 0.5), new Point(1, 0.5));
        var geometry = new GeometryGroup();
        for (var i = 0; i < count; i++)
        {
            var t = i / (count - 1.0);
            // A phrase that swells in the middle and trails off, with a fixed, speech-like jitter.
            var envelope = 0.12 + 0.88 * Math.Pow(Math.Sin(Math.PI * Math.Min(1, t * 1.08)), 1.5);
            var jitter = 0.5 + 0.5 * Math.Abs(Math.Sin(i * 1.7) * Math.Cos(i * 0.63));
            var h = Math.Max(bar, height * 0.92 * envelope * jitter);
            geometry.Children.Add(new RectangleGeometry(new Rect(i * step, middle - h / 2, bar, h), bar / 2, bar / 2));
        }
        dc.DrawGeometry(fill, null, geometry);

        // The caret the voice turns into.
        var caret = new SolidColorBrush(Ice);
        var caretHeight = height * 0.86;
        var top = middle - caretHeight / 2;
        dc.DrawRoundedRectangle(caret, null, new Rect(caretX - 1.5, top, 3, caretHeight), 1.5, 1.5);
        dc.DrawRoundedRectangle(caret, null, new Rect(caretX - 7, top, 14, 3), 1.5, 1.5);
        dc.DrawRoundedRectangle(caret, null, new Rect(caretX - 7, top + caretHeight - 3, 14, 3), 1.5, 1.5);
    }
}
