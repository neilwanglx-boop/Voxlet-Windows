using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using VoiceInput.Core;

namespace VoiceInput.UI;

public partial class HistoryPage : UserControl
{
    public sealed record DaySection(string Title, List<HistoryEntry> Entries);

    private readonly AppModel model;

    public HistoryPage(AppModel model)
    {
        this.model = model;
        DataContext = model;
        InitializeComponent();
        model.Settings.History.CollectionChanged += (_, _) => Rebuild();
        Rebuild();
    }

    private void Rebuild()
    {
        var history = model.Settings.History;
        var query = Search.Text.Trim();
        var filtered = query.Length == 0
            ? history.ToList()
            : history.Where(e => e.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                 || (e.Original?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false)).ToList();

        var sections = new List<DaySection>();
        foreach (var entry in filtered)
        {
            var title = Format.Day(entry.Date);
            if (sections.Count > 0 && sections[^1].Title == title) sections[^1].Entries.Add(entry);
            else sections.Add(new DaySection(title, new List<HistoryEntry> { entry }));
        }
        Days.ItemsSource = sections;

        Empty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = history.Count == 0 ? "No history yet" : $"Nothing matches “{query}”";
        EmptyDetail.Text = history.Count == 0 ? "Hold the shortcut and speak; everything you say is saved here." : "Try a different search.";
        ClearAll.IsEnabled = history.Count > 0;
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => Rebuild();

    private void OnClearAll(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!, "This can't be undone. Your stats are kept.", "Clear all history?",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) model.Settings.ClearHistory();
    }
}
