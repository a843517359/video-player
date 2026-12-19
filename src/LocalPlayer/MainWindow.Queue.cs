using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using LocalPlayer.Infrastructure;
using LocalPlayer.Views;
using Microsoft.Win32;

namespace LocalPlayer;

public partial class MainWindow
{
    private ListCollectionView? _queueView;
    private QueueWindow? _queueWindow;
    private bool _initializingQueue;
    private CancellationTokenSource? _folderQueueScan;
    private Func<string, CancellationToken, Task<IReadOnlyList<string>>> _folderQueueReader = (folder, token) =>
        Task.Run(() => MediaFiles.InFolder(folder, token), token);

    private void InitializeQueueFeatures()
    {
        _preferences.Value.NormalizeQueuePreferences();
        _queueView = new ListCollectionView(_queue)
        {
            Filter = value => value is QueueEntry item && item.Path.Contains(QueueTools.SearchText, StringComparison.OrdinalIgnoreCase)
        };
        QueueList.ItemsSource = _queueView;
        AttachQueueDragSorting(QueueList);
        QueueTools.SetRestoreQueueState(_preferences.Value.RestoreQueueOnStartup);
        if (_preferences.Value.RestoreQueueOnStartup)
        {
            // Offline/removable devices must not turn restoration into a destructive queue edit.
            var restored = _preferences.Value.QueuePaths.ToArray();
            _initializingQueue = true;
            try { SetQueue(restored); }
            finally { _initializingQueue = false; }
            if (restored.Length > 0)
            {
                var unavailable = _queue.Count(item => !item.IsAvailable);
                StatusText.Text = _queueAvailability is not null ? $"已恢复 {restored.Length} 条队列记录 · 正在后台检查文件"
                    : unavailable > 0 ? $"已恢复 {restored.Length} 条队列记录 · {unavailable} 条暂不可用，记录已保留"
                    : $"已恢复 {restored.Length} 个视频的播放队列，选择后即可播放";
            }
        }
        _history.Migrate();
        RefreshQueueEmptyState();
    }

    // Called once after a batch edit, including the existing SetQueue path.
    private void QueueChanged()
    {
        CancelPendingFolderQueueScan();
        if (_queue.Count == 0)
        {
            _navigator.Reset(null);
            _queueAvailability?.Cancel();
            _queueAvailability = null;
        }
        QueueCount.Text = _queue.Count.ToString(CultureInfo.InvariantCulture);
        _preferences.Value.QueuePaths = _queue.Take(PlayerPreferences.MaxRestoredQueueEntries).Select(item => item.Path).ToList();
        QueueCount.ToolTip = RestoreLimitNotice();
        MarkQueuePlaying();
        RefreshQueueEmptyState();
        if (_ready && !_initializingQueue) _ = SaveInBackgroundAsync();
    }

    private string? RestoreLimitNotice() =>
        _preferences.Value.RestoreQueueOnStartup && _queue.Count > PlayerPreferences.MaxRestoredQueueEntries
            ? $"启动时仅恢复前 {PlayerPreferences.MaxRestoredQueueEntries} 条，保存播放列表可保留全部视频" : null;

    private void ShowQueueStatus(string message)
    {
        if (RestoreLimitNotice() is { } notice) message += " · " + notice;
        StatusText.Text = message;
        _queueWindow?.ShowStatus(message);
    }

    private void CancelPendingFolderQueueScan()
    {
        _mediaOpen.CancelPending();
        CancelQueueNavigation();
        var pending = _folderQueueScan;
        _folderQueueScan = null;
        pending?.Cancel();
    }

