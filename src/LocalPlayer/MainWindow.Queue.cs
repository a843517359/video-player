using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using LocalPlayer.Controllers;
using LocalPlayer.Infrastructure;
using LocalPlayer.Views;
using Microsoft.Win32;

namespace LocalPlayer;

public partial class MainWindow
{
    private ListCollectionView? _queueView;
    private QueueWindow? _queueWindow;
    private QueueController? _queueController;
    internal QueueController QueueController => _queueController ??=
        new(_queue, _preferences.Value, Playback, _mediaOpen, DispatchQueueUpdateAsync);

    private Task DispatchQueueUpdateAsync(Action update) => Dispatcher.InvokeAsync(() =>
    {
        if (!_closing) update();
    }).Task;

    private void InitializeQueueFeatures()
    {
        QueueController.Changed += QueueChanged;
        QueueController.AvailabilityChecked += ShowQueueAvailability;
        QueueController.ProbeFailed += error => Log(error.ToString());
        _queueView = new ListCollectionView(_queue)
        {
            Filter = value => value is QueueEntry item && item.Path.Contains(QueueTools.SearchText, StringComparison.OrdinalIgnoreCase)
        };
        QueueList.ItemsSource = _queueView;
        AttachQueueDragSorting(QueueList);
        QueueTools.SetRestoreQueueState(QueueController.RestoreOnStartup);
        var restored = QueueController.Restore();
        if (restored > 0)
        {
            var unavailable = _queue.Count(item => !item.IsAvailable);
            StatusText.Text = QueueController.IsChecking ? $"已恢复 {restored} 条队列记录 · 正在后台检查文件"
                : unavailable > 0 ? $"已恢复 {restored} 条队列记录 · {unavailable} 条暂不可用，记录已保留"
                : $"已恢复 {restored} 个视频的播放队列，选择后即可播放";
        }
        _history.Migrate();
        RefreshQueueEmptyState();
    }

    private void QueueChanged(bool persist)
    {
        QueueCount.Text = _queue.Count.ToString(CultureInfo.InvariantCulture);
        QueueCount.ToolTip = RestoreLimitNotice();
        RefreshQueueEmptyState();
        if (_ready && persist) _ = SaveInBackgroundAsync();
    }

    private void ShowQueueAvailability(int offline)
    {
        if (StatusText.Text.Contains("正在后台检查文件", StringComparison.Ordinal))
            ShowQueueStatus(offline == 0 ? $"队列已就绪 · {_queue.Count} 个视频"
                : $"队列检查完成 · {offline} 条暂不可用，记录已保留");
    }

    private string? RestoreLimitNotice() =>
        QueueController.RestoreLimitExceeded
            ? $"启动时仅恢复前 {PlayerPreferences.MaxRestoredQueueEntries} 条，保存播放列表可保留全部视频" : null;

    private void ShowQueueStatus(string message)
    {
        if (RestoreLimitNotice() is { } notice) message += " · " + notice;
        StatusText.Text = message;
        _queueWindow?.ShowStatus(message);
    }

    private void CancelPendingFolderQueueScan() => QueueController.CancelPending();

    internal Task ScanFolderQueueAsync(string folder, string expectedPath) =>
        QueueController.ScanAsync(folder, expectedPath, () =>
        {
            QueueList.SelectedItem = _queue.FindPath(_currentPath);
            _queueScrollPending = true;
            if (PlaylistTab.IsSelected && QueueList.SelectedItem is not null) QueueList.ScrollIntoView(QueueList.SelectedItem);
            ShowQueueStatus($"同目录队列已就绪 · {_queue.Count} 个视频");
            if (_ended) _ = NavigateQueueAsync(1, automatic: true);
        }, error =>
        {
            StatusText.Text = "无法读取视频目录：" + error.Message;
            Log(error.ToString());
        });

    private void MarkQueuePlaying() => QueueController.MarkPlaying();

    private void ReplaceQueue(List<QueueEntry> entries, bool resetNavigation, bool background) =>
        QueueController.Replace(entries, resetNavigation, background);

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
                QueueController.Clear();
                StatusText.Text = "播放队列已清空，当前视频继续播放";
                break;
            case "save": _ = SaveQueueFileAsync(); break;
            case "load": _ = LoadQueueFileAsync(); break;
            case "history": ShowHistory(); break;
            case "restore":
                QueueController.RestoreOnStartup = args.Value;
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
        var added = QueueController.Append(paths);
        ShowQueueStatus(added > 0 ? $"已追加 {added} 个视频，当前播放不变" : "没有新增视频，重复项已跳过");
    }

    private void RemoveQueueSelection(ListBox list)
    {
        if (list.SelectedItem is not QueueEntry selected) { StatusText.Text = "请先选择要移除的视频"; return; }
        var selectedIndex = list.SelectedIndex;
        var current = SamePath(selected.Path, _currentPath);
        QueueController.Remove(selected);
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
        if (!QueueController.Move(selected, target)) return;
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
        try
        {
            var count = await QueueController.ExportAsync(destination);
            if (!_closing) ShowQueueStatus($"已保存 {count} 个视频的播放列表");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { if (!_closing) ShowQueueStatus("无法保存播放列表：" + exception.Message); }
    }

    private async Task LoadQueueFileAsync()
    {
        var dialog = new OpenFileDialog { Title = "载入播放列表（替换当前队列）", Filter = "播放列表|*.m3u8;*.m3u;*.txt|所有文件|*.*" };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        await QueueController.ImportAsync(dialog.FileName, count =>
            ShowQueueStatus(count == 0 ? "列表中没有找到本地视频条目，队列未改变" :
                $"已载入 {count} 条队列记录 · 正在后台检查文件"),
            error => ShowQueueStatus("无法载入播放列表：" + error.Message));
    }

    private void ShowQueueWindow()
    {
        if (_queueWindow is { IsDrawer: true }) { _queueWindow.Close(); return; }
        if (_queueWindow is not null) { _queueWindow.Activate(); return; }
        var window = new QueueWindow(_queue, QueueController.RestoreOnStartup) { Owner = this };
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
        QueueController.Loaded();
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
            if (target is null || !QueueController.Move(entry, target, after)) return;
            list.SelectedItem = entry;
            list.ScrollIntoView(entry);
            StatusText.Text = "已按拖动位置更新播放顺序";
            e.Effects = DragDropEffects.Move;
        };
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
