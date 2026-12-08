using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using VoiceInput.Core;

namespace VoiceInput.UI;

public partial class VocabularyPage : UserControl
{
    public sealed class Row : INotifyPropertyChanged
    {
        private string from = "";
        private string to = "";

        public event PropertyChangedEventHandler? PropertyChanged;

        public string From
        {
            get => from;
            set { from = value; Changed(); }
        }

        public string To
        {
            get => to;
            set { to = value; Changed(); }
        }

        /// <summary>The stored form, or null while the right-hand side is still empty.</summary>
        public string? Line
        {
            get
            {
                var target = to.Trim();
                if (target.Length == 0) return null;
                var source = from.Trim();
                return source.Length == 0 ? target : $"{source} → {target}";
            }
        }

        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly AppModel model;
    private readonly CorrectionLearner learner = CorrectionLearner.Shared;
    private readonly ObservableCollection<Row> rows = new();
    private readonly ObservableCollection<Row> learnedRows = new();
    /// <summary>Filling the controls from the settings, not the user changing them.</summary>
    private bool loading;

    public VocabularyPage(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        Rows.ItemsSource = rows;
        LearnedRows.ItemsSource = learnedRows;
        rows.CollectionChanged += (_, _) => Save();
        learnedRows.CollectionChanged += (_, _) => Save();
        LoadRows();

        loading = true;
        ModeBox.ItemsSource = LearningModes.All.Select(LearningModes.Title).ToList();
        ModeBox.SelectedIndex = System.Array.IndexOf(LearningModes.All, model.Settings.LearningMode);
        ThresholdBox.ItemsSource = new[] { "1 time", "2 times", "3 times" };
        ThresholdBox.SelectedIndex = model.Settings.LearningThreshold - 1;
        loading = false;
        ThresholdBox.IsEnabled = model.Settings.LearningMode == LearningMode.Automatic;

        // Learning adds lines while this page is alive; without this, the next edit here would write the old list back.
        model.Settings.PropertyChanged += OnSettingsChanged;
        learner.Changed += RefreshLearning;
        RefreshLearning();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.Vocabulary) && !AllLines().SequenceEqual(model.Settings.Vocabulary)) LoadRows();
    }

    private System.Collections.Generic.IEnumerable<string> AllLines() => rows.Concat(learnedRows).Select(r => r.Line).OfType<string>();

    private void LoadRows()
    {
        loading = true;
        rows.Clear();
        learnedRows.Clear();
        foreach (var line in model.Settings.Vocabulary)
        {
            var (from, to) = Vocabulary.Split(line);
            Add(new Row { From = from, To = to }, learner.IsLearned(line) ? learnedRows : rows);
        }
        loading = false;
        UpdateEmpty();
        UpdateResult();
    }

    private void Add(Row row, ObservableCollection<Row> list)
    {
        row.PropertyChanged += (_, _) => Save();
        list.Add(row);
    }

    private void Save()
    {
        if (loading) return;
        model.Settings.Vocabulary = AllLines().ToList();
        UpdateEmpty();
        UpdateResult();
    }

    private void UpdateEmpty()
    {
        NoRows.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LearnedSection.Visibility = learnedRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAdd(object sender, RoutedEventArgs e) => Add(new Row(), rows);

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Row row }) return;
        if (row.Line is { } line) learner.LineRemoved(line);
        rows.Remove(row);
        learnedRows.Remove(row);
    }

    private void OnSampleChanged(object sender, TextChangedEventArgs e) => UpdateResult();

    private void UpdateResult()
    {
        SampleHint.Visibility = Sample.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultPanel.Visibility = Sample.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Result.Text = new Vocabulary(model.Settings.Vocabulary).Apply(Sample.Text);
    }

    // ---- Learning ----

    private void RefreshLearning()
    {
        PendingList.ItemsSource = learner.Pending.ToList();
        PendingCard.Visibility = learner.Pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LogList.ItemsSource = learner.Log.ToList();
        NoLog.Visibility = learner.Log.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearLog.Visibility = learner.Log.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || ModeBox.SelectedIndex < 0) return;
        model.Settings.LearningMode = LearningModes.All[ModeBox.SelectedIndex];
        ThresholdBox.IsEnabled = model.Settings.LearningMode == LearningMode.Automatic;
    }

    private void OnThresholdChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loading && ThresholdBox.SelectedIndex >= 0) model.Settings.LearningThreshold = ThresholdBox.SelectedIndex + 1;
    }

    private void OnAddPending(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PendingCorrection entry }) learner.AddPending(entry);
    }

    private void OnIgnorePending(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PendingCorrection entry }) learner.IgnorePending(entry);
    }

    private void OnClearLog(object sender, RoutedEventArgs e) => learner.ClearLog();
}
