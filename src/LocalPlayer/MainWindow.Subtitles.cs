using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalPlayer.Playback;
using LocalPlayer.Subtitles;
using LocalPlayer.Views;

namespace LocalPlayer;

public partial class MainWindow
{
    private readonly SubtitleController _subtitles;
    private double _secondaryDelay;
    private ActiveSubtitlePresentation? _activeSecondary;

    private bool CanApplySubtitles(PlaybackSession session) =>
        !_closing && _mediaLoaded && !_ended && IsActiveSession(session);

    private SubtitleController CreateSubtitleController()
    {
        var controller = new SubtitleController(_player, _preferences.Value, GetBookmark, CanApplySubtitles,
            () => _subtitleWatcher.LatestScan, message => Log(message, Infrastructure.LogLevel.Warning));
        controller.SelectionChanged += RefreshSubtitleSelection;
        controller.ScanCompleted += ShowSubtitleScanResult;
        return controller;
    }

    private void ResetSubtitleSession()
    {
        _subtitleOpen.CancelPending();
        _subtitles.Reset();
        var updating = _updatingControls;
        _updatingControls = true;
        try
        {
            SubtitlePicker.ItemsSource = new[] { new SubtitleChoice(-1, "不显示字幕") };
            SubtitlePicker.SelectedIndex = 0;
            SecondarySubtitlePicker.ItemsSource = new[] { new SubtitleChoice(-1, "第二字幕已关闭") };
            SecondarySubtitlePicker.SelectedIndex = 0;
        }
        finally { _updatingControls = updating; }
    }

    // A snapshot already queued on the dispatcher may predate a user action.
    // Keep its playback progress but never roll back a new subtitle selection.
    private PlayerSnapshot ReconcileSubtitleSnapshot(PlayerSnapshot snapshot) =>
        _snapshot is { } current && current.SubtitleRevision > snapshot.SubtitleRevision
            ? snapshot with
            {
                SubtitleTracks = current.SubtitleTracks,
                SelectedSubtitleId = current.SelectedSubtitleId,
                SelectedSecondarySubtitleId = current.SelectedSecondarySubtitleId,
                SubtitleRevision = current.SubtitleRevision
            }
            : snapshot;

    private void RefreshSubtitleSelection()
    {
        if (_snapshot is { } snapshot)
            UpdateSnapshot(_player.ReadSubtitleSnapshot(snapshot));
    }

    private async void LoadManualSubtitle(string path)
    {
        if (_session is not { } session) return;
        try
        {
            if (await _subtitles.LoadManualAsync(session, path) is not { } selected) return;
            ShowTrackSelection(selected, secondary: false);
            SubtitleStatus.Text = "已选择：" + Path.GetFileName(selected.ExternalPath);
        }
        catch (Exception error) { ShowSubtitleError(session, error); }
    }

    private async void StartWithSubtitles(PlaybackSession session)
    {
        try { await _subtitles.StartAsync(session); }
        catch (Exception error) { ShowSubtitleError(session, error); }
    }

    private async void ApplySubtitleScan(SubtitleScan scan)
    {
        if (_session is not { } session) return;
        try { await _subtitles.ApplyScanAsync(session, scan); }
        catch (Exception error) { ShowSubtitleError(session, error); }
    }

    private void ShowSubtitleError(PlaybackSession session, Exception error)
    {
        if (CanApplySubtitles(session)) StatusText.Text = "字幕加载失败：" + error.Message;
        Log(error.ToString());
    }