    internal async Task ScanFolderQueueAsync(string folder, string expectedPath)
    {
        CancelPendingFolderQueueScan();
        var pending = new CancellationTokenSource();
        _folderQueueScan = pending;
        List<QueueEntry> rows = [];
        Exception? error = null;
        try
        {
            try
            {
                var paths = await _folderQueueReader(folder, pending.Token).ConfigureAwait(false);
                rows = await Task.Run(() => QueueCollection.PrepareScannedRows(paths, expectedPath, pending.Token), pending.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) { error = exception; }
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_folderQueueScan, pending)) return;
                _folderQueueScan = null;
                if (_closing || pending.IsCancellationRequested || error is OperationCanceledException) return;
                if (!SamePath(expectedPath, _currentPath) || !(_mediaLoaded || _opening)) return;
                if (error is not null)
                {
                    StatusText.Text = "无法读取视频目录：" + error.Message;
                    Log(error.ToString());
                    return;
                }
                ReplaceQueue(rows, resetNavigation: false, background: false);
                QueueList.SelectedItem = _queue.FindPath(_currentPath);
                _queueScrollPending = true;
                if (PlaylistTab.IsSelected && QueueList.SelectedItem is not null) QueueList.ScrollIntoView(QueueList.SelectedItem);
                ShowQueueStatus($"同目录队列已就绪 · {_queue.Count} 个视频");
                if (_ended) _ = NavigateQueueAsync(1, automatic: true);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { OnUi(() => Log("后台队列更新：" + exception)); }
        finally { pending.Dispose(); }
    }

    private void MarkQueuePlaying() => _queue.MarkPlaying((_mediaLoaded || _opening) && !_ended ? _currentPath : null);

    private void SetQueue(IEnumerable<string> paths)
    {
        var unique = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool background = NeedsBackgroundProbe(unique);
        var entries = unique.Select(path => new QueueEntry(path, background ? true : null)).ToList();
        ReplaceQueue(entries, resetNavigation: true, background);
    }

    private void ReplaceQueue(List<QueueEntry> entries, bool resetNavigation, bool background)
    {
        _queueAvailability?.Cancel();
        _queueAvailability = null;
        _queue.ReplaceAll(entries);
        if (resetNavigation) _navigator.Reset(_queue.FindPath(_currentPath)?.Path);
        QueueChanged();
        if (background)
        {
            _queueAvailability = new();
            _ = ProbeQueueAsync(entries, _queueAvailability);
        }
    }

    private void QueueTools_SearchChanged(object? sender, EventArgs e)
    {
        _queueView?.Refresh();
        RefreshQueueEmptyState();
    }

    private void RefreshQueueEmptyState()
    {
        var empty = _queueView?.IsEmpty ?? _queue.Count == 0;
        QueueEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        QueueEmpty.Text = _queue.Count == 0 ? "队列为空，点击“追加”添加视频。" : "没有匹配的视频。";
    }

    private void QueueTools_CommandRequested(object? sender, QueueCommandEventArgs e) => ExecuteQueueCommand(e, QueueList);

    private void ExecuteQueueCommand(QueueCommandEventArgs args, ListBox list)
    {
        switch (args.Command)
        {
            case "append": AppendQueueFiles(); break;
            case "remove": RemoveQueueSelection(list); break;
            case "up": MoveQueueSelection(list, -1); break;
            case "down": MoveQueueSelection(list, 1); break;
            case "clear":
                _queue.Clear(); QueueChanged();
                StatusText.Text = "播放队列已清空，当前视频继续播放";
                break;
            case "save": _ = SaveQueueFileAsync(); break;
            case "load": _ = LoadQueueFileAsync(); break;
            case "history": ShowHistory(); break;
            case "restore":
                _preferences.Value.RestoreQueueOnStartup = args.Value;
                QueueTools.SetRestoreQueueState(args.Value);
                _queueWindow?.Tools.SetRestoreQueueState(args.Value);
                QueueCount.ToolTip = RestoreLimitNotice();
                _ = SaveInBackgroundAsync();
                ShowQueueStatus(args.Value ? "下次启动会恢复队列，不会自动播放" : "下次启动不再恢复队列");
                break;
        }
    }

