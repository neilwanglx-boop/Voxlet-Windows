using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VoiceInput.Core;

namespace VoiceInput.UI;

public partial class SettingsPage : UserControl
{
    private readonly AppModel model;
    private bool updating;
    /// <summary>Outcome of the last save / test / delete, shown under the key until the next one.</summary>
    private string? keyMessage;
    private string? dashKeyMessage;
    private string? dashModelMessage;
    private const string AutoModelDisplay = "Auto (latest)";

    public SettingsPage(AppModel model)
    {
        this.model = model;
        DataContext = model;
        InitializeComponent();
        LanguageBox.ItemsSource = Languages.All;
        HotkeyBox.ItemsSource = Hotkeys.All.Select(Hotkeys.Title).ToList();
        ToneBox.ItemsSource = EnglishTones.All.Select(EnglishTones.Title).ToList();
        ServiceBox.ItemsSource = AiServices.All.Select(AiServices.Title).ToList();
        ThemeBox.ItemsSource = AppThemes.All.Select(AppThemes.Title).ToList();
        ModelBox.ItemsSource = SpeechModel.All.Select(m => $"{m.Title} ({m.Tagline})").ToList();
        AboutIcon.Source = AppIcon.Render(64);
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = $"Voxlet {version?.ToString(3) ?? "dev"}";

        model.PropertyChanged += (_, _) => Refresh();
        model.Store.PropertyChanged += (_, _) => Refresh();
        model.Settings.PropertyChanged += (_, _) => Refresh();
        model.Settings.History.CollectionChanged += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => { if (IsVisible) Refresh(); };
        Refresh();
    }

