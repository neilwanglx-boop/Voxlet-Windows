using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using VoiceInput.Core;

namespace VoiceInput.UI;

/// <summary>One dictation in a history list: text, when / where / how long, and copy / delete on hover.</summary>
public partial class HistoryRow : UserControl
{
    private readonly DispatcherTimer copiedTimer = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private bool copied;

    public HistoryRow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Fill();
        MouseEnter += (_, _) => UpdateActions();
        MouseLeave += (_, _) => UpdateActions();
        copiedTimer.Tick += (_, _) =>
        {
            copiedTimer.Stop();
            copied = false;
            CopyGlyph.Text = "\uE8C8";
            UpdateActions();
        };
    }

    private HistoryEntry? Entry => DataContext as HistoryEntry;

    private void Fill()
    {
        if (Entry is not { } entry) return;
        Body.Text = entry.Text;
        // Translated entries keep what was actually said underneath, for comparison.
        Original.Text = string.IsNullOrEmpty(entry.Original) ? "" : "Original: " + entry.Original;
        Original.Visibility = Original.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var parts = new List<string> { Format.Time(entry.Date) };
        if (!string.IsNullOrEmpty(entry.AppName)) parts.Add(entry.AppName);
        var words = TextStats.WordCount(entry.Text);
        parts.Add(words == 1 ? "1 word" : $"{words} words");
        if (entry.Duration > 0) parts.Add($"{entry.Duration:0.0} s spoken");
        Meta.Text = string.Join(" · ", parts);
    }

    private void UpdateActions() => Actions.Opacity = IsMouseOver || copied ? 1 : 0;

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (Entry is not { } entry) return;
        App.Controller?.CopyToClipboard(entry.Text, flash: false);
        copied = true;
        CopyGlyph.Text = "\uE73E";
        UpdateActions();
        copiedTimer.Stop();
        copiedTimer.Start();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (Entry is { } entry) Settings.Shared.DeleteHistory(entry.Id);
    }

    private void OnRemember(object sender, RoutedEventArgs e)
    {
        RememberPanel.Visibility = Visibility.Visible;
        RememberResult.Visibility = Visibility.Collapsed;
        RememberBox.Focus();
    }

    private void OnRememberClose(object sender, RoutedEventArgs e) => CloseRemember();

    private void CloseRemember()
    {
        RememberBox.Clear();
        RememberPanel.Visibility = Visibility.Collapsed;
    }

    private void OnRememberTextChanged(object sender, TextChangedEventArgs e) =>
        RememberHint.Visibility = RememberBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnRememberKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddRemembered();
        else if (e.Key == Key.Escape) CloseRemember();
    }

    private void OnRememberAdd(object sender, RoutedEventArgs e) => AddRemembered();

    private void AddRemembered()
    {
        if (Entry is not { } entry) return;
        RememberResult.Text = CorrectionLearner.Shared.Remember(RememberBox.Text, entry);
        RememberResult.Visibility = Visibility.Visible;
        RememberBox.Clear();
    }
}
