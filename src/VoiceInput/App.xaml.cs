using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VoiceInput.Core;
using VoiceInput.UI;

namespace VoiceInput;

public partial class App : Application
{
    private const string InstanceName = @"Local\Voxlet.Windows.SingleInstance";
    private const string ShowSignalName = @"Local\Voxlet.Windows.ShowWindow";

    private Mutex? singleInstance;
    private EventWaitHandle? showSignal;

    public static AppController? Controller { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (CommandLine.IsCommand(e.Args))
        {
            Shutdown(CommandLine.Run(e.Args, UiCommand));
            return;
        }

        // A second launch (e.g. from the Start menu) just brings the running instance's window forward.
        singleInstance = new Mutex(true, InstanceName, out var first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(ShowSignalName).Set(); } catch (Exception) { }
            Shutdown(0);
            return;
        }
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        new Thread(() =>
        {
            while (showSignal.WaitOne()) Dispatcher.InvokeAsync(() => Controller?.ShowMainWindow());
        }) { IsBackground = true, Name = "ShowSignal" }.Start();

        DispatcherUnhandledException += OnUnhandledException;
        // Errors in the tray icon's events arrive through WinForms, which would otherwise show its own "Continue" dialog.
        System.Windows.Forms.Application.ThreadException += (_, e) => LogException(e.Exception);
        ApplyTheme(Settings.Shared.Theme);
        KeepFullSpeed();
        var model = new AppModel(Settings.Shared, new ModelStore());
        Controller = new AppController(model);
        Controller.Start(background: e.Args.Contains(LaunchAtLogin.BackgroundArgument));
    }

    /// <summary>
    /// Opts out of Windows' power throttling (EcoQoS). Voxlet works while another app is in front, which is exactly when
    /// Windows would otherwise slow it down, and a slower decode means a longer wait after the key is released.
    /// </summary>
    private static void KeepFullSpeed()
    {
        var state = new Native.PROCESS_POWER_THROTTLING_STATE
        {
            Version = Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0,
        };
        Native.SetProcessInformation(Native.GetCurrentProcess(), Native.ProcessPowerThrottling, ref state,
            System.Runtime.InteropServices.Marshal.SizeOf<Native.PROCESS_POWER_THROTTLING_STATE>());
    }

    /// <summary>Light, dark, or whatever Windows uses; open windows switch immediately.</summary>
    public static void ApplyTheme(AppTheme theme) => Current.ThemeMode = theme switch
    {
        AppTheme.Light => ThemeMode.Light,
        AppTheme.Dark => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogException(e.Exception);
        e.Handled = true;
    }

    private static void LogException(Exception exception)
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDirectory);
            File.AppendAllText(Path.Combine(Settings.DataDirectory, "error.log"), $"{DateTime.Now:s} {exception}\n\n");
        }
        catch (Exception)
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        singleInstance?.Dispose();
        base.OnExit(e);
    }

    // ---- Developer commands that need WPF ----

    private int UiCommand(string[] args) => args[0] switch
    {
        "--make-icon" => MakeIcon(args),
        "--snapshot" => Snapshot(args),
        _ => 2,
    };

    private static int MakeIcon(string[] args)
    {
        var path = args.Length > 1 ? args[1] : throw new ArgumentException("Missing .ico path");
        AppIcon.WriteIcoFile(path);
        Console.WriteLine($"Wrote {path}");
        if (CommandLine.Option(args, "--png") is { } preview)
        {
            var sizes = new[] { 256, 128, 64, 48, 32, 24, 16 };
            var colors = new[] { AppIcon.Blue, AppIcon.Red, AppIcon.Orange };
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3)), null, new Rect(0, 0, 720, 300));
                // Tray icons on a dark and on a light taskbar.
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), null, new Rect(0, 300, 720, 90));
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF0)), null, new Rect(0, 390, 720, 90));
                double x = 16;
                foreach (var size in sizes)
                {
                    dc.DrawImage(AppIcon.Render(size), new Rect(x, 16 + (256 - size) / 2.0, size, size));
                    x += size + 16;
                }
                foreach (var (light, top) in new[] { (false, 330.0), (true, 420.0) })
                {
                    x = 16;
                    foreach (var color in colors)
                    {
                        foreach (var size in new[] { 16, 24, 32 })
                        {
                            dc.DrawImage(AppIcon.RenderTray(size, color, light), new Rect(x, top, size, size));
                            x += size + 14;
                        }
                        x += 30;
                    }
                }
            }
            SavePng(visual, 720, 480, preview);
            Console.WriteLine($"Preview {preview}");
        }
        return 0;
    }

    /// <summary>Draws every page of the main window and the overlay states into PNG files (no screen needed).</summary>
    private int Snapshot(string[] args)
    {
        var directory = args.Length > 1 ? args[1] : throw new ArgumentException("Missing output folder");
        Directory.CreateDirectory(directory);
        if (args.Contains("--dark")) ThemeMode = ThemeMode.Dark;
        else if (args.Contains("--light")) ThemeMode = ThemeMode.Light;

        var model = new AppModel(Settings.Shared, new ModelStore());
        model.ModelStatus = args.Contains("--setup") ? ModelStatus.NeedsDownload : ModelStatus.Ready;
        DeepSeek.Current = AiServices.Backend(Settings.Shared.AiService);

        // Take the content out of the (never shown) windows, so only our explicit Measure/Arrange lays it out.
        var window = new MainWindow(model);
        var root = (FrameworkElement)window.Content;
        window.Content = null;
        root.DataContext = model;
        // --tall renders whole pages instead of one window's height, to review content below the fold.
        var height = args.Contains("--tall") ? 1900 : 740;
        foreach (var page in Enum.GetValues<Page>())
        {
            model.Page = page;
            Render(root, 1040, height, Path.Combine(directory, $"window-{page.ToString().ToLowerInvariant()}.png"),
                (Brush)FindResource("SolidBackgroundFillColorBaseBrush"));
        }

        var overlay = new OverlayWindow();
        var pill = (FrameworkElement)overlay.Content;
        overlay.Content = null;
        var levels = new[] { 0.9, 0.7, 0.85, 0.5, 0.6, 0.35, 0.45, 0.2, 0.3, 0.1, 0.15 };
        var states = new (string Name, Action Apply)[]
        {
            ("listening", () => overlay.PrepareForSnapshot(OverlayWindow.Phase.Listening, "", false, levels)),
            ("live-text", () => overlay.PrepareForSnapshot(OverlayWindow.Phase.Listening, "Let's move the weekly sync to 3 pm and bring the demo notes", false, levels)),
            ("whisper", () =>
            {
                overlay.Reset("Listening… text appears when you release");
                overlay.PrepareForSnapshot(OverlayWindow.Phase.Listening, "", false, levels);
            }),
            ("hands-free", () => overlay.PrepareForSnapshot(OverlayWindow.Phase.Listening, "", true, levels)),
            ("processing", () => overlay.PrepareForSnapshot(OverlayWindow.Phase.Processing, "", false, levels)),
            ("message", () => overlay.PrepareForSnapshot(OverlayWindow.Phase.Message, "", false, levels, "Copied to clipboard", "\uE8C8")),
        };
        var sheet = new DrawingVisual();
        using (var dc = sheet.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0xDD, 0xE3, 0xEA), Color.FromRgb(0x9A, 0xA8, 0xB8), 90), null,
                new Rect(0, 0, 640, 120 * states.Length));
            for (var i = 0; i < states.Length; i++)
            {
                states[i].Apply();
                dc.DrawImage(RenderBitmap(pill, 640, 120, null), new Rect(0, 120 * i, 640, 120));
            }
        }
        SavePng(sheet, 640, 120 * states.Length, Path.Combine(directory, "overlay.png"));
        window.AllowClose = true;
        window.Close();
        overlay.Close();
        Console.WriteLine($"Snapshots written to {directory}");
        return 0;
    }

    private static BitmapSource RenderBitmap(FrameworkElement element, int width, int height, Brush? background)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        if (background != null)
        {
            var fill = new DrawingVisual();
            using (var dc = fill.RenderOpen()) dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
            bitmap.Render(fill);
        }
        // Rendering the element itself keeps its layout box; a VisualBrush would align to the drawn content instead.
        bitmap.Render(element);
        bitmap.Freeze();
        return bitmap;
    }

    private static void Render(FrameworkElement element, int width, int height, string path, Brush? background)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(RenderBitmap(element, width, height, background)));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void SavePng(Visual visual, int width, int height, string path)
    {
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
