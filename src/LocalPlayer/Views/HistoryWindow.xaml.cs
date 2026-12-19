using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LocalPlayer.Infrastructure;

namespace LocalPlayer.Views;

public partial class HistoryWindow : Window
{
    private readonly ObservableCollection<HistoryRow> _entries;
    private readonly ListCollectionView _view;
    private readonly CancellationTokenSource _stop = new();
    public RecentPlaybackEntry? ChosenEntry { get; private set; }
    public bool PlayFromBeginning { get; private set; }
    public event Action<string?>? ClearRequested;

    public HistoryWindow(IEnumerable<RecentPlaybackEntry> entries)
    {
        InitializeComponent();
        _entries = new(entries.OrderByDescending(item => item.LastPlayedUtc).Select(entry => new HistoryRow(entry)));
        _view = new ListCollectionView(_entries) { Filter = MatchSearch };
        HistoryList.ItemsSource = _view;
        HistoryList.SelectedIndex = _view.Count > 0 ? 0 : -1;
        UpdateState();
        Closed += (_, _) => { _stop.Cancel(); _stop.Dispose(); };
        _ = ProbeHistoryAsync(_entries.ToArray(), _stop.Token);
    }

    // Bound concurrency so a slow share does not block the dispatcher or all later rows.
    private async Task ProbeHistoryAsync(HistoryRow[] rows, CancellationToken token)
    {
        try
        {
            await Parallel.ForEachAsync(rows, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = token,
                TaskScheduler = TaskScheduler.Default
            }, async (row, cancellation) =>
            {
                var available = File.Exists(row.Entry.Path);
                cancellation.ThrowIfCancellationRequested();
                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !_entries.Contains(row)) return;
                    row.SetAvailability(available);
                    if (ReferenceEquals(HistoryList.SelectedItem, row)) UpdateState();
                }, DispatcherPriority.Background, cancellation);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private bool MatchSearch(object value) => value is HistoryRow row && row.Entry.Path.Contains(SearchBox.Text.Trim(), StringComparison.OrdinalIgnoreCase);
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint is not null) SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_view is not null) { _view.Refresh(); UpdateState(); }
    }
    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (_view is not null) UpdateState(); }
    private void UpdateState()
    {
        var item = HistoryList.SelectedItem as HistoryRow;
        ContinueButton.IsEnabled = RestartButton.IsEnabled = item?.IsAvailable == true;
        RemoveButton.IsEnabled = item is not null;
        EmptyText.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _entries.Count == 0 ? "暂无播放记录。" : "没有匹配的播放记录。";
        StatusText.Text = item switch
        {
            { IsAvailable: null } => "正在检查文件是否可用…",
            { IsAvailable: false } => "文件暂不可用，可以移除此条记录。",
            _ => $"共 {_entries.Count} 条记录 · 双击或 Enter 继续观看"
        };
    }
    private void Choose(bool fromBeginning)
    {
        if (HistoryList.SelectedItem is not HistoryRow { IsAvailable: true } row) return;
        ChosenEntry = row.Entry;
        PlayFromBeginning = fromBeginning;
        DialogResult = true;
    }
    private void Continue_Click(object sender, RoutedEventArgs e) => Choose(false);
    private void Restart_Click(object sender, RoutedEventArgs e) => Choose(true);
    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(HistoryList, e.OriginalSource as DependencyObject) is ListBoxItem) Choose(false);
    }
    private void HistoryList_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { Choose(false); e.Handled = true; } }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryRow row) return;
        ClearRequested?.Invoke(row.Entry.Path);
        _entries.Remove(row);
        UpdateState();
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ClearRequested?.Invoke(null);
        _stop.Cancel();
        _entries.Clear();
        UpdateState();
    }

    private sealed class HistoryRow(RecentPlaybackEntry entry) : INotifyPropertyChanged
    {
        public RecentPlaybackEntry Entry { get; } = entry;
        public bool? IsAvailable { get; private set; }
        public string Details => IsAvailable switch
        {
            null => Entry.Details + " · 检查中…",
            false => Entry.Details + " · 暂不可用",
            true => Entry.Details
        };
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetAvailability(bool available)
        {
            IsAvailable = available;
            PropertyChanged?.Invoke(this, new(nameof(Details)));
        }
    }
}