    private void AppendQueueFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "追加到播放队列", Multiselect = true,
            Filter = MediaFiles.VideoFilter
        };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        AppendQueuePaths(dialog.FileNames);
    }

    private void AppendQueuePaths(IEnumerable<string> paths)
    {
        // The file picker has already verified the selection. Avoid probing
        // a remote file again on the dispatcher while appending it.
        var added = paths.Where(MediaFiles.IsVideo).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(path => _queue.FindPath(path) is null)
            .Select(path => new QueueEntry(path, true)).ToList();
        if (added.Count > 0)
        {
            _queue.AddRange(added);
            QueueChanged();
        }
        ShowQueueStatus(added.Count > 0 ? $"已追加 {added.Count} 个视频，当前播放不变" : "没有新增视频，重复项已跳过");
    }

    private void RemoveQueueSelection(ListBox list)
    {
        if (list.SelectedItem is not QueueEntry selected) { StatusText.Text = "请先选择要移除的视频"; return; }
        var selectedIndex = list.SelectedIndex;
        var current = SamePath(selected.Path, _currentPath);
        _queue.Remove(selected);
        QueueChanged();
        list.SelectedIndex = Math.Min(selectedIndex, list.Items.Count - 1);
        StatusText.Text = current ? "已从队列移除，当前视频继续播放；原文件保留" : "已从队列移除，原文件保留";
    }

    private void MoveQueueSelection(ListBox list, int direction)
    {
        if (list.SelectedItem is not QueueEntry selected) { StatusText.Text = "请先选择要移动的视频"; return; }
        // Adjacent visible items are the targets while searching; hidden items keep their relative order.
        var visibleIndex = list.Items.IndexOf(selected);
        var targetVisible = visibleIndex + direction;
        if (targetVisible < 0 || targetVisible >= list.Items.Count || list.Items[targetVisible] is not QueueEntry target) return;
        var targetIndex = _queue.IndexOf(target);
        _queue.Move(_queue.IndexOf(selected), targetIndex);
        QueueChanged();
        list.SelectedItem = selected;
        list.ScrollIntoView(selected);
        StatusText.Text = "播放顺序已更新";
    }

    private Window QueueDialogOwner => _queueWindow is { IsVisible: true } ? _queueWindow : this;

    private async Task SaveQueueFileAsync()
    {
        if (_queue.Count == 0) { StatusText.Text = "队列为空，请先追加视频"; return; }
        var dialog = new SaveFileDialog { Title = "保存播放列表", Filter = "UTF-8 播放列表|*.m3u8", DefaultExt = ".m3u8", FileName = "播放列表.m3u8" };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        var destination = dialog.FileName;
        var paths = _queue.Select(item => item.Path).ToArray();
        try
        {
            var count = await Task.Run(() => QueueFile.Write(destination, paths));
            if (!_closing) ShowQueueStatus($"已保存 {count} 个视频的播放列表");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { if (!_closing) ShowQueueStatus("无法保存播放列表：" + exception.Message); }
    }

    private async Task LoadQueueFileAsync()
    {
        var dialog = new OpenFileDialog { Title = "载入播放列表（替换当前队列）", Filter = "播放列表|*.m3u8;*.m3u;*.txt|所有文件|*.*" };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        var source = dialog.FileName;
        CancelPendingFolderQueueScan();
        using var request = _mediaOpen.Begin();
        var token = request.Token;
        List<QueueEntry> rows;
        try
        {
            rows = await Task.Run(() => QueueFile.Read(source, token).Select(path => new QueueEntry(path, true)).ToList(), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (_mediaOpen.Complete(request) && !_closing) ShowQueueStatus("无法载入播放列表：" + exception.Message);
            return;
        }
        if (!_mediaOpen.Complete(request) || _closing) return;
        if (rows.Count == 0) { ShowQueueStatus("列表中没有找到本地视频条目，队列未改变"); return; }
        ReplaceQueue(rows, resetNavigation: true, background: true);
        ShowQueueStatus($"已载入 {rows.Count} 条队列记录 · 正在后台检查文件");
    }

    private void ShowQueueWindow()
    {
        if (_queueWindow is { IsDrawer: true }) { _queueWindow.Close(); return; }
        if (_queueWindow is not null) { _queueWindow.Activate(); return; }
        var window = new QueueWindow(_queue, _preferences.Value.RestoreQueueOnStartup) { Owner = this };
        _queueWindow = window;
        window.PlayRequested += async path =>
        {
            var before = _session;
            await PlayFileAsync(path);
            if (_closing || !ReferenceEquals(_queueWindow, window)) return;
            if (window.IsDrawer && before != _session && SamePath(_currentPath, path)) window.Close();
            else if (window.IsDrawer) window.ShowStatus(StatusText.Text);
        };
        window.CommandRequested += (_, e) => ExecuteQueueCommand(e, window.ItemsList);
        AttachQueueDragSorting(window.ItemsList);
        window.ItemsList.SelectedItem = _queue.FindPath(_currentPath);
        if (_fullscreen)
        {
            window.Closed += (_, _) => { if (ReferenceEquals(_queueWindow, window)) _queueWindow = null; };
            window.PreviewKeyDown += Drawer_PreviewKeyDown;
            window.ShowDrawer();
            return;
        }
        try { window.ShowDialog(); }
        finally { _queueWindow = null; }
    }

    private void OnQueueMediaLoaded()
    {
        _history.Started();
        if (_currentPath is not null && _preferences.Value.PlaybackOrder == PlaybackOrder.Shuffle)
            _navigator.Loaded(_currentPath, _pendingQueueTarget);
        _pendingQueueTarget = null;
        MarkQueuePlaying();
    }

    private void ShowHistory()
    {
        _history.Record();
        var window = new HistoryWindow(_preferences.Value.RecentFiles) { Owner = QueueDialogOwner };
        window.ClearRequested += ClearRecentHistory;
        if (window.ShowDialog() == true && window.ChosenEntry is { } entry) PlayRecentEntry(entry, window.PlayFromBeginning);
    }

    private void ClearRecentHistory(string? path)
    {
        _history.Clear(path);
        _ = SaveInBackgroundAsync();
        StatusText.Text = "最近播放记录和续播位置已清除，字幕偏好保留";
    }

    private void ContinueRecentPlayback() => _ = ContinueRecentPlaybackAsync();

    private async Task ContinueRecentPlaybackAsync()
    {
        _history.Record();
        var recent = _preferences.Value.RecentFiles.OrderByDescending(item => item.LastPlayedUtc).ToArray();
        if (recent.Length == 0) { StatusText.Text = "还没有可继续播放的记录，请先打开视频"; return; }
        if (_mediaLoaded && !_ended && SamePath(_currentPath, recent[0].Path))
        {
            PlayRecentEntry(recent[0], false);
            return;
        }
        CancelPendingFolderQueueScan();
        using var request = _mediaOpen.Begin();
        var token = request.Token;
        StatusText.Text = "正在查找最近可播放的视频…";
        try
        {
            var entry = await Task.Run(() => recent.FirstOrDefault(item =>
            {
                token.ThrowIfCancellationRequested();
                return File.Exists(item.Path);
            }), token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_mediaOpen.Complete(request) || _closing) return;
                if (entry is null) { StatusText.Text = "最近播放的文件暂不可用"; return; }
                // The user might have cleared history while an offline drive was being checked.
                var current = _preferences.Value.RecentFiles.FirstOrDefault(item => SamePath(item.Path, entry.Path));
                if (current is not null) PlayRecentEntry(current, false);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || Dispatcher.HasShutdownStarted) { }
    }

    private void PlayRecentEntry(RecentPlaybackEntry entry, bool fromBeginning)
    {
        if (!fromBeginning && SamePath(_currentPath, entry.Path) && _mediaLoaded && !_ended)
        {
            if (_snapshot?.IsPaused == true) RunPlayer(() => _player.SetPause(false));
            StatusText.Text = "继续当前视频";
            return;
        }
        var bookmark = _history.Bookmark(entry.Path);
        if (!SamePath(_currentPath, entry.Path)) bookmark.Position = PlaybackProgress.NormalizeResumePosition(entry.Position, entry.Duration, ended: false);
        if (_queue.FindPath(entry.Path) is null)
            OpenWithFolderQueue(entry.Path, resume: !fromBeginning, forceResume: !fromBeginning);
        else
            PlayAvailableFile(entry.Path, resume: !fromBeginning, forceResume: !fromBeginning);
    }

    private bool HandleQueueEditorKey(KeyEventArgs e, ListBox list)
    {
        if (e.Key == Key.Delete) { RemoveQueueSelection(list); e.Handled = true; return true; }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
        { MoveQueueSelection(list, e.Key == Key.Up ? -1 : 1); e.Handled = true; return true; }
        return false;
    }

    private const string QueueDragFormat = "LocalPlayer.QueueEntry";

    private void AttachQueueDragSorting(ListBox list)
    {
        var start = new Point();
        QueueEntry? dragged = null;
        list.AllowDrop = true;
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            dragged = QueueItemAt(list, e.OriginalSource as DependencyObject);
            start = e.GetPosition(list);
        };
        list.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) { dragged = null; return; }
            if (dragged is null) return;
            var current = e.GetPosition(list);
            if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var entry = dragged;
            dragged = null;
            if (!_queue.Contains(entry)) return;
            var data = new DataObject();
            data.SetData(QueueDragFormat, entry, false);
            DragDrop.DoDragDrop(list, data, DragDropEffects.Move);
            e.Handled = true;
        };
        list.PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(QueueDragFormat, false)) return;
            e.Effects = e.Data.GetData(QueueDragFormat, false) is QueueEntry entry && _queue.Contains(entry)
                ? DragDropEffects.Move : DragDropEffects.None;
            var local = e.GetPosition(list);
            var viewer = FindQueueScrollViewer(list);
            if (local.Y < 30) viewer?.LineUp();
            else if (local.Y > list.ActualHeight - 30) viewer?.LineDown();
            e.Handled = true;
        };
        list.PreviewDrop += (_, e) =>
        {
            if (!e.Data.GetDataPresent(QueueDragFormat, false)) return;
            e.Handled = true;
            dragged = null;
            if (e.Data.GetData(QueueDragFormat, false) is not QueueEntry entry || !_queue.Contains(entry)) return;
            var container = QueueContainerAt(list, e.OriginalSource as DependencyObject);
            var target = container?.DataContext as QueueEntry;
            var after = container is null || e.GetPosition(container).Y >= container.ActualHeight / 2;
            target ??= list.Items.Cast<QueueEntry>().LastOrDefault();
            if (target is null || !MoveQueueEntry(entry, target, after)) return;
            list.SelectedItem = entry;
            list.ScrollIntoView(entry);
            StatusText.Text = "已按拖动位置更新播放顺序";
            e.Effects = DragDropEffects.Move;
        };
    }

    private bool MoveQueueEntry(QueueEntry entry, QueueEntry target, bool after)
    {
        var from = _queue.IndexOf(entry);
        var destination = _queue.IndexOf(target);
        if (from < 0 || destination < 0 || ReferenceEquals(entry, target)) return false;
        if (after) destination++;
        if (from < destination) destination--;
        destination = Math.Clamp(destination, 0, _queue.Count - 1);
        if (from == destination) return false;
        _queue.Move(from, destination);
        QueueChanged();
        return true;
    }

    private static QueueEntry? QueueItemAt(ListBox list, DependencyObject? source) => QueueContainerAt(list, source)?.DataContext as QueueEntry;
    private static ListBoxItem? QueueContainerAt(ListBox list, DependencyObject? source)
    {
        while (source is not null && source != list)
        {
            if (source is ScrollBar or ButtonBase or TextBoxBase) return null;
            if (source is ListBoxItem item) return ItemsControl.ItemsControlFromItemContainer(item) == list ? item : null;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private static ScrollViewer? FindQueueScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindQueueScrollViewer(VisualTreeHelper.GetChild(root, index)) is { } found) return found;
        return null;
    }
}