    private void EncodingPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingControls || EncodingPicker.SelectedItem is not ComboBoxItem { Tag: string encoding }) return;
        var selected = _preferences.Value.SubtitleDiscovery with { TextEncoding = encoding };
        if (!RunPlayer(() => _subtitles.SetDiscovery(selected, _ended ? null : _snapshot))) return;
        _ = SaveInBackgroundAsync();
        StatusText.Text = "已更新字幕编码";
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _ended || _currentPath is not { } path) { StatusText.Text = "请先打开一个视频。"; return; }
        StatusText.Text = "正在重新扫描字幕目录…";
        RunPlayer(() => _subtitles.Rescan(_subtitleWatcher, path));
    }

    private void ShowSubtitleScanResult(SubtitleLoadSummary result, SubtitleSelection selection, bool requested)
    {
        var (candidates, added, refreshed, pending, failed) = result;
        var summary = candidates.Length == 0 ? "未找到同名外置字幕" : $"找到 {candidates.Length} 个同名字幕";
        if (pending > 0) summary += $" · {pending} 个等待写入完成";
        if (failed.Count > 0) summary += " · 加载失败：" + string.Join("、", failed);
        if (selection.PrimaryMissing) summary += selection.Primary > 0 ? " · 原主字幕不可用，已自动切换" : " · 原主字幕不可用";
        if (selection.SecondaryMissing) summary += " · 第二字幕暂不可用";
        SubtitleStatus.Text = summary;
        if (requested)
        {
            var status = added + refreshed == 0 ? "扫描完成" : $"扫描完成 · 新增 {added} 个，更新 {refreshed} 个";
            StatusText.Text = status + " · " + summary;
        }
        else if (failed.Count > 0 || selection.PrimaryMissing || selection.SecondaryMissing || added + refreshed > 0)
            StatusText.Text = summary;
    }

    private void RestoreAutoSubtitles_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _ended) { StatusText.Text = "请先打开视频。"; return; }
        _subtitles.RestoreAuto();
        Rescan_Click(sender, e);
        ShowOsd("主字幕 · 已恢复自动选择");
    }

    private void UpdateSubtitlePickers(PlayerSnapshot snapshot)
    {
        List<SubtitleChoice> Choices(bool second)
        {
            var current = second ? snapshot.SelectedSecondarySubtitleId : snapshot.SelectedSubtitleId;
            var label = second ? "第二字幕" : "主字幕";
            var choices = new List<SubtitleChoice> { new(-1, current < 0 ? $"✓ {label}已关闭" : "关闭" + label) };
            foreach (var track in snapshot.SubtitleTracks)
            {
                if (second && track.Id == snapshot.SelectedSubtitleId) continue;
                var title = ActiveSubtitlePresentation.TrackTitle(track);
                var prefix = track.Id == current ? "✓ " : "";
                choices.Add(new(track.Id, $"{prefix}{(track.IsExternal ? "外置" : "内嵌")} · {title}"));
            }
            return choices;
        }
        SubtitlePicker.ItemsSource = Choices(false);
        SecondarySubtitlePicker.ItemsSource = Choices(true);
        SubtitlePicker.SelectedValue = snapshot.SelectedSubtitleId;
        SecondarySubtitlePicker.SelectedValue = snapshot.SelectedSecondarySubtitleId;
    }

    private void SubtitlePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingControls || SubtitlePicker.SelectedItem is not SubtitleChoice choice) return;
        SelectPrimarySubtitle(choice.Id);
    }

    private void CyclePrimarySubtitles()
    {
        if (!_mediaLoaded || _ended || _snapshot is not { } snapshot) return;
        var ids = snapshot.SubtitleTracks.Select(track => track.Id).Prepend(-1).ToList();
        var index = ids.IndexOf(snapshot.SelectedSubtitleId);
        SelectPrimarySubtitle(ids[(index + 1) % ids.Count]);
    }

    private void SecondaryPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingControls || SecondarySubtitlePicker.SelectedItem is not SubtitleChoice choice) return;
        SelectSecondSubtitle(choice.Id);
    }

    private void SelectPrimarySubtitle(long id) => SelectSubtitle(id, secondary: false);
    private void SelectSecondSubtitle(long id) => SelectSubtitle(id, secondary: true);

    private void SelectSubtitle(long id, bool secondary)
    {
        if (!_mediaLoaded || _ended || _snapshot is not { } snapshot) return;
        var track = snapshot.SubtitleTracks.FirstOrDefault(t => t.Id == id);
        if (id > 0 && track is null) return;
        RunPlayer(() =>
        {
            if (_subtitles.Select(track, secondary)) ShowTrackSelection(track, secondary);
        });
    }

    private void ShowTrackSelection(SubtitleTrack? track, bool secondary)
    {
        string label = secondary ? "第二字幕" : "主字幕";
        StatusText.Text = track is null ? "已关闭" + label : label + "选择已记住";
        ShowOsd(track is null ? label + "已关闭" : label + " · " + track.Title);
    }

    private void UpdateActiveSubtitleDisplay()
    {
        var current = ActiveSubtitlePresentation.Create(_snapshot,
            _mediaLoaded || _opening || _ended ? _currentPath : null, _opening);
        if (_ended) current = current with { State = "播放已结束", IsActive = false };
        _activeSubtitle = current;
        _activeSecondary = !_ended && !_opening && _snapshot is { SelectedSecondarySubtitleId: > 0 } snapshot
            ? ActiveSubtitlePresentation.Create(snapshot with { SelectedSubtitleId = snapshot.SelectedSecondarySubtitleId }, _currentPath)
            : null;
        var second = _activeSecondary?.IsActive == true;
        var state = second ? current.IsActive ? "双字幕" : "仅第二字幕" : current.State;
        ActiveSubtitleState.Text = state;
        ActiveSubtitleName.Text = current.IsActive ? current.Title : second ? "主字幕已关闭" : current.Title;
        ActiveSubtitleName.Visibility = current.IsActive || second ? Visibility.Visible : Visibility.Collapsed;
        ActiveSubtitleDetails.Text = current.Details;
        ActiveSubtitleDetails.Visibility = second && !current.IsActive ? Visibility.Collapsed : Visibility.Visible;
        ActiveSecondaryGroup.Visibility = second ? Visibility.Visible : Visibility.Collapsed;
        ActiveSecondaryName.Text = _activeSecondary?.Title ?? "";
        ActiveSecondaryDetails.Text = _activeSecondary?.Details ?? "";
        ActiveSubtitleStrip.Text = second
            ? (current.IsActive ? $"主字幕 · {current.Title}　/　" : "") + $"第二字幕 · {_activeSecondary!.Title}"
            : current.IsActive ? current.Title + " · " + current.Details : state;
        var tooltip = current.IsActive ? current.FullPath + Environment.NewLine + current.Details : ActiveSubtitleName.Text;
        if (second) tooltip += Environment.NewLine + _activeSecondary!.FullPath + Environment.NewLine + _activeSecondary.Details;
        ActiveSubtitleCard.ToolTip = ActiveSubtitleStrip.ToolTip = tooltip;
        ActiveSubtitleCard.Background = (Brush)FindResource(current.IsActive || second ? "AccentTint" : "ControlBackground");
        CopySubtitlePathButton.IsEnabled = !string.IsNullOrWhiteSpace(current.FullPath);
        CopySecondaryPathButton.IsEnabled = !string.IsNullOrWhiteSpace(_activeSecondary?.FullPath);
        CopySubtitlePathButton.Visibility = CopySubtitlePathButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        CopySecondaryPathButton.Visibility = CopySecondaryPathButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CopySubtitlePath_Click(object sender, RoutedEventArgs e)
    {
        var path = (sender == CopySecondaryPathButton ? _activeSecondary : _activeSubtitle)?.FullPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        try { Clipboard.SetText(path); StatusText.Text = "已复制字幕的完整路径"; }
        catch (System.Runtime.InteropServices.COMException) { StatusText.Text = "剪贴板暂时不可用，请稍后重试。"; }
    }

    private void SubtitleStyle_Click(object sender, RoutedEventArgs e) => ShowSubtitleStyle(false);
    private void SecondaryStyle_Click(object sender, RoutedEventArgs e) => ShowSubtitleStyle(true);

    private void ShowSubtitleStyle(bool secondary)
    {
        var prefs = _preferences.Value;
        var original = secondary ? prefs.SecondarySubtitleStyle ?? SubtitleStyleWindow.SecondaryDefault : prefs.SubtitleStyle;
        var dialog = new SubtitleStyleWindow(original.Normalize(), secondary) { Owner = this };
        dialog.PreviewChanged += style => RunPlayer(() => _subtitles.PreviewStyle(secondary, style));
        try
        {
            if (dialog.ShowDialog() == true)
            {
                _subtitles.SaveStyle(secondary, dialog.Settings, dialog.RestoreNative);
                StatusText.Text = "字幕样式已应用，将用于后续视频";
                _ = SaveInBackgroundAsync();
            }
        }
        finally { RunPlayer(() => _subtitles.PreviewStyle(secondary, null)); }
    }

    private void SetDelay(double seconds)
    {
        if (RunPlayer(() => _subtitleDelay = _subtitles.SetDelay(false, seconds, _currentPath is null ? null : GetBookmark())))
            SubtitleDelayText.Text = $"{_subtitleDelay:+0.0;-0.0;0.0} 秒";
    }

    private void SetSecondaryDelay(double seconds)
    {
        if (RunPlayer(() => _secondaryDelay = _subtitles.SetDelay(true, seconds, _currentPath is null ? null : GetBookmark())))
            SecondaryDelayText.Text = $"{_secondaryDelay:+0.0;-0.0;0.0} 秒";
    }

    private void SecondaryEarlier_Click(object sender, RoutedEventArgs e) => SetSecondaryDelay(_secondaryDelay - 0.1);
    private void SecondaryLater_Click(object sender, RoutedEventArgs e) => SetSecondaryDelay(_secondaryDelay + 0.1);
    private void SecondaryReset_Click(object sender, RoutedEventArgs e) => SetSecondaryDelay(0);
}
