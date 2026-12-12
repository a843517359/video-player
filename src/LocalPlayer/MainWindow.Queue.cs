using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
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
    private string? _activityPath;
    private double _activityPosition;
    private bool _activityEnded;
    private DateTime _activityUtc;
    private CancellationTokenSource? _folderQueueScan;
    private long _folderQueueScanVersion;
    private Func<string, CancellationToken, Task<IReadOnlyList<string>>> _folderQueueReader = (folder, token) =>
        Task.Run(() => MediaFiles.InFolder(folder, token), token);
    private readonly HashSet<string> _historySuppressedPaths = new(StringComparer.OrdinalIgnoreCase);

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
        if (!_preferences.Value.HistoryMigrated)
        {
            _preferences.Value.RecentFiles = _preferences.Value.Bookmarks
                .Select(item => new RecentPlaybackEntry(item.Key, item.Value.Position, 0, item.Value.LastPlayedUtc))
                .Concat(_preferences.Value.RecentFiles).OrderByDescending(item => item.LastPlayedUtc)
                .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Take(300).ToList();
            _preferences.Value.HistoryMigrated = true;
        }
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
        _preferences.Value.QueuePaths = _queue.Select(item => item.Path).ToList();
        MarkQueuePlaying();
        RefreshQueueEmptyState();
        if (_ready && !_initializingQueue)
        {
            if (_queue.Count > QueueProbeBatchSize) _ = SaveInBackgroundAsync();
            else if (!_preferences.Save()) StatusText.Text = "队列已更新，但暂时未能保存到磁盘";
        }
    }

    private void CancelPendingFolderQueueScan()
    {
        CancelQueueNavigation();
        _folderQueueScanVersion++;
        var pending = _folderQueueScan;
        _folderQueueScan = null;
        pending?.Cancel();
    }

    private Task ScanFolderQueueAsync(string folder, string? expectedPath, bool playFirst) =>
        ScanSourcesAsync(token => _folderQueueReader(folder, token), expectedPath, playFirst);

    private async Task ScanSourcesAsync(Func<CancellationToken, Task<IReadOnlyList<string>>> read,
        string? expectedPath, bool playFirst)
    {
        CancelPendingFolderQueueScan();
        var pending = new CancellationTokenSource();
        _folderQueueScan = pending;
        var version = _folderQueueScanVersion;
        IReadOnlyList<string> paths = [];
        Exception? error = null;
        try
        {
            try { paths = await read(pending.Token).ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_folderQueueScan, pending) || version != _folderQueueScanVersion) return;
                _folderQueueScan = null;
                if (_closing || pending.IsCancellationRequested || error is OperationCanceledException) return;
                if (expectedPath is not null && (!SamePath(expectedPath, _currentPath) || !(_mediaLoaded || _opening))) return;
                if (error is not null)
                {
                    StatusText.Text = "无法读取视频目录：" + error.Message;
                    Log(error.ToString());
                    return;
                }
                var discovered = paths.ToList();
                if (expectedPath is not null && !discovered.Contains(expectedPath, StringComparer.OrdinalIgnoreCase)) discovered.Insert(0, expectedPath);
                if (discovered.Count == 0) { StatusText.Text = "这个文件夹中没有找到支持的视频文件。"; return; }
                SetQueueCore(discovered, enumeratedFiles: true);
                if (playFirst) PlayFile(discovered[0]);
                else
                {
                    QueueList.SelectedItem = _queue.FirstOrDefault(item => SamePath(item.Path, _currentPath));
                    _queueScrollPending = true;
                    if (PlaylistTab.IsSelected && QueueList.SelectedItem is not null) QueueList.ScrollIntoView(QueueList.SelectedItem);
                    StatusText.Text = $"同目录队列已就绪 · {_queue.Count} 个视频";
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { OnUi(() => Log("后台队列更新：" + exception)); }
        finally { pending.Dispose(); }
    }

    private void MarkQueuePlaying()
    {
        foreach (var item in _queue)
            item.IsPlaying = SamePath(item.Path, _currentPath) && (_mediaLoaded || _opening) && !_ended;
    }

    private void SetQueueCore(IEnumerable<string> paths, bool enumeratedFiles = false)
    {
        _queueAvailability?.Cancel();
        _queueAvailability = null;
        var unique = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool background = !enumeratedFiles && NeedsBackgroundProbe(unique);
        var entries = unique.Select(path => new QueueEntry(path, enumeratedFiles || background ? true : null)).ToList();
        if (!enumeratedFiles) _navigator.Reset(unique.Contains(_currentPath, StringComparer.OrdinalIgnoreCase) ? _currentPath : null);
        _queue.ReplaceAll(entries);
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
            case "save": SaveQueueFile(); break;
            case "load": LoadQueueFile(); break;
            case "history": ShowHistory(); break;
            case "restore":
                _preferences.Value.RestoreQueueOnStartup = args.Value;
                QueueTools.SetRestoreQueueState(args.Value);
                _queueWindow?.Tools.SetRestoreQueueState(args.Value);
                QueueChanged();
                StatusText.Text = args.Value ? "下次启动会恢复队列，不会自动播放" : "下次启动不再恢复队列";
                break;
        }
    }

    private void AppendQueueFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "追加到播放队列", Multiselect = true,
            Filter = "视频文件|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.flv;*.webm;*.m4v;*.ts;*.mts;*.m2ts;*.mpg;*.mpeg;*.rm;*.rmvb;*.vob;*.ogv;*.3gp;*.asf;*.mxf|所有文件|*.*"
        };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        AppendQueuePaths(dialog.FileNames);
    }

    private void AppendQueuePaths(IEnumerable<string> paths)
    {
        var known = _queue.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var path in paths.Where(File.Exists).Where(MediaFiles.IsVideo))
        {
            var full = Path.GetFullPath(path);
            if (known.Add(full)) { _queue.Add(new QueueEntry(full)); added++; }
        }
        QueueChanged();
        StatusText.Text = added > 0 ? $"已追加 {added} 个视频，当前播放不变" : "没有新增视频，重复项已跳过";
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

    private void SaveQueueFile()
    {
        if (_queue.Count == 0) { StatusText.Text = "队列为空，请先追加视频"; return; }
        var dialog = new SaveFileDialog { Title = "保存播放列表", Filter = "UTF-8 播放列表|*.m3u8", DefaultExt = ".m3u8", FileName = "播放列表.m3u8" };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        try { QueueFile.Write(dialog.FileName, _queue.Select(item => item.Path)); StatusText.Text = $"已保存 {_queue.Count} 个视频的播放列表"; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { StatusText.Text = "无法保存播放列表：" + exception.Message; }
    }

    private void LoadQueueFile()
    {
        var dialog = new OpenFileDialog { Title = "载入播放列表（替换当前队列）", Filter = "播放列表|*.m3u8;*.m3u;*.txt|所有文件|*.*" };
        if (dialog.ShowDialog(QueueDialogOwner) != true) return;
        try
        {
            var paths = QueueFile.Read(dialog.FileName);
            if (paths.Count == 0) { StatusText.Text = "列表中没有找到本地视频条目，队列未改变"; return; }
            SetQueue(paths);
            var unavailable = _queue.Count(item => !item.IsAvailable);
            StatusText.Text = _queueAvailability is not null ? $"已载入 {paths.Count} 条队列记录 · 正在后台检查文件"
                : unavailable > 0 ? $"已载入 {paths.Count} 条队列记录 · {unavailable} 条暂不可用，记录已保留"
                : $"已载入 {paths.Count} 个视频，当前播放不变";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { StatusText.Text = "无法载入播放列表：" + exception.Message; }
    }

    private void ShowQueueWindow()
    {
        if (_queueWindow is { IsDrawer: true }) { _queueWindow.Close(); return; }
        if (_queueWindow is not null) { _queueWindow.Activate(); return; }
        var window = new QueueWindow(_queue, _preferences.Value.RestoreQueueOnStartup) { Owner = this };
        _queueWindow = window;
        window.PlayRequested += path =>
        {
            var before = _session;
            PlayFile(path);
            if (window.IsDrawer && before != _session && SamePath(_currentPath, path)) window.Close();
            else if (window.IsDrawer) window.ShowStatus(StatusText.Text);
        };
        window.CommandRequested += (_, e) => ExecuteQueueCommand(e, window.ItemsList);
        AttachQueueDragSorting(window.ItemsList);
        window.ItemsList.SelectedItem = _queue.FirstOrDefault(item => SamePath(item.Path, _currentPath));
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

    private void RecordRecentPlayback()
    {
        if (!_mediaLoaded || _currentPath is null || !ShouldRecordResumeProgress()) return;
        var position = CurrentResumePosition();
        var duration = _snapshot?.Duration ?? 0;
        duration = double.IsFinite(duration) ? Math.Max(0, duration) : 0;
        var playedUtc = PlaybackActivityUtc();
        _preferences.Value.RecentFiles.RemoveAll(item => SamePath(item.Path, _currentPath));
        _preferences.Value.RecentFiles.Add(new(_currentPath, position, duration, playedUtc));
        _preferences.Value.RecentFiles.Sort((left, right) => right.LastPlayedUtc.CompareTo(left.LastPlayedUtc));
        if (_preferences.Value.RecentFiles.Count > 300) _preferences.Value.RecentFiles.RemoveRange(300, _preferences.Value.RecentFiles.Count - 300);
    }

    private double CurrentResumePosition() => PlaybackProgress.NormalizeResumePosition(
        _snapshot?.Position ?? (_currentPath is { } path ? _preferences.Value.Bookmarks.GetValueOrDefault(path)?.Position : null) ?? 0,
        _snapshot?.Duration ?? 0, _ended);

    private DateTime PlaybackActivityUtc(bool newSession = false)
    {
        var raw = _snapshot?.Position ?? (_currentPath is { } path ? _preferences.Value.Bookmarks.GetValueOrDefault(path)?.Position : null) ?? 0;
        raw = double.IsFinite(raw) ? Math.Max(0, raw) : 0;
        var sameSession = SamePath(_activityPath, _currentPath);
        if (newSession || !sameSession || raw != _activityPosition || _ended != _activityEnded)
        {
            var previous = _preferences.Value.RecentFiles.FirstOrDefault(item => SamePath(item.Path, _currentPath));
            var bookmark = _currentPath is null ? null : _preferences.Value.Bookmarks.GetValueOrDefault(_currentPath);
            _activityUtc = !newSession && !sameSession && previous?.Position == CurrentResumePosition() ? previous.LastPlayedUtc
                : !newSession && !sameSession && bookmark?.Position == CurrentResumePosition() ? bookmark.LastPlayedUtc
                : DateTime.UtcNow;
            _activityPath = _currentPath;
            _activityPosition = raw;
            _activityEnded = _ended;
        }
        return _activityUtc;
    }

    private bool ShouldRecordResumeProgress() => _currentPath is null ||
        (!_historySuppressedPaths.Contains(_currentPath) && _preferences.Value.CanRecordProgress(_currentPath));

    // Call on a newly loaded file, so clearing history stays effective during the current session.
    private void OnQueueMediaLoaded()
    {
        if (_currentPath is not null)
        {
            _historySuppressedPaths.Remove(_currentPath);
            GetBookmark().SessionStartedUtc = DateTime.UtcNow;
            if (_preferences.Value.PlaybackOrder == PlaybackOrder.Shuffle)
                _navigator.Loaded(_currentPath, _pendingQueueTarget);
        }
        _pendingQueueTarget = null;
        MarkQueuePlaying();
        PlaybackActivityUtc(newSession: true);
        RecordRecentPlayback();
    }

    private void ShowHistory()
    {
        RecordRecentPlayback();
        var window = new HistoryWindow(_preferences.Value.RecentFiles) { Owner = QueueDialogOwner };
        window.ClearRequested += ClearRecentHistory;
        if (window.ShowDialog() == true && window.ChosenEntry is { } entry) PlayRecentEntry(entry, window.PlayFromBeginning);
    }

    private void ClearRecentHistory(string? path)
    {
        _preferences.Value.ClearHistory(path);
        if (path is null)
        {
            if (_currentPath is not null) _historySuppressedPaths.Add(_currentPath);
        }
        else _historySuppressedPaths.Add(path);
        StatusText.Text = _preferences.Save() ? "最近播放记录和续播位置已清除，字幕偏好保留" : "记录和续播位置已清除，但暂时未能保存到磁盘";
    }

    private void ContinueRecentPlayback()
    {
        RecordRecentPlayback();
        var entry = _preferences.Value.RecentFiles.OrderByDescending(item => item.LastPlayedUtc).FirstOrDefault(item => item.Exists);
        if (entry is null) { StatusText.Text = "还没有可继续播放的记录，请先打开视频"; return; }
        PlayRecentEntry(entry, false);
    }

    private void PlayRecentEntry(RecentPlaybackEntry entry, bool fromBeginning)
    {
        if (!File.Exists(entry.Path)) { StatusText.Text = "视频文件已移动或不存在"; return; }
        if (!fromBeginning && SamePath(_currentPath, entry.Path) && _mediaLoaded && !_ended)
        {
            if (_snapshot?.IsPaused == true) RunPlayer(() => _player.SetPause(false));
            StatusText.Text = "继续当前视频";
            return;
        }
        var fillDirectory = !_queue.Any(item => SamePath(item.Path, entry.Path));
        if (fillDirectory)
        {
            SetQueue(new[] { entry.Path });
        }
        if (!_preferences.Value.Bookmarks.TryGetValue(entry.Path, out var bookmark))
            _preferences.Value.Bookmarks[entry.Path] = bookmark = new PlaybackBookmark();
        if (!SamePath(_currentPath, entry.Path)) bookmark.Position = PlaybackProgress.NormalizeResumePosition(entry.Position, entry.Duration, ended: false);
        PlayFile(entry.Path, resume: !fromBeginning, forceResume: !fromBeginning);
        if (fillDirectory && SamePath(_currentPath, entry.Path) && (_mediaLoaded || _opening))
            _ = ScanFolderQueueAsync(Path.GetDirectoryName(entry.Path)!, entry.Path, playFirst: false);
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

public sealed class QueueCollection : ObservableCollection<QueueEntry>
{
    public void ReplaceAll(IEnumerable<QueueEntry> entries)
    {
        var replacement = entries.ToList();
        CheckReentrancy();
        Items.Clear();
        foreach (var entry in replacement) Items.Add(entry);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed class QueueEntry(string path, bool? isAvailable = null) : INotifyPropertyChanged
{
    private bool _isPlaying;
    private bool _isAvailable = isAvailable ?? File.Exists(path);
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public bool IsAvailable => _isAvailable;
    public bool RefreshAvailability()
    {
        var available = File.Exists(Path);
        UpdateAvailability(available);
        return available;
    }
    internal bool HasBeenRechecked { get; private set; }
    internal void UpdateAvailability(bool available)
    {
        HasBeenRechecked = true;
        if (_isAvailable == available) return;
        _isAvailable = available;
        OnPropertyChanged(nameof(IsAvailable));
    }
    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (_isPlaying == value) return; _isPlaying = value; OnPropertyChanged(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public override string ToString() => Path;
}
