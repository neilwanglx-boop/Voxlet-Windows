using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using VoiceInput.Core;
using Forms = System.Windows.Forms;

namespace VoiceInput.UI;

/// <summary>Notification-area icon. Left click opens the window; right click shows a Windows 11 style menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly AppModel model;
    private readonly Action openWindow;
    private readonly Action openSettings;
    private readonly Action<string> copyText;
    private readonly Action quit;
    private Window? menuHost;
    private Action? hintClicked;
    private Color currentCaret;
    private bool? lightTaskbar;

    public TrayIcon(AppModel model, Action openWindow, Action openSettings, Action<string> copyText, Action quit)
    {
        this.model = model;
        this.openWindow = openWindow;
        this.openSettings = openSettings;
        this.copyText = copyText;
        this.quit = quit;
        icon = new Forms.NotifyIcon { Text = "Voxlet", Visible = false };
        icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) openWindow();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
        icon.BalloonTipClicked += (_, _) => hintClicked?.Invoke();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppModel.Phase) or nameof(AppModel.StatusText)) Update();
        };
        // The strokes are white or dark depending on the taskbar colour; redraw when the user switches modes.
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Update();
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            lightTaskbar = null;
            Update();
        });
    }

    public void Show() => icon.Visible = true;

    public void ShowHint(string title, string text, Action? clicked = null)
    {
        hintClicked = clicked;
        icon.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.None);
    }

    private void Update()
    {
        var caret = model.Phase switch
        {
            DictationPhase.Recording => AppIcon.Red,
            DictationPhase.Processing => AppIcon.Orange,
            _ => AppIcon.Blue,
        };
        if (caret != currentCaret || icon.Icon == null || lightTaskbar == null)
        {
            currentCaret = caret;
            lightTaskbar ??= AppIcon.TaskbarIsLight();
            var size = Forms.SystemInformation.SmallIconSize.Width;
            var old = icon.Icon;
            icon.Icon = AppIcon.TrayIcon(caret, size, lightTaskbar.Value);
            old?.Dispose();
        }
        var tip = "Voxlet · " + model.StatusText;
        icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void ShowMenu()
    {
        var settings = model.Settings;
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, MinWidth = 260 };
        menu.Items.Add(Info($"Voxlet · {model.StatusText}"));
        menu.Items.Add(Info($"Hold {settings.HotkeyTitle} to speak, release to type"));
        var lastLearned = CorrectionLearner.Shared.LastAutoLearned;
        if (lastLearned.Count > 0)
        {
            var summary = string.Join(", ", lastLearned);
            if (summary.Length > 36) summary = summary[..36] + "…";
            menu.Items.Add(new Separator());
            menu.Items.Add(Item($"Undo learned: {summary}".Replace("_", "__"), () => CorrectionLearner.Shared.UndoLearned(lastLearned), "\uE7A7"));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open Voxlet…", openWindow, "\uE80F"));
        menu.Items.Add(new Separator());

        var languages = Item($"Language: {Languages.Name(settings.Language)}", null, "\uE774");
        foreach (var language in Languages.All)
        {
            var id = language.Id;
            var item = Item(language.Name, () => settings.Language = id);
            item.IsCheckable = true;
            item.IsChecked = id == settings.Language;
            languages.Items.Add(item);
        }
        menu.Items.Add(languages);
        menu.Items.Add(Toggle("Speak Chinese, type English", settings.TranslateToEnglish, on => settings.TranslateToEnglish = on));
        menu.Items.Add(Toggle("AI proofreading", settings.AiProofread, on => settings.AiProofread = on));

        var recent = Item("Recent (click to copy)", null, "\uE81C");
        foreach (var entry in settings.History.Take(10))
        {
            var text = entry.Text;
            var title = text.Length > 40 ? text[..40] + "…" : text;
            var item = Item(title.Replace("_", "__"), () => copyText(text));
            item.ToolTip = text.Length > 40 ? text : null;
            recent.Items.Add(item);
        }
        if (recent.Items.Count == 0) recent.Items.Add(Info("Nothing yet"));
        menu.Items.Add(recent);

        if (!model.MicrophoneReady)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(model.HasMicrophone ? "Microphone not allowed — click to fix" : "No microphone found", MicrophonePrivacy.OpenSettings, "\uE7BA"));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit Voxlet", quit, "\uE7E8"));

        // A context menu only dismisses on outside clicks when its owner is the foreground window.
        menuHost ??= CreateMenuHost();
        menuHost.Show();
        var handle = new WindowInteropHelper(menuHost).Handle;
        Native.SetForegroundWindow(handle);
        menu.PlacementTarget = menuHost;
        menu.Closed += (_, _) => menuHost.Hide();
        menu.IsOpen = true;
    }

    private static Window CreateMenuHost() => new()
    {
        Width = 0,
        Height = 0,
        WindowStyle = WindowStyle.None,
        AllowsTransparency = true,
        Background = Brushes.Transparent,
        ShowInTaskbar = false,
        Topmost = true,
        ShowActivated = true,
        Left = -10000,
        Top = -10000,
    };

    /// <summary>An AI feature switch; turning one on without a saved key opens Settings so the key can be entered.</summary>
    private MenuItem Toggle(string text, bool on, Action<bool> set)
    {
        var item = new MenuItem { Header = text, IsCheckable = true, IsChecked = on };
        item.Click += (_, _) =>
        {
            set(item.IsChecked);
            if (item.IsChecked && !DeepSeek.HasKey) openSettings();
        };
        return item;
    }

    private static MenuItem Info(string text) => new() { Header = text, IsEnabled = false };

    private static MenuItem Item(string text, Action? action, string? glyph = null)
    {
        var item = new MenuItem { Header = text };
        if (glyph != null)
        {
            item.Icon = new TextBlock
            {
                Text = glyph,
                FontFamily = (FontFamily)Application.Current.Resources["IconFont"],
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
        }
        if (action != null) item.Click += (_, _) => action();
        return item;
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        icon.Visible = false;
        icon.Icon?.Dispose();
        icon.Dispose();
        menuHost?.Close();
    }
}