    private void Refresh()
    {
        updating = true;
        var settings = model.Settings;
        LanguageBox.SelectedValue = settings.Language;
        HotkeyBox.SelectedIndex = Array.IndexOf(Hotkeys.All, settings.Hotkey);
        HotkeyNote.Text = settings.Hotkey switch
        {
            HotkeyChoice.CapsLock => "Hold Caps Lock to speak; it no longer toggles capitals",
            HotkeyChoice.RightCtrl => "Hold the right Ctrl key to speak",
            _ => "Hold the right Alt key to speak; the left Alt works as usual",
        };
        ModelStatusText.Text = model.ModelStatusText;
        FillersToggle.IsChecked = settings.RemoveFillers;
        ProofreadToggle.IsChecked = settings.AiProofread;
        TranslateToggle.IsChecked = settings.TranslateToEnglish;
        ToneBox.SelectedIndex = Array.IndexOf(EnglishTones.All, settings.EnglishTone);
        ServiceBox.SelectedIndex = Array.IndexOf(AiServices.All, settings.AiService);
        var service = AiServices.Title(settings.AiService);
        ServiceNote.Text = settings.AiService == AiService.Grok
            ? "Requires a connection to the xAI API."
            : "Requires a connection to the DeepSeek API.";
        AiPrivacyNote.Text = $"These features send recognised text and relevant vocabulary to {service}. " +
                             "That service applies its own privacy policy and usage charges.";
        PrivacyNote.Text = model.Model.IsCloud
            ? $"Cloud speech recognition is active: recorded audio is uploaded to Alibaba Cloud DashScope ({DashScopeAsr.ModelName}). " +
              $"With AI proofreading or English output on, recognised text is sent to {service}. Switch back to a local model any time for 100% offline audio."
            : "Speech is recognised entirely on this PC and audio is never uploaded. With AI proofreading or English output on, " +
              $"the recognised text is sent to {service}. History is stored only on this PC.";
        ThemeBox.SelectedIndex = Array.IndexOf(AppThemes.All, settings.Theme);
        if (!TypingSpeedBox.IsKeyboardFocused) TypingSpeedBox.Text = settings.TypingSpeed.ToString();
        TypingSpeedNote.Text = $"Characters (or English words) per minute when you type; most people manage 40–60. " +
                               $"Home's “Time saved” uses it: {Format.Duration(settings.SavedSeconds)} so far.";
        RefreshKey();
        RefreshDashKey();
        RefreshDashModel();
        StartupToggle.IsChecked = LaunchAtLogin.IsEnabled;
        StartupNote.Text = LaunchAtLogin.DisabledBySystem
            ? "Turned off in Task Manager → Startup apps; switching this on re-enables it"
            : "Waits in the background after you sign in, without opening a window";

        // Model rows
        var store = model.Store;
        var isCloud = model.Model.IsCloud;
        var downloaded = model.ModelDownloaded;
        var downloading = store.Progress != null;
        ModelBox.SelectedIndex = Array.IndexOf(SpeechModel.All, model.Model);
        ModelBox.IsEnabled = !downloading;
        EngineCaption.Text = isCloud
            ? $"Engine: Alibaba DashScope · {DashScopeAsr.ModelName} (cloud API; ~70 MB RAM)"
            : $"Engine: {model.Model.Title} (runs offline; audio is never uploaded)";
        ModelFooter.Text = isCloud
            ? "Create an API key at bailian.console.aliyun.com (Alibaba Cloud Model Studio / DashScope). Switching to Cloud unloads any local ASR model from RAM."
            : model.Model.ArchiveOnly
                ? $"From the {model.Model.Repository} model archive on GitHub, unpacked into %LOCALAPPDATA%\\Voxlet\\Models. Recognition runs entirely on this PC."
                : $"From {model.Model.Repository} on Hugging Face. Files are verified after download and kept in %LOCALAPPDATA%\\Voxlet\\Models. Recognition runs entirely on this PC.";
        OpenModelsButton.Visibility = isCloud ? Visibility.Collapsed : Visibility.Visible;
        DashScopeModelCard.Visibility = isCloud ? Visibility.Visible : Visibility.Collapsed;
        DashScopeKeyCard.Visibility = isCloud ? Visibility.Visible : Visibility.Collapsed;
        ModelTitle.Text = model.Model.Title;
        ModelDetail.Text = $"{model.Model.SizeText} · {model.Model.Detail}";
        ModelError.Text = store.Error ?? (model.ModelStatus == ModelStatus.Failed ? model.ModelStatusText : "");
        ModelError.Visibility = ModelError.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelIcon.Text = isCloud ? (downloaded ? "\uE930" : "\uE753") : (downloaded ? "\uE930" : "\uE896");
        ModelIcon.Foreground = (Brush)FindResource(downloaded ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush");
        ModelProgress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        ModelPercent.Visibility = ModelProgress.Visibility;
        ModelProgress.Value = store.Progress ?? 0;
        ModelPercent.Text = downloading ? $"{(int)(store.Progress!.Value * 100)}%" : "";
        ModelInUse.Visibility = downloaded && !downloading ? Visibility.Visible : Visibility.Collapsed;
        ModelInUse.Text = model.ModelReady ? "In use" : model.ModelStatus == ModelStatus.Preparing ? "Loading…" : isCloud ? "Ready" : "Downloaded";
        ModelAction.Visibility = isCloud || (downloaded && !downloading && model.ModelStatus != ModelStatus.Failed) ? Visibility.Collapsed : Visibility.Visible;
        ModelAction.Content = downloading ? "Cancel" : downloaded ? "Retry" : "Download";
        ModelAction.Style = (Style)FindResource(downloading ? "DefaultButtonStyle" : "AccentButtonStyle");
        ModelDelete.Visibility = !isCloud && downloaded && !downloading ? Visibility.Visible : Visibility.Collapsed;
        ModelDelete.ToolTip = $"Delete the model files to free {model.Model.SizeText}";

        // Microphone row
        MicIcon.Text = model.MicrophoneReady ? "\uE930" : "\uE7BA";
        MicIcon.Foreground = (Brush)FindResource(model.MicrophoneReady ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        MicDetail.Text = !model.HasMicrophone ? "No microphone found" : model.MicrophoneAllowed
            ? "Used to hear you (Windows Settings → Privacy & security → Microphone)"
            : "Turn on “Let desktop apps access your microphone” in Windows Settings → Privacy & security → Microphone";
        MicState.Text = model.MicrophoneReady ? "Allowed" : "";
        MicButton.Visibility = model.HasMicrophone && !model.MicrophoneAllowed ? Visibility.Visible : Visibility.Collapsed;

        ClearHistory.IsEnabled = settings.History.Count > 0;
        updating = false;
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && LanguageBox.SelectedValue is string id) model.Settings.Language = id;
    }

    private void OnHotkeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && HotkeyBox.SelectedIndex >= 0) model.Settings.Hotkey = Hotkeys.All[HotkeyBox.SelectedIndex];
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && ModelBox.SelectedIndex >= 0) model.Settings.Model = SpeechModel.All[ModelBox.SelectedIndex];
    }

    private void OnFillersChanged(object sender, RoutedEventArgs e) => model.Settings.RemoveFillers = FillersToggle.IsChecked == true;

    // ---- AI (DeepSeek or Grok) ----

    private void OnServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || ServiceBox.SelectedIndex < 0) return;
        keyMessage = null;
        model.Settings.AiService = AiServices.All[ServiceBox.SelectedIndex];
    }

    private void OnProofreadChanged(object sender, RoutedEventArgs e) => model.Settings.AiProofread = ProofreadToggle.IsChecked == true;

    private void OnTranslateChanged(object sender, RoutedEventArgs e) => model.Settings.TranslateToEnglish = TranslateToggle.IsChecked == true;

    private void OnToneChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && ToneBox.SelectedIndex >= 0) model.Settings.EnglishTone = EnglishTones.All[ToneBox.SelectedIndex];
    }

    /// <summary>Shows either the entry box or the saved key's last four characters, plus what the features need.</summary>
    private void RefreshKey()
    {
        var hint = DeepSeek.SavedKeyHint;
        var saved = hint != null;
        KeyBox.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        SaveKeyButton.Visibility = KeyBox.Visibility;
        KeyHint.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        TestKeyButton.Visibility = KeyHint.Visibility;
        DeleteKeyButton.Visibility = KeyHint.Visibility;
        KeyHint.Text = saved ? "Saved " + hint : "";
        KeyTitle.Text = $"{DeepSeek.Current.Name} API key";
        var site = AiServices.KeySite(model.Settings.AiService);
        var wanted = model.Settings.AiProofread || model.Settings.TranslateToEnglish;
        KeyStatus.Text = keyMessage ?? (saved
            ? "Stored in Windows Credential Manager, never as plain text"
            : wanted
                ? $"No key yet, so AI proofreading and English output won't work. Create a key at {site} and paste it on the right."
                : $"Create a key at {site} and paste it on the right. It is stored in Windows Credential Manager.");
        KeyStatus.Foreground = (Brush)FindResource(!saved && wanted && keyMessage == null ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
    }

    private void OnKeyTyped(object sender, RoutedEventArgs e) => SaveKeyButton.IsEnabled = KeyBox.Password.Trim().Length >= 10;

    private async void OnSaveKey(object sender, RoutedEventArgs e)
    {
        try
        {
            DeepSeek.SaveKey(KeyBox.Password);
        }
        catch (Exception ex)
        {
            keyMessage = "Couldn't save: " + ex.Message;
            RefreshKey();
            return;
        }
        KeyBox.Clear();
        await TestKeyAsync();
    }

    private async void OnTestKey(object sender, RoutedEventArgs e) => await TestKeyAsync();

    /// <summary>Translates one short sentence, which checks the key, the network and the account in one go.</summary>
    private async System.Threading.Tasks.Task TestKeyAsync()
    {
        keyMessage = "Testing the connection…";
        RefreshKey();
        TestKeyButton.IsEnabled = false;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var english = await DeepSeek.TranslateAsync("你好，这是一条测试消息，收到请回复。", EnglishTone.Workplace, null, Array.Empty<string>());
            keyMessage = $"Connected ({clock.Elapsed.TotalSeconds:0.0} s): {english}";
        }
        catch (Exception ex)
        {
            keyMessage = ex.Message;
        }
        finally
        {
            TestKeyButton.IsEnabled = true;
        }
        RefreshKey();
    }

    private void OnDeleteKey(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!, "AI proofreading and English output stop working until you add a key again.", $"Delete the {DeepSeek.Current.Name} API key?",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        DeepSeek.DeleteKey();
        keyMessage = null;
        RefreshKey();
    }

    // ---- Alibaba DashScope Cloud ASR model & key ----

    private void RefreshDashModel()
    {
        var configured = model.Settings.DashScopeModel;
        DashScopeAsr.ApplySettings(configured, model.Settings.DashScopeKnownModels);
        var items = new System.Collections.Generic.List<string> { AutoModelDisplay };
        foreach (var id in DashScopeAsr.KnownModels)
        {
            if (!items.Contains(id, StringComparer.OrdinalIgnoreCase)) items.Add(id);
        }
        var isAuto = string.Equals(configured, DashScopeAsr.AutoModel, StringComparison.OrdinalIgnoreCase);
        if (!isAuto && !items.Contains(configured, StringComparer.OrdinalIgnoreCase)) items.Add(configured);
        DashModelBox.ItemsSource = items;
        if (!DashModelBox.IsKeyboardFocusWithin)
        {
            DashModelBox.Text = isAuto ? AutoModelDisplay : configured;
        }
        RefreshDashModelsButton.IsEnabled = DashScopeAsr.HasKey;
        DashModelStatus.Text = dashModelMessage ?? (isAuto
            ? $"Auto-using latest verified model: {DashScopeAsr.ModelName} (falls back to {DashScopeAsr.DefaultModelName} on error). Pick or type any model ID."
            : $"Using {DashScopeAsr.ModelName} (falls back to {DashScopeAsr.DefaultModelName} on error). Pick another or choose Auto (latest).");
    }

    private void OnDashModelSelected(object sender, SelectionChangedEventArgs e)
    {
        if (updating || DashModelBox.SelectedItem is not string chosen) return;
        CommitDashModel(chosen);
    }

    private void OnDashModelKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) CommitDashModel(DashModelBox.Text);
    }

    private void OnDashModelCommit(object sender, RoutedEventArgs e)
    {
        if (!updating) CommitDashModel(DashModelBox.Text);
    }

    private void CommitDashModel(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        var value = trimmed.Length == 0 || string.Equals(trimmed, AutoModelDisplay, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, DashScopeAsr.AutoModel, StringComparison.OrdinalIgnoreCase)
            ? DashScopeAsr.AutoModel
            : trimmed;
        dashModelMessage = null;
        model.Settings.DashScopeModel = value;
        Refresh();
    }

    private async void OnRefreshDashModels(object sender, RoutedEventArgs e)
    {
        if (!DashScopeAsr.HasKey) return;
        dashModelMessage = "Checking Alibaba DashScope for latest compatible ASR models…";
        RefreshDashModel();
        RefreshDashModelsButton.IsEnabled = false;
        try
        {
            var result = App.Controller != null
                ? await App.Controller.RefreshCloudModelsAsync()
                : await DashScopeAsr.DiscoverModelsAsync();
            dashModelMessage = result.VerifiedModels.Count > 0
                ? $"Found {result.VerifiedModels.Count} verified ASR models ({result.TotalOnlineCount} total online) · Latest: {result.LatestModel}"
                : (result.Error ?? "No compatible ASR models found");
        }
        catch (Exception ex)
        {
            dashModelMessage = "Refresh failed: " + ex.Message;
        }
        finally
        {
            RefreshDashModelsButton.IsEnabled = DashScopeAsr.HasKey;
        }
        Refresh();
    }

    private void RefreshDashKey()
    {
        var hint = DashScopeAsr.SavedKeyHint;
        var saved = hint != null;
        DashKeyBox.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        SaveDashKeyButton.Visibility = DashKeyBox.Visibility;
        DashKeyHint.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        TestDashKeyButton.Visibility = DashKeyHint.Visibility;
        DeleteDashKeyButton.Visibility = DashKeyHint.Visibility;
        DashKeyHint.Text = saved ? "Saved " + hint : "";
        DashKeyStatus.Text = dashKeyMessage ?? (saved
            ? "Stored in Windows Credential Manager (Voxlet/Windows/DashScope), never as plain text"
            : "Create a key at bailian.console.aliyun.com and paste it on the right.");
        DashKeyStatus.Foreground = (Brush)FindResource(!saved && model.Model.IsCloud && dashKeyMessage == null ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
    }

    private void OnDashKeyTyped(object sender, RoutedEventArgs e) => SaveDashKeyButton.IsEnabled = DashKeyBox.Password.Trim().Length >= 10;

    private async void OnSaveDashKey(object sender, RoutedEventArgs e)
    {
        try
        {
            DashScopeAsr.SaveKey(DashKeyBox.Password);
        }
        catch (Exception ex)
        {
            dashKeyMessage = "Couldn't save: " + ex.Message;
            RefreshDashKey();
            return;
        }
        DashKeyBox.Clear();
        App.Controller?.RefreshCloudModel();
        await TestDashKeyAsync();
    }

    private async void OnTestDashKey(object sender, RoutedEventArgs e) => await TestDashKeyAsync();

    private async System.Threading.Tasks.Task TestDashKeyAsync()
    {
        dashKeyMessage = "Testing Alibaba DashScope connection…";
        RefreshDashKey();
        TestDashKeyButton.IsEnabled = false;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var testedModel = await DashScopeAsr.TestConnectionAsync();
            dashKeyMessage = $"Connected to {testedModel} ({clock.Elapsed.TotalSeconds:0.0} s) — ready to dictate";
        }
        catch (Exception ex)
        {
            dashKeyMessage = ex.Message;
        }
        finally
        {
            TestDashKeyButton.IsEnabled = true;
        }
        RefreshDashKey();
    }

    private void OnDeleteDashKey(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!, "Qwen3-ASR Cloud stops working until you add a key again.", "Delete the Alibaba DashScope API key?",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        DashScopeAsr.DeleteKey();
        dashKeyMessage = null;
        App.Controller?.RefreshCloudModel();
        RefreshDashKey();
    }

    private void OnTypingSpeedKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) CommitTypingSpeed();
    }

    private void OnTypingSpeedCommit(object sender, RoutedEventArgs e) => CommitTypingSpeed();

    /// <summary>Takes a whole number within range; anything else puts the current value back.</summary>
    private void CommitTypingSpeed()
    {
        if (int.TryParse(TypingSpeedBox.Text.Trim(), out var speed)) model.Settings.TypingSpeed = speed;
        TypingSpeedBox.Text = model.Settings.TypingSpeed.ToString();
        Refresh();
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && ThemeBox.SelectedIndex >= 0) model.Settings.Theme = AppThemes.All[ThemeBox.SelectedIndex];
    }

    private void OnStartupChanged(object sender, RoutedEventArgs e)
    {
        try
        {
            LaunchAtLogin.Set(StartupToggle.IsChecked == true);
        }
        catch (Exception ex)
        {
            StartupNote.Text = "Couldn't change this: " + ex.Message;
        }
        Refresh();
    }

    private void OnModelAction(object sender, RoutedEventArgs e) => App.Controller?.DownloadOrRetryModel();

    private void OnDeleteModel(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!, $"This frees {model.Model.SizeText}. To use this model again you will need to download it again.", "Delete the speech model?",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) App.Controller?.DeleteModel();
    }

    private void OnOpenModels(object sender, RoutedEventArgs e)
    {
        System.IO.Directory.CreateDirectory(ModelStore.Root);
        Shell.Open(ModelStore.Root);
    }

    private void OnMicSettings(object sender, RoutedEventArgs e) => MicrophonePrivacy.OpenSettings();

    private void OnOpenData(object sender, RoutedEventArgs e)
    {
        System.IO.Directory.CreateDirectory(Settings.DataDirectory);
        Shell.Open(Settings.DataDirectory);
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!, "This can't be undone. Your stats are kept.", "Clear all history?",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) model.Settings.ClearHistory();
    }
}
