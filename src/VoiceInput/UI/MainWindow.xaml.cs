using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace VoiceInput.UI;

/// <summary>The regular app window. Closing it keeps dictation running from the notification area.</summary>
public partial class MainWindow : Window
{
    private readonly AppModel model;
    private readonly DispatcherTimer permissionTimer;
    private HomePage? home;
    private HistoryPage? history;
    private VocabularyPage? vocabulary;
    private SettingsPage? settings;

    /// <summary>Set by the app when it is really quitting, so Close doesn't just hide the window.</summary>
    public bool AllowClose { get; set; }

    public event Action? HiddenToTray;

    public MainWindow(AppModel model)
    {
        this.model = model;
        DataContext = model;
        InitializeComponent();
        AppImage.Source = AppIcon.Render(128);
        Icon = AppIcon.Render(256);
        // With the custom title bar, a maximised window overhangs the screen by its frame; pull the content back in.
        StateChanged += (_, _) =>
        {
            var frame = SystemParameters.WindowResizeBorderThickness;
            Root.Margin = WindowState == WindowState.Maximized
                ? new Thickness(frame.Left + 4, frame.Top + 4, frame.Right + 4, frame.Bottom + 4)
                : new Thickness(0);
        };
        model.PropertyChanged += OnModelChanged;
        Navigate(model.Page);
        permissionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        permissionTimer.Tick += (_, _) => model.RefreshPermissions();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) permissionTimer.Start(); else permissionTimer.Stop();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppModel.Page)) Navigate(model.Page);
    }

    public void Navigate(Page page)
    {
        var item = Nav.Items.Cast<ListBoxItem>().First(i => (string)i.Tag == page.ToString());
        if (!Equals(Nav.SelectedItem, item)) Nav.SelectedItem = item;
        PageHost.Content = page switch
        {
            Page.History => history ??= new HistoryPage(model),
            Page.Vocabulary => vocabulary ??= new VocabularyPage(model),
            Page.Settings => settings ??= new SettingsPage(model),
            _ => home ??= new HomePage(model),
        };
    }

    private void OnNavigate(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is ListBoxItem { Tag: string tag } && Enum.TryParse<Page>(tag, out var page)) model.Page = page;
    }

    public void ShowAndActivate()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke();
        }
        base.OnClosing(e);
    }
}
