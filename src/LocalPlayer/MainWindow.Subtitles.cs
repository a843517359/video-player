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
    private readonly SubtitleController _subtitles = new();
    private SubtitleScan? _appliedScan;
    private bool _rescanRequested;
    private bool _subtitleStartupFinished;
    private long _manualRequest;
    private double _secondaryDelay;
    private ActiveSubtitlePresentation? _activeSecondary;
    private SubtitleStyleSettings? _previewSecondaryStyle;

    private void ResetSubtitleSession()
    {
        _subtitleOpen.CancelPending();
        _subtitles.Reset();
        _manualRequest++;
        _appliedScan = null;
        _rescanRequested = _subtitleStartupFinished = false;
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
        if (!_mediaLoaded || _ended || _session is not { } session) return;
        var request = ++_manualRequest;
        var probe = await SubtitleController.ProbeAsync(path);
        if (_closing || !_mediaLoaded || _ended || !IsActiveSession(session) || request != _manualRequest) return;
        if (probe is not { } file)
        {
            StatusText.Text = "字幕不可读或尚未写入完成。VobSub 需要同名 IDX 和 SUB 文件。";
            return;
        }
        RunPlayer(() =>
        {
            var track = SubtitleController.External(_player.GetSubtitleTracks(), file.Path);
            _subtitles.Load(_player, file, track, auto: false);
            var selected = SubtitleController.External(_player.GetSubtitleTracks(), file.Path)
                ?? throw new IOException("播放器无法读取该字幕轨道。");
            ChoosePrimary(selected);
            SubtitleStatus.Text = "已选择：" + Path.GetFileName(file.Path);
        });
    }

    // The first-frame deadline also covers probing a remembered subtitle on a
    // slow disk. A later result is still useful as long as the session matches.
    private async void StartWithSubtitles(PlaybackSession session)
    {
        if (_subtitleWatcher.LatestScan is { } ready) ApplySubtitleScan(ready);
        if (_subtitleStartupFinished) return;
        await Task.Delay(200);
        if (_closing || !_mediaLoaded || _ended || !IsActiveSession(session) || _subtitleStartupFinished) return;
        if (_subtitleWatcher.LatestScan is { } delayed) ApplySubtitleScan(delayed);
        if (_subtitleStartupFinished) return;
        var candidates = _appliedScan?.Entries.Select(entry => entry.Candidate).ToArray() ?? [];
        RunPlayer(() => SelectAvailableSubtitles(candidates));
        FinishSubtitleStartup(session);
    }

    private void FinishSubtitleStartup(PlaybackSession session)
    {
        if (_subtitleStartupFinished) return;
        _subtitleStartupFinished = true;
        RunPlayer(() => _player.FinishSubtitleStartup(session));
    }

    private async void ApplySubtitleScan(SubtitleScan scan)
    {
        if (_session is not { } session || ReferenceEquals(scan, _appliedScan)) return;
        bool Current() => !_closing && _mediaLoaded && !_ended && IsActiveSession(session) &&
            SamePath(scan.VideoPath, _currentPath) && ReferenceEquals(scan, _subtitleWatcher.LatestScan);
        if (!Current()) return;
        _appliedScan = scan;
        try
        {
            var result = await _subtitles.ApplyScanAsync(_player, scan, GetBookmark, Current,
                message => Log(message, Infrastructure.LogLevel.Warning));
            if (result is null || !Current()) return;
            var selection = SelectAvailableSubtitles(result.Candidates);
            ShowSubtitleScanResult(result, selection);
        }
        catch (Exception ex)
        {
            if (Current()) StatusText.Text = "字幕加载失败：" + ex.Message;
            Log(ex.ToString());
        }
        finally
        {
            if (Current())
            {
                _rescanRequested = false;
                FinishSubtitleStartup(session);
            }
        }
    }

    private void ShowSubtitleScanResult(SubtitleLoadSummary result, SubtitleSelection selection)
    {
        var (candidates, added, refreshed, pending, failed) = result;
        var summary = candidates.Length == 0 ? "未找到同名外置字幕" : $"找到 {candidates.Length} 个同名字幕";
        if (pending > 0) summary += $" · {pending} 个等待写入完成";
        if (failed.Count > 0) summary += " · 加载失败：" + string.Join("、", failed);
        if (selection.PrimaryMissing) summary += selection.Primary > 0 ? " · 原主字幕不可用，已自动切换" : " · 原主字幕不可用";
        if (selection.SecondaryMissing) summary += " · 第二字幕暂不可用";
        SubtitleStatus.Text = summary;
        if (_rescanRequested)
        {
            var status = added + refreshed == 0 ? "扫描完成" : $"扫描完成 · 新增 {added} 个，更新 {refreshed} 个";
            StatusText.Text = status + " · " + summary;
        }
        else if (failed.Count > 0 || selection.PrimaryMissing || selection.SecondaryMissing || added + refreshed > 0)
            StatusText.Text = summary;
    }

    private SubtitleSelection SelectAvailableSubtitles(IReadOnlyList<SubtitleCandidate> candidates)
    {
        var bookmark = GetBookmark();
        var choice = SubtitleTrackPolicy.Choose(_player.GetSubtitleTracks(), candidates, _preferences.Value.SubtitleDiscovery,
            bookmark.SubtitlesOff, bookmark.SubtitlePath, bookmark.EmbeddedSubtitleId,
            bookmark.SecondarySubtitlePath, bookmark.SecondaryEmbeddedSubtitleId);
        _player.SelectSubtitlePair(choice.Primary, choice.Secondary);
        RefreshSubtitleSelection();
        return choice;
    }

    private void RestoreAutoSubtitles_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _ended) { StatusText.Text = "请先打开视频。"; return; }
        _manualRequest++;
        var bookmark = GetBookmark();
        bookmark.SubtitlesOff = false;
        bookmark.SubtitlePath = null;
        bookmark.EmbeddedSubtitleId = null;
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

    private void SelectPrimarySubtitle(long id)
    {
        if (!_mediaLoaded || _ended || _snapshot is not { } snapshot) return;
        var track = snapshot.SubtitleTracks.FirstOrDefault(t => t.Id == id);
        if (id > 0 && track is null) return;
        RunPlayer(() => ChoosePrimary(track));
    }

    private void ChoosePrimary(SubtitleTrack? track)
    {
        _manualRequest++;
        _player.ChangeSubtitleTrack(track?.Id ?? -1, secondary: false, out var promoted);
        var bookmark = GetBookmark();
        if (promoted)
        {
            bookmark.SecondaryEmbeddedSubtitleId = null;
            bookmark.SecondarySubtitlePath = null;
        }
        bookmark.SubtitlesOff = track is null;
        bookmark.SubtitlePath = track?.IsExternal == true ? track.ExternalPath : null;
        bookmark.EmbeddedSubtitleId = track?.IsExternal == false ? track.Id : null;
        RefreshSubtitleSelection();
        StatusText.Text = "主字幕选择已记住";
        ShowOsd(track is null ? "主字幕已关闭" : "主字幕 · " + track.Title);
    }

    private void SecondaryPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingControls || SecondarySubtitlePicker.SelectedItem is not SubtitleChoice choice) return;
        SelectSecondSubtitle(choice.Id);
    }

    private void SelectSecondSubtitle(long id)
    {
        if (!_mediaLoaded || _ended || _snapshot is not { } snapshot) return;
        var track = snapshot.SubtitleTracks.FirstOrDefault(t => t.Id == id);
        if (id > 0 && track is null) return;
        RunPlayer(() =>
        {
            if (!_player.ChangeSubtitleTrack(id, secondary: true, out _)) return;
            var bookmark = GetBookmark();
            bookmark.SecondarySubtitlePath = track?.IsExternal == true ? track.ExternalPath : null;
            bookmark.SecondaryEmbeddedSubtitleId = track?.IsExternal == false ? track.Id : null;
            RefreshSubtitleSelection();
            StatusText.Text = id < 0 ? "已关闭第二字幕" : "第二字幕选择已记住";
            ShowOsd(track is null ? "第二字幕已关闭" : "第二字幕 · " + track.Title);
        });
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
        dialog.PreviewChanged += style =>
        {
            if (secondary)
            {
                _previewSecondaryStyle = style.Normalize();
                RunPlayer(() => _player.ApplySecondaryStyle(_previewSecondaryStyle));
            }
            else
            {
                _previewSubtitleStyle = style.Normalize();
                RunPlayer(() => _player.ApplySubtitleStyle(_previewSubtitleStyle));
            }
        };
        try
        {
            if (dialog.ShowDialog() == true)
            {
                if (secondary) prefs.SecondarySubtitleStyle = dialog.RestoreNative ? null : dialog.Settings.Normalize();
                else prefs.SubtitleStyle = dialog.Settings.Normalize();
                StatusText.Text = "字幕样式已应用，将用于后续视频";
                _ = SaveInBackgroundAsync();
            }
        }
        finally
        {
            if (secondary)
            {
                _previewSecondaryStyle = null;
                RunPlayer(() => _player.ApplySecondaryStyle(prefs.SecondarySubtitleStyle));
            }
            else
            {
                _previewSubtitleStyle = null;
                RunPlayer(() => _player.ApplySubtitleStyle(prefs.SubtitleStyle));
            }
        }
    }

    private void SetSecondaryDelay(double seconds)
    {
        _secondaryDelay = Math.Clamp(Math.Round(seconds, 1), -600, 600);
        if (_player.IsInitialized) RunPlayer(() => _player.SetSecondarySubtitleDelay(_secondaryDelay));
        SecondaryDelayText.Text = $"{_secondaryDelay:+0.0;-0.0;0.0} 秒";
        if (_currentPath is not null) GetBookmark().SecondarySubtitleDelay = _secondaryDelay;
    }

    private void SecondaryEarlier_Click(object sender, RoutedEventArgs e) => SetSecondaryDelay(_secondaryDelay - 0.1);
    private void SecondaryLater_Click(object sender, RoutedEventArgs e) => SetSecondaryDelay(_secondaryDelay + 0.1);
    private void SecondaryReset_Click(object sender, RoutedEventArgs e) => SetSecondaryDelay(0);
}
