using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using LocalPlayer.Infrastructure;

namespace LocalPlayer.Views;

public partial class HistoryWindow : Window
{
    private readonly ObservableCollection<RecentPlaybackEntry> _entries;
    private readonly ListCollectionView _view;
    public RecentPlaybackEntry? ChosenEntry { get; private set; }
    public bool PlayFromBeginning { get; private set; }
    public event Action<string?>? ClearRequested;

    public HistoryWindow(IEnumerable<RecentPlaybackEntry> entries)
    {
        InitializeComponent();
        _entries = new(entries.OrderByDescending(item => item.LastPlayedUtc));
        _view = new ListCollectionView(_entries) { Filter = MatchSearch };
        HistoryList.ItemsSource = _view;
        HistoryList.SelectedIndex = _view.Count > 0 ? 0 : -1;
        UpdateState();
    }

    private bool MatchSearch(object value) => value is RecentPlaybackEntry item && item.Path.Contains(SearchBox.Text.Trim(), StringComparison.OrdinalIgnoreCase);
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint is not null) SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_view is not null) { _view.Refresh(); UpdateState(); }
    }
    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (_view is not null) UpdateState(); }
    private void UpdateState()
    {
        var item = HistoryList.SelectedItem as RecentPlaybackEntry;
        ContinueButton.IsEnabled = RestartButton.IsEnabled = item?.Exists == true;
        RemoveButton.IsEnabled = item is not null;
        EmptyText.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _entries.Count == 0 ? "暂无播放记录。" : "没有匹配的播放记录。";
        StatusText.Text = item is { Exists: false } ? "文件已移动或不存在，可以移除此条记录。" : $"共 {_entries.Count} 条记录 · 双击或 Enter 继续观看";
    }
    private void Choose(bool fromBeginning)
    {
        if (HistoryList.SelectedItem is not RecentPlaybackEntry { Exists: true } entry) return;
        ChosenEntry = entry;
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
        if (HistoryList.SelectedItem is not RecentPlaybackEntry entry) return;
        ClearRequested?.Invoke(entry.Path);
        _entries.Remove(entry);
        UpdateState();
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ClearRequested?.Invoke(null);
        _entries.Clear();
        UpdateState();
    }
}
