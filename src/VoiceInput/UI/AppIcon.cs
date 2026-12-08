using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace VoiceInput.UI;

/// <summary>
/// The Voxlet mark: on a graphite tile, four rising white bars (the voice) end in a glowing ice-blue text caret (the writing).
/// Small sizes use fewer, fatter strokes without the glow so they stay crisp at 16 px; the tray uses the strokes without the tile.
/// The caret colour doubles as the tray status: blue idle, red recording, orange recognising.
/// </summary>
public static class AppIcon
{
    public static readonly Color Blue = Color.FromRgb(0x60, 0xC8, 0xFF);
    public static readonly Color Red = Color.FromRgb(0xFF, 0x45, 0x59);
    public static readonly Color Orange = Color.FromRgb(0xFF, 0x9F, 0x0A);
    /// <summary>Ice blue is too pale on a light taskbar; the tray uses this deeper blue there instead.</summary>
    public static readonly Color DeepBlue = Color.FromRgb(0x1E, 0x8E, 0xF0);
    public static readonly Color Graphite = Color.FromRgb(0x1F, 0x1F, 0x22);

    private static readonly int[] IcoSizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };

    public static BitmapSource Render(int pixels, Color? caret = null) =>
        Rasterize(pixels <= 40 ? Small(caret ?? Blue, serifs: pixels >= 24) : Large(caret ?? Blue), pixels);

    private static BitmapSource Rasterize(Canvas art, int pixels)
    {
        var scale = pixels / 1024.0;
        art.RenderTransform = new ScaleTransform(scale, scale);
        var host = new Canvas { Width = pixels, Height = pixels };
        host.Children.Add(art);
        host.Measure(new Size(pixels, pixels));
        host.Arrange(new Rect(0, 0, pixels, pixels));
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap(pixels, pixels, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Full design on a 1024 canvas: a soft-cornered tile with a little room around it for the shadow.</summary>
    private static Canvas Large(Color caret)
    {
        var canvas = new Canvas { Width = 1024, Height = 1024 };
        var tile = new Border
        {
            Width = 920,
            Height = 920,
            CornerRadius = new CornerRadius(210),
            Background = new LinearGradientBrush(Color.FromRgb(0x2E, 0x2E, 0x33), Color.FromRgb(0x10, 0x10, 0x12), 90),
            BorderBrush = new LinearGradientBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF), 90),
            BorderThickness = new Thickness(6),
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 10, Direction = 270, Opacity = 0.35, Color = Colors.Black },
        };
        Place(canvas, tile, 52, 44);

        var bars = Bars(new[] { 150.0, 250, 345, 440 }, width: 66, step: 108, left: 232, centerY: 504);
        bars.Fill = new LinearGradientBrush(Colors.White, Color.FromRgb(0xC4, 0xC8, 0xD2), new Point(0, 284), new Point(0, 724))
        {
            MappingMode = BrushMappingMode.Absolute,
        };
        canvas.Children.Add(bars);

        var beam = Caret(caret, stem: 50, height: 560, serif: 150, serifHeight: 44, left: 700, centerY: 504);
        beam.Effect = new DropShadowEffect { BlurRadius = 70, ShadowDepth = 0, Opacity = 0.9, Color = caret };
        canvas.Children.Add(beam);
        return canvas;
    }

    /// <summary>16–40 px: a full-bleed tile, three bars and a plain or serifed caret, no glow.</summary>
    private static Canvas Small(Color caret, bool serifs)
    {
        var canvas = new Canvas { Width = 1024, Height = 1024 };
        var tile = new Border
        {
            Width = 1024,
            Height = 1024,
            CornerRadius = new CornerRadius(230),
            Background = new LinearGradientBrush(Color.FromRgb(0x36, 0x36, 0x3C), Color.FromRgb(0x0E, 0x0E, 0x11), 90),
        };
        Place(canvas, tile, 0, 0);
        AddStrokes(canvas, Brushes.White, caret, serifs);
        return canvas;
    }

    /// <summary>The strokes of <see cref="Small"/> on their own, for the notification area.</summary>
    private static Canvas Strokes(Color bars, Color caret, bool serifs)
    {
        var canvas = new Canvas { Width = 1024, Height = 1024 };
        AddStrokes(canvas, new SolidColorBrush(bars), caret, serifs);
        return canvas;
    }

    private static void AddStrokes(Canvas canvas, Brush barFill, Color caret, bool serifs)
    {
        var bars = Bars(new[] { 300.0, 480, 660 }, width: 124, step: 196, left: 150, centerY: 512);
        bars.Fill = barFill;
        canvas.Children.Add(bars);
        canvas.Children.Add(serifs
            ? Caret(caret, stem: 124, height: 820, serif: 330, serifHeight: 110, left: 740, centerY: 512)
            : Caret(caret, stem: 136, height: 820, serif: 0, serifHeight: 0, left: 740, centerY: 512));
    }

    private static System.Windows.Shapes.Path Bars(double[] heights, double width, double step, double left, double centerY)
    {
        var geometry = new GeometryGroup();
        for (var i = 0; i < heights.Length; i++)
        {
            var rect = new Rect(left + i * step, centerY - heights[i] / 2, width, heights[i]);
            geometry.Children.Add(new RectangleGeometry(rect, width / 2, width / 2));
        }
        return new System.Windows.Shapes.Path { Data = geometry };
    }

    /// <summary>An I-beam text caret: a stem, optionally with a crossbar at each end.</summary>
    private static System.Windows.Shapes.Path Caret(Color color, double stem, double height, double serif, double serifHeight, double left, double centerY)
    {
        var center = left + stem / 2;
        var top = centerY - height / 2;
        var geometry = new GeometryGroup { FillRule = FillRule.Nonzero };
        geometry.Children.Add(new RectangleGeometry(new Rect(left, top, stem, height), stem / 2, stem / 2));
        if (serif > 0)
        {
            var r = serifHeight / 2;
            geometry.Children.Add(new RectangleGeometry(new Rect(center - serif / 2, top, serif, serifHeight), r, r));
            geometry.Children.Add(new RectangleGeometry(new Rect(center - serif / 2, top + height - serifHeight, serif, serifHeight), r, r));
        }
        var light = Color.FromRgb((byte)(color.R + (255 - color.R) * 0.35), (byte)(color.G + (255 - color.G) * 0.35), (byte)(color.B + (255 - color.B) * 0.35));
        return new System.Windows.Shapes.Path
        {
            Data = geometry,
            Fill = new LinearGradientBrush(light, color, new Point(0, top), new Point(0, top + height)) { MappingMode = BrushMappingMode.Absolute },
        };
    }

    private static void Place(Canvas canvas, UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        canvas.Children.Add(element);
    }

    public static byte[] Png(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>An .ico holding PNG images (supported since Windows Vista).</summary>
    public static byte[] Ico(IReadOnlyList<(int Size, byte[] Png)> images)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)images.Count);
        var offset = 6 + 16 * images.Count;
        foreach (var (size, png) in images)
        {
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((short)1);
            writer.Write((short)32);
            writer.Write(png.Length);
            writer.Write(offset);
            offset += png.Length;
        }
        foreach (var (_, png) in images) writer.Write(png);
        writer.Flush();
        return stream.ToArray();
    }

    public static void WriteIcoFile(string path)
    {
        var images = new List<(int, byte[])>();
        foreach (var size in IcoSizes) images.Add((size, Png(Render(size))));
        File.WriteAllBytes(path, Ico(images));
    }

    /// <summary>
    /// The notification-area icon: just the strokes, white on a dark taskbar and graphite on a light one,
    /// with the caret in the status colour (pass <see cref="Blue"/> for idle).
    /// </summary>
    public static BitmapSource RenderTray(int pixels, Color caret, bool lightTaskbar)
    {
        if (lightTaskbar && caret == Blue) caret = DeepBlue;
        return Rasterize(Strokes(lightTaskbar ? Graphite : Colors.White, caret, serifs: pixels >= 24), pixels);
    }

    /// <summary>Tray icon at the size Windows asks for (16 px at 100% scaling).</summary>
    public static System.Drawing.Icon TrayIcon(Color caret, int size, bool lightTaskbar)
    {
        var bytes = Ico(new[] { (size, Png(RenderTray(size, caret, lightTaskbar))) });
        return new System.Drawing.Icon(new MemoryStream(bytes), size, size);
    }

    /// <summary>Whether the taskbar uses the light theme (Settings → Personalisation → Colours → "Choose your mode").</summary>
    public static bool TaskbarIsLight()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
