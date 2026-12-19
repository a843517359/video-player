using System.IO;
using System.Windows;
using LocalPlayer.Controllers;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;
using Microsoft.Win32;

namespace LocalPlayer;

public partial class MainWindow
{
    private readonly MediaOpenService _mediaOpen = new();
    private readonly MediaOpenService _subtitleOpen = new();

    internal void OpenLaunchPaths(string[] paths)
    {
        if (paths.Length > 0) _ = OpenMediaAsync(paths, allowUnknown: true);
    }

    private void HandleFileDrop(string[] paths) => _ = OpenMediaAsync(paths);

    private void OpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "打开视频", Multiselect = true, Filter = MediaFiles.VideoFilter };
        if (dialog.ShowDialog(this) == true) _ = OpenMediaAsync(dialog.FileNames, allowUnknown: true);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择视频文件夹" };
        if (dialog.ShowDialog(this) == true) _ = OpenMediaAsync([dialog.FolderName]);
    }

    private void PlayFile(string path, bool resume = true, bool forceResume = false) =>
        _ = PlayFileAsync(path, resume, forceResume);

    private Task PlayFileAsync(string path, bool resume = true, bool forceResume = false) =>
        OpenMediaAsync([path], queueItem: true, resume: resume, forceResume: forceResume);

    private async Task OpenMediaAsync(string[] paths, bool queueItem = false, bool allowUnknown = false,
        bool resume = true, bool forceResume = false)
    {
        if (_closing || paths.Length == 0) return;
        // A subtitle belongs to the current session. Adding one must not cancel
        // the background scan populating its video queue.
        bool subtitle = !queueItem && paths is [var file] && MediaFiles.IsSubtitle(file);
        var originalSession = _session;
        var service = subtitle ? _subtitleOpen : _mediaOpen;
        if (!subtitle) CancelPendingFolderQueueScan();
        using var request = service.Begin();
        var token = request.Token;
        MediaOpenPlan plan = default;
        List<QueueEntry>? rows = null;
        Exception? error = null;
        try
        {
            await Task.Run(() =>
            {
                plan = MediaOpenService.Resolve(paths, queueItem, allowUnknown, token);
                if (plan.Kind == MediaOpenKind.Selection)
                    rows = QueueCollection.PrepareScannedRows(plan.Paths, null, token);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) { error = ex; }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!service.Complete(request) || _closing) return;
                if (error is not null)
                {
                    StatusText.Text = "读取媒体文件失败：" + error.Message;
                    Log(error.ToString());
                    return;
                }
                switch (plan.Kind)
                {
                    case MediaOpenKind.Subtitle:
                        if (!_mediaLoaded || _ended) StatusText.Text = "请先打开视频，再拖入字幕。";
                        else if (IsActiveSession(originalSession)) LoadManualSubtitle(plan.Paths[0]);
                        break;
                    case MediaOpenKind.Single:
                        OpenWithFolderQueue(plan.Paths[0], resume, forceResume);
                        break;
                    case MediaOpenKind.Selection:
                        PlayAvailableFile(plan.Paths[0], resume, forceResume, rows);
                        break;
                    case MediaOpenKind.QueueItem:
                        PlayAvailableFile(plan.Paths[0], resume, forceResume);
                        break;
                    default:
                        if (queueItem)
                        {
                            _queue.FindPath(paths[0])?.UpdateAvailability(false);
                            QueueList.SelectedItem = _queue.FindPath(_currentPath);
                            StatusText.Text = $"视频文件已移动或暂时不可用：{Path.GetFileName(paths[0])}";
                        }
                        else StatusText.Text = "未找到可打开的视频或字幕文件。";
                        break;
                }
            });
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
        catch (Exception ex) { OnUi(() => { StatusText.Text = "打开媒体失败：" + ex.Message; Log(ex.ToString()); }); }
    }

    private void OpenWithFolderQueue(string path, bool resume = true, bool forceResume = false)
    {
        if (PlayAvailableFile(path, resume, forceResume, [new QueueEntry(path, true)]))
            _ = ScanFolderQueueAsync(Path.GetDirectoryName(path)!, path);
    }

    // Paths here have already been probed off the dispatcher. Only replace the
    // visible queue once the engine has accepted the open command.
    private bool PlayAvailableFile(string path, bool resume = true, bool forceResume = false,
        List<QueueEntry>? replacement = null)
    {
        if (_closing) return false;
        CancelPendingFolderQueueScan();
        PlaybackSession next;
        try
        {
            UpdateProgress();
            InitializePlayer();
            var position = MediaOpenService.StartPosition(_preferences.Value, path, resume, forceResume);
            next = _player.OpenExisting(path, position, waitForSubtitles: true);
        }
        catch (Exception exception)
        {
            if (_session is null) _videoHost.Visibility = Visibility.Collapsed;
            StatusText.Text = $"无法打开 {Path.GetFileName(path)}：{exception.Message}";
            Log(exception.ToString());
            return false;
        }

        Playback.Begin(next);
        _subtitleWatcher.Stop();
        _videoClickTimer.Stop();
        ClearSeekPreview();
        ResetSubtitleSession();
        _subtitleDelay = 0;
        if (replacement is not null)
            ReplaceQueue(replacement, resetNavigation: true, background: false);
        else
        {
            MarkQueuePlaying();
            _ = SaveInBackgroundAsync();
        }
        var target = _queue.FindPath(path);
        target?.UpdateAvailability(true);
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
        var encoding = _preferences.Value.SubtitleDiscovery.TextEncoding;
        _updatingControls = true;
        try { SelectEncodingPickerItem(encoding); }
        finally { _updatingControls = false; }
        RunPlayer(() => _player.SetSubtitleEncoding(encoding));
        RunPlayer(() => _subtitleWatcher.Watch(path, _preferences.Value.SubtitleDiscovery,
            immediate: true, initialPlayback: true));
        RunPlayer(() => _player.SetABLoop(null, null));
        _loopA = _loopB = null;
        RunPlayer(() => _player.SetLoopFile(_preferences.Value.PlaybackOrder == PlaybackOrder.RepeatOne));
        if (!_fullscreen && !WindowOptions.Compact) VideoHeading.Visibility = Visibility.Visible;
        MediaTitle.Text = Path.GetFileName(path);
        MediaFolder.Text = Path.GetDirectoryName(path);
        Title = $"{MediaTitle.Text} — {App.PlayerTitle}";
        EmptyState.Visibility = Visibility.Collapsed;
        _videoHost.Visibility = Visibility.Visible;
        QueueList.SelectedItem = target;
        if (PlaylistTab.IsSelected && target is not null) QueueList.ScrollIntoView(target);
        else _queueScrollPending = true;
        ShowQueueStatus("正在打开视频…");
        SubtitleStatus.Text = "正在查找匹配字幕…";
        SeekSlider.IsEnabled = false;
        SeekSlider.Value = 0;
        PositionText.Text = DurationText.Text = "00:00";
        return true;
    }
}
