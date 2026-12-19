using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

namespace LocalPlayer;

public partial class MainWindow
{
    private const int KeyboardSeekSeconds = 3;
    private const int VolumeStep = 5;
    private long _nextSeekRepeatAt;

    private readonly DispatcherTimer _videoClickTimer = new();
    private Dictionary<(Key, ModifierKeys), string> _shortcutActions = new();
    private IReadOnlyList<(string Key, string Action)> _nativeShortcuts = [];
    private long _lastFullscreenToggle = long.MinValue;

    private string CurrentShortcut(string action) => (_preferences.Value.Shortcuts ??= new()).TryGetValue(action, out var custom)
        ? custom ?? "" : PlaybackShortcuts.Actions.FirstOrDefault(item => item.Action == action).Default ?? "";

    private void InitializePlaybackActions()
    {
        _videoClickTimer.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime() + 25);
        _videoClickTimer.Tick += (_, _) =>
        {
            _videoClickTimer.Stop();
            if (IsActive && _mediaLoaded && !_ended) TogglePlayback();
        };
        VideoSurface.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (IsInputControlFocused(e.OriginalSource as DependencyObject)) return;
            OpenPlaybackMenu();
            e.Handled = true;
        };
        VideoSurface.PreviewMouseWheel += (_, e) =>
        {
            AdjustVolume(e.Delta > 0 ? VolumeStep : -VolumeStep);
            e.Handled = true;
        };
        LoadPlaybackShortcuts();
        ApplySavedSpeed();
        _updatingControls = true;
        SelectEncodingPickerItem(_preferences.Value.SubtitleDiscovery.TextEncoding);
        _updatingControls = false;
        RestoreWindowOptions();
        if (!Enum.IsDefined(_preferences.Value.PlaybackOrder)) _preferences.Value.PlaybackOrder = PlaybackOrder.Sequential;
        UpdatePlayOrderControls();
    }

    private void LoadPlaybackShortcuts()
    {
        _shortcutActions = new();
        var bindings = new List<(string Key, string Action)>
        {
            ("F11", "toggle-fullscreen"), ("Alt+ENTER", "toggle-fullscreen"), ("ESC", "exit-fullscreen")
        };
        foreach (var (action, _, _) in PlaybackShortcuts.Actions)
        {
            if (!PlaybackShortcuts.TryGetKeys(CurrentShortcut(action), out var key, out var modifiers, out var native) ||
                !_shortcutActions.TryAdd((key, modifiers), action)) continue;
            bindings.Add((native, action));
        }
        foreach (var (action, key) in new[] { ("toggle-fullscreen", Key.F), ("toggle-controls", Key.H) })
        {
            if (_shortcutActions.GetValueOrDefault((key, ModifierKeys.None)) == action &&
                !_shortcutActions.ContainsKey((key, ModifierKeys.Shift)))
                bindings.Add((key.ToString(), action));
        }
        _nativeShortcuts = bindings;
        PlayButton.ToolTip = ShortcutTip("播放 / 暂停", "toggle-pause");
        MuteButton.ToolTip = ShortcutTip("静音 / 恢复", "toggle-mute");
        HideFullscreenOverlayButton.ToolTip = ShortcutTip("隐藏控制条，鼠标重新移入屏幕底边可唤出", "toggle-controls");
    }

    private string ShortcutTip(string label, string action)
    {
        var shortcut = CurrentShortcut(action);
        return string.IsNullOrEmpty(shortcut) ? label : $"{label}（{shortcut}）";
    }

    private bool RunPlaybackAction(string action, bool repeat = false)
    {
        if (repeat && !MpvPlayer.IsRepeatableAction(action)) return true;
        switch (action)
        {
            case "open": OpenVideo_Click(this, new()); break;
            case "open-folder": OpenFolder_Click(this, new()); break;
            case "toggle-pause": TogglePlayback(); break;
            case "stop": StopPlayback(closeFile: false); break;
            case "close": StopPlayback(closeFile: true); break;
            case "previous": MoveInQueue(-1); break;
            case "next": MoveInQueue(1); break;
            case "seek-back":
            case "seek-forward":
                if (_mediaLoaded && !_ended && !SeekSlider.IsAdjusting)
                {
                    // Only throttle auto-repeat. Separate taps must always seek,
                    // even if they arrive faster than the repeat interval.
                    var now = Environment.TickCount64;
                    if (repeat && now < _nextSeekRepeatAt) break;
                    _nextSeekRepeatAt = now + (repeat ? 1000 / MpvPlayer.KeyboardRepeatRate : MpvPlayer.KeyboardRepeatDelayMs);
                    int step = action == "seek-back" ? -KeyboardSeekSeconds : KeyboardSeekSeconds;
                    if (RunPlayer(() => _player.SeekRelative(step)))
                    {
                        var target = Math.Max(0, (_snapshot?.Position ?? 0) + step);
                        if (_snapshot?.Duration is > 0) target = Math.Min(target, _snapshot.Duration);
                        ShowOsd($"{step:+0;-0} 秒    {FormatTime(target)}");
                    }
                }
                break;
            case "jump": ShowJumpToTime(); break;
            case "volume-up": AdjustVolume(VolumeStep); break;
            case "volume-down": AdjustVolume(-VolumeStep); break;
            case "toggle-mute": Mute_Click(this, new()); break;
            case "speed-down": SpeedPicker.SelectedIndex = Math.Max(0, SpeedPicker.SelectedIndex - 1); break;
            case "speed-normal": SpeedPicker.SelectedIndex = 2; break;
            case "speed-up": SpeedPicker.SelectedIndex = Math.Min(SpeedPicker.Items.Count - 1, SpeedPicker.SelectedIndex + 1); break;
            case "next-subtitle": CyclePrimarySubtitles(); break;
            case "add-subtitle": AddSubtitle_Click(this, new()); break;
            case "screenshot": Screenshot_Click(this, new()); break;
            case "toggle-fullscreen":
                _videoClickTimer.Stop();
                _lastFullscreenToggle = Environment.TickCount64;
                ToggleFullscreen();
                break;
            case "exit-fullscreen": SetFullscreen(false); break;
            case "toggle-controls": ToggleFullscreenControls(); break;
            case "queue":
                if (_fullscreen || WindowOptions.Compact || WindowOptions.SidebarHidden) ShowQueueWindow();
                else SidebarTabs.SelectedItem = PlaylistTab;
                break;
            case "info": ShowMediaInformation(); break;
            case "video-menu": OpenPlaybackMenu(); break;
            case "video-click": ScheduleVideoClick(); break;
            default: return false;
        }
        return true;
    }

    private void AdjustVolume(double delta)
    {
        var value = Math.Clamp(VolumeSlider.Value + delta, VolumeSlider.Minimum, VolumeSlider.Maximum);
        // At either limit ValueChanged won't fire, but the key still needs feedback.
        if (value == VolumeSlider.Value) ShowVolumeOsd(value);
        else VolumeSlider.Value = value;
    }

    private void ShowVolumeOsd(double value) => ShowOsd(value < 1 ? "已静音" : $"音量  {value:0}%");

    private (long Generation, string Text)? _pendingOsd;

    private void ShowOsd(string text)
    {
        if (_closing || _ended || !_player.IsInitialized) return;
        if (_opening && _session is not null)
        {
            _pendingOsd = (_session.Generation, text);
            return;
        }
        if (!_mediaLoaded) return;
        try { _player.ShowMessage(text); }
        catch (InvalidOperationException exception) { Log(exception.Message); }
    }

    private void ScheduleVideoClick()
    {
        if (!_mediaLoaded || _ended) return;
        if (Environment.TickCount64 - 180 < _lastFullscreenToggle) return;
        _videoClickTimer.Stop();
        _videoClickTimer.Start();
    }

    private void ApplySavedSpeed()
    {
        var speed = _preferences.Value.Speed;
        SpeedPicker.SelectedItem = SpeedPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
            double.TryParse((string)item.Tag, CultureInfo.InvariantCulture, out var n) && n == speed)
            ?? (ComboBoxItem)SpeedPicker.Items[2];
    }

    private void ApplyAudioOptions()
    {
        var prefs = _preferences.Value;
        _player.SetAudioPreference(prefs.PreferredAudioLanguage, prefs.PreferredAudioTitle);
        RunPlayer(() =>
        {
            var device = _player.GetAudioDevices().FirstOrDefault(item => item.Name == prefs.AudioDevice);
            _player.SetAudioDevice(device?.Name ?? "auto");
        });
        if (prefs.AudioChannels is not ("auto" or "stereo" or "mono" or "left" or "right")) prefs.AudioChannels = "auto";
        RunPlayer(() => _player.SetAudioChannelMode(prefs.AudioChannels));
        prefs.AudioDelay = double.IsFinite(prefs.AudioDelay) ? Math.Clamp(prefs.AudioDelay, -10, 10) : 0;
        RunPlayer(() => _player.SetAudioDelay(prefs.AudioDelay));
    }

    private void StopPlayback(bool closeFile)
    {
        CancelPendingFolderQueueScan();
        if (_currentPath is null) return;
        QueueProgressSave();
        if (_session is not null && _player.IsInitialized && !RunPlayer(_player.Stop)) return;
        ResetPlaybackView(closeFile);
    }

    private void ResetPlaybackView(bool closeFile, bool failed = false)
    {
        Playback.Stop(closeFile, failed);
        _subtitleWatcher.Stop();
        ClearSeekPreview();
        _videoClickTimer.Stop();
        ResetSubtitleSession();
        _loopA = _loopB = null;
        _videoHost.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        SeekSlider.IsEnabled = false;
        SeekSlider.Value = 0;
        PositionText.Text = DurationText.Text = "00:00";
        PlayButton.Content = "▶";
        if (closeFile)
        {
            Title = App.PlayerTitle;
            VideoHeading.Visibility = Visibility.Collapsed;
            MediaTitle.Text = MediaFolder.Text = "";
        }
        StatusText.Text = closeFile ? "已关闭视频" : "已停止 · 点击播放可从头开始";
        SubtitleStatus.Text = "播放后自动扫描字幕";
        MarkQueuePlaying();
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
    }

    private void UpdateCompactControls(bool compact)
    {
        var extras = compact ? Visibility.Collapsed : Visibility.Visible;
        VolumeSlider.Visibility = VolumeText.Visibility = VideoSettingsControlButton.Visibility = ScreenshotButton.Visibility = extras;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
}
