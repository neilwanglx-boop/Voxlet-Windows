using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using VoiceInput.Core;

namespace VoiceInput.UI;

public partial class HomePage : UserControl
{
    private readonly AppModel model;

    public HomePage(AppModel model)
    {
        this.model = model;
        DataContext = model;
        InitializeComponent();
        Eyebrow.Text = Tracked("YOUR VOICE, IN WRITING");
        model.PropertyChanged += (_, _) => UpdateSetup();
        model.Store.PropertyChanged += (_, _) => UpdateSetup();
        model.Settings.PropertyChanged += OnSettingsChanged;
        model.Settings.History.CollectionChanged += (_, _) => UpdateRecent();
        UpdateSetup();
        UpdateStats();
        UpdateRecent();
        UpdateHotkeyText();
    }

    /// <summary>WPF has no letter spacing, so small caps labels get thin spaces between the letters.</summary>
    private static string Tracked(string text) => string.Join(((char)0x2009).ToString(), text.ToCharArray());

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateStats();
        if (e.PropertyName == nameof(Settings.Hotkey)) UpdateHotkeyText();
    }

    private void UpdateSetup()
    {
        SetupCard.Visibility = model.NeedsSetup ? Visibility.Visible : Visibility.Collapsed;

        var progress = model.Store.Progress;
        var downloaded = model.ModelDownloaded;
        ModelIcon.Text = model.ModelReady ? "\uE930" : "\uE896";
        ModelIcon.Foreground = (System.Windows.Media.Brush)FindResource(model.ModelReady ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        ModelDetail.Text = model.Store.Error ?? $"{model.Model.Title} · {model.Model.SizeText}. Download it once and it works offline; speech never leaves this PC.";
        ModelProgress.Visibility = progress != null ? Visibility.Visible : Visibility.Collapsed;
        ModelProgress.Value = progress ?? 0;
        ModelState.Text = progress != null ? $"{(int)(progress * 100)}%" : model.ModelReady ? "Ready" : downloaded ? model.ModelStatusText : "";
        ModelButton.Visibility = model.ModelReady || (downloaded && progress == null && model.ModelStatus == ModelStatus.Preparing)
            ? Visibility.Collapsed : Visibility.Visible;
        ModelButton.Content = progress != null ? "Cancel" : model.ModelStatus == ModelStatus.Failed && downloaded ? "Retry" : $"Download ({model.Model.SizeText})";
        ModelButton.Style = (Style)FindResource(progress != null ? "DefaultButtonStyle" : "AccentButtonStyle");

        MicIcon.Text = model.MicrophoneReady ? "\uE930" : "\uE720";
        MicIcon.Foreground = (System.Windows.Media.Brush)FindResource(model.MicrophoneReady ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        MicDetail.Text = !model.HasMicrophone
            ? "No microphone found. Plug in a headset or microphone and this updates by itself."
            : "Used to hear you. Your voice is recognised on this PC and never uploaded.";
        MicState.Text = model.MicrophoneReady ? "Allowed" : "";
        MicButton.Visibility = model.HasMicrophone && !model.MicrophoneAllowed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStats()
    {
        var settings = model.Settings;
        SetStat(WordsValue, Format.Number(settings.TotalWords), null);
        SetStat(SessionsValue, Format.Number(settings.TotalSessions), null);
        var (amount, unit) = Format.DurationParts(settings.SavedSeconds);
        SetStat(SavedValue, amount, unit);
        if (settings.TotalSeconds > 1) SetStat(SpeedValue, ((int)(settings.TotalWords / settings.TotalSeconds * 60)).ToString(), "wpm");
        else SetStat(SpeedValue, "—", null);
    }

    /// <summary>A big number with its unit set smaller, so "123 wpm" fits a quarter-width card.</summary>
    private static void SetStat(TextBlock target, string value, string? unit)
    {
        target.Inlines.Clear();
        target.Inlines.Add(new System.Windows.Documents.Run(value));
        if (unit != null) target.Inlines.Add(new System.Windows.Documents.Run(" " + unit) { FontSize = 16, FontWeight = FontWeights.SemiBold });
    }

    private void UpdateRecent()
    {
        var recent = model.Settings.History.Take(4).ToList();
        Recent.ItemsSource = recent;
        NoRecent.Visibility = recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SeeAll.Visibility = recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateHotkeyText()
    {
        var key = model.Settings.HotkeyTitle;
        Subtitle.Text = $"Hold {key} and talk. Let go, and your words are typed wherever the cursor is.";
        PracticeHint.Text = $"Click here, then hold {key} and say something…";
    }

    private void OnPracticeChanged(object sender, TextChangedEventArgs e)
    {
        var empty = Practice.Text.Length == 0;
        PracticeHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearPractice.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        PracticeNote.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClearPractice(object sender, RoutedEventArgs e) => Practice.Clear();

    private void OnSeeAll(object sender, RoutedEventArgs e) => model.Page = Page.History;

    private void OnModelButton(object sender, RoutedEventArgs e) => App.Controller?.DownloadOrRetryModel();

    private void OnMicButton(object sender, RoutedEventArgs e) => MicrophonePrivacy.OpenSettings();
}
