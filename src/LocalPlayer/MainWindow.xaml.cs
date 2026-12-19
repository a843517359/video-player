using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LocalPlayer.Controllers;
using LocalPlayer.Controls;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;
using LocalPlayer.Subtitles;
using LocalPlayer.Views;
using Microsoft.Win32;

namespace LocalPlayer;

public partial class MainWindow : Window
{
    private readonly MpvPlayer _player = new();
    private readonly PreferencesStore _preferences = new();
    private readonly SessionLog _log;
    private readonly PlaybackHistory _history;
    private readonly SubtitleDirectoryWatcher _subtitleWatcher = new();
    private readonly QueueCollection _queue = new();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly NativeVideoHost _videoHost = new();
    internal PlaybackController Playback { get; } = new();
    private PlayerSnapshot? _snapshot => Playback.Snapshot;
    private PlaybackSession? _session => Playback.Session;
    private string? _currentPath => Playback.Path;
    private bool _mediaLoaded => Playback.IsLoaded;
    private bool _opening => Playback.Phase == PlaybackPhase.Opening;
    private bool _ended => Playback.Phase == PlaybackPhase.Ended;
    private bool _ready;
    private bool _closing;
    private bool _updatingControls;
    private bool _seekTextPending;
    private bool _fullscreen;
    private readonly FullscreenWindowController _fullscreenWindow;
    private readonly FullscreenOverlayVisibilityPolicy _fullscreenOverlayVisibility = new();
    private readonly DispatcherTimer _fullscreenUiTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private NativePoint? _lastFullscreenPointer;
    private double _dragPointerOffset;
    private FullscreenOverlayPlacement? _overlayDragStartPlacement;
    private double _subtitleDelay;
    private double _volumeBeforeMute = 75;
    private bool _queueScrollPending;
    private SubtitleStyleSettings? _previewSubtitleStyle;
    private ActiveSubtitlePresentation? _activeSubtitle;
    private VideoPlaybackSettings? _previewVideoSettings;
    private VideoSettingsWindow? _videoSettingsDialog;

    public MainWindow()
    {
        _log = new SessionLog(_preferences.DataDirectory);
        _history = new PlaybackHistory(_preferences.Value, Playback);
        InitializeComponent();
        _fullscreenWindow = new FullscreenWindowController(this);
        _fullscreenUiTimer.Tick += (_, _) => UpdateFullscreenControls();
        RootLayout.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged && _fullscreen && FullscreenDock.Visibility == Visibility.Visible)
                FitFullscreenTransport(e.NewSize.Width);
        };
        Activated += (_, _) =>
        {
            if (!_fullscreen) return;
            _fullscreenOverlayVisibility.Resume(Environment.TickCount64);
            SetFullscreenControlsVisible(_fullscreenOverlayVisibility.IsVisible);
        };
        Deactivated += (_, _) =>
        {
            if (!_fullscreen) return;
            _fullscreenOverlayVisibility.Suspend();
            SetFullscreenControlsVisible(false);
        };
        VideoContainer.Children.Insert(0, _videoHost);
        QueueList.ItemsSource = _queue;
        ResetSubtitleSession();
        VolumeSlider.Value = _preferences.Value.Volume;
        UpdateVolumeLabel(VolumeSlider.Value);
        AutoNextCheck.IsChecked = _preferences.Value.AutoNext;
        _player.SessionFileLoaded += session => OnUi(() =>
        {
            MediaLoaded(session);
            if (IsActiveSession(session) && _pendingOsd is { } feedback)
            {
                _pendingOsd = null;
                if (session.Generation == feedback.Generation) ShowOsd(feedback.Text);
            }
        });
        _player.SnapshotChanged += snapshot => OnUi(() => UpdateSnapshot(snapshot));
        _player.SessionPlaybackEnded += session => OnUi(() => MediaEnded(session));
        _player.UserActionRequested += action => OnUi(() => HandleVideoAction(action));
        _videoHost.FilesDropped += QueueFileDrop;
        _player.FilesDropped += QueueFileDrop;
        _player.SessionError += failure => OnUi(() => HandlePlaybackError(failure));
        _subtitleWatcher.ScanUpdated += scan => OnUi(() => ApplySubtitleScan(scan));
        _saveTimer.Tick += (_, _) => QueueProgressSave();
        _ready = true;
        InitializePlaybackActions();
        InitializeQueueFeatures();
        InitializeSeekPreview();
        InitializePlaybackEnhancements();
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try { InitializePlayer(); StatusText.Text = "准备就绪 · 同名字幕自动加载"; }
        catch (Exception exception) { StatusText.Text = "播放组件尚未就绪：" + exception.Message; Log(exception.ToString()); }
        _videoHost.Visibility = Visibility.Collapsed;
        _saveTimer.Start();
        RestoreCompactMode();
    }

    internal bool ReceiveLaunch(string[] paths)
    {
        if (_closing) return false;
        if (WindowState == WindowState.Minimized)
            ShowWindow(new WindowInteropHelper(this).Handle, 9 /* SW_RESTORE */);
        Activate();
        OpenLaunchPaths(paths);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    private void InitializePlayer()
    {
        if (_player.IsInitialized) return;
        _videoHost.Visibility = Visibility.Visible;
        UpdateLayout();
        _player.ConfigureShortcuts(_nativeShortcuts);
        _player.Initialize(_videoHost.Handle);
        _player.SetVolume(VolumeSlider.Value);
        _player.ApplySubtitleStyle(_previewSubtitleStyle ?? _preferences.Value.SubtitleStyle);
        _player.ApplyVideoSettings(_previewVideoSettings ?? _preferences.Value.VideoSettings);
        ApplyAudioOptions();
    }

    private bool IsActiveSession(PlaybackSession? session) =>
        Playback.IsCurrent(session);

    private void HandlePlaybackError(PlaybackFailure failure)
    {
        if (failure.Session is not null && !IsActiveSession(failure.Session)) return;
        if (failure.IsFatal && (failure.Session is not null || !_player.IsInitialized))
            ResetPlaybackView(closeFile: false, failed: true);
        StatusText.Text = failure.Message;
        Log(failure.Message, failure.IsFatal ? LogLevel.Error : LogLevel.Warning);
    }

    private void MediaLoaded(PlaybackSession session)
    {
        if (!Playback.Loaded(session)) return;
        RunPlayer(() => _player.ApplySubtitleStyle(_previewSubtitleStyle ?? _preferences.Value.SubtitleStyle));
        RunPlayer(() => _player.ApplyVideoSettings(_previewVideoSettings ?? _preferences.Value.VideoSettings));
        var bookmark = _preferences.Value.Bookmarks.GetValueOrDefault(session.Path);
        SetDelay(bookmark?.SubtitleDelay ?? 0);
        SetSecondaryDelay(bookmark?.SecondarySubtitleDelay ?? 0);
        RunPlayer(() => _player.ApplySecondaryStyle(_previewSecondaryStyle ?? _preferences.Value.SecondarySubtitleStyle));
        if (SpeedPicker.SelectedItem is ComboBoxItem speed)
            RunPlayer(() => _player.SetSpeed(double.Parse((string)speed.Tag, CultureInfo.InvariantCulture)));
        StatusText.Text = "正在播放 · 自动监测字幕";
        PlayButton.Content = "⏸";
        OnQueueMediaLoaded();
        StartWithSubtitles(session);
    }

    private void UpdateSnapshot(PlayerSnapshot snapshot)
    {
        var previous = _snapshot;
        snapshot = ReconcileSubtitleSnapshot(snapshot);
        if (!Playback.Apply(snapshot)) return;
        // libmpv reuses its immutable track list until the track-list event changes it.
        bool subtitlesChanged = previous is null || !ReferenceEquals(previous.SubtitleTracks, snapshot.SubtitleTracks)
            || previous.SelectedSubtitleId != snapshot.SelectedSubtitleId
            || previous.SelectedSecondarySubtitleId != snapshot.SelectedSecondarySubtitleId;
        _updatingControls = true;
        try
        {
            if (!SeekSlider.IsAdjusting)
            {
                SeekSlider.Maximum = Math.Max(1, snapshot.Duration);
                SeekSlider.Value = Math.Min(snapshot.Position, SeekSlider.Maximum);
                if (previous is null || (int)previous.Position != (int)snapshot.Position || _seekTextPending)
                {
                    _seekTextPending = false;
                    PositionText.Text = FormatTime(snapshot.Position);
                }
            }
            if (previous?.Duration != snapshot.Duration)
            {
                DurationText.Text = FormatTime(snapshot.Duration);
                SeekSlider.IsEnabled = snapshot.Duration > 0;
            }
            if (previous?.IsPaused != snapshot.IsPaused)
                PlayButton.Content = snapshot.IsPaused ? "▶" : "⏸";
            if (subtitlesChanged) UpdateSubtitlePickers(snapshot);
        }
        finally { _updatingControls = false; }
        if (subtitlesChanged) UpdateActiveSubtitleDisplay();
        if (previous is null || previous.HardwareDecoder != snapshot.HardwareDecoder ||
            previous.UnsupportedHardwareCodec != snapshot.UnsupportedHardwareCodec || previous.Enhancement != snapshot.Enhancement)
            UpdateVideoSettingsDisplay();
    }

    private void AddSubtitle_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _ended) { StatusText.Text = "请先打开一个视频。"; return; }
        var dialog = new OpenFileDialog { Title = "添加字幕", Filter = MediaFiles.SubtitleFilter };
        var session = _session;
        if (dialog.ShowDialog(this) == true && IsActiveSession(session) && !_ended) LoadManualSubtitle(dialog.FileName);
    }

    private void EncodingPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingControls || EncodingPicker.SelectedItem is not ComboBoxItem { Tag: string encoding }) return;
        if (_player.IsInitialized && !RunPlayer(() => _player.SetSubtitleEncoding(encoding))) return;
        _preferences.Value.SubtitleDiscovery = _preferences.Value.SubtitleDiscovery with { TextEncoding = encoding };
        foreach (var track in _snapshot?.SubtitleTracks.Where(t => t.IsExternal) ?? [])
            RunPlayer(() => _player.ReloadSubtitle(track.Id));
        _ = SaveInBackgroundAsync();
        StatusText.Text = "已更新字幕编码";
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _ended) { StatusText.Text = "请先打开一个视频。"; return; }
        if (_currentPath is null) return;
        _rescanRequested = true;
        StatusText.Text = "正在重新扫描字幕目录…";
        RunPlayer(() => _subtitleWatcher.Watch(_currentPath, _preferences.Value.SubtitleDiscovery, immediate: true));
    }

    private void VideoSettings_Click(object sender, RoutedEventArgs e)
    {
        var original = _preferences.Value.VideoSettings.Normalize();
        var dialog = new VideoSettingsWindow(original) { Owner = this };
        _videoSettingsDialog = dialog;
        UpdateVideoSettingsDisplay();
        dialog.PreviewChanged += settings =>
        {
            var candidate = settings.Normalize();
            if (!RunPlayer(() => _player.ApplyVideoSettings(candidate))) return;
            _previewVideoSettings = candidate;
            UpdateVideoSettingsDisplay();
        };
        try
        {
            if (dialog.ShowDialog() == true)
            {
                var candidate = dialog.Settings.Normalize();
                if (RunPlayer(() => _player.ApplyVideoSettings(candidate)))
                {
                    _preferences.Value.VideoSettings = candidate;
                    StatusText.Text = "画质与解码设置已应用";
                    _ = SaveInBackgroundAsync();
                }
            }
        }
        finally
        {
            _videoSettingsDialog = null;
            _previewVideoSettings = null;
            RunPlayer(() => _player.ApplyVideoSettings(_preferences.Value.VideoSettings));
            UpdateVideoSettingsDisplay();
        }
    }

    private void UpdateVideoSettingsDisplay()
    {
        var view = VideoSettingsPresentation.Create(_previewVideoSettings ?? _preferences.Value.VideoSettings, Playback);
        DecoderBadge.Text = view.Badge;
        DecoderBadge.ToolTip = VideoSettingsButton.ToolTip = VideoSettingsControlButton.ToolTip = view.Description;
        VideoSettingsControlButton.Content = view.Quality;
        _videoSettingsDialog?.SetPlaybackStatus(view.Decoder);
        _videoSettingsDialog?.SetEnhancementStatus(view.Enhancement);
    }

    private void SetDelay(double seconds)
    {
        _subtitleDelay = Math.Clamp(Math.Round(seconds, 1), -600, 600);
        if (_player.IsInitialized) RunPlayer(() => _player.SetSubtitleDelay(_subtitleDelay));
        SubtitleDelayText.Text = $"{_subtitleDelay:+0.0;-0.0;0.0} 秒";
        if (_currentPath is not null) GetBookmark().SubtitleDelay = _subtitleDelay;
    }
    private void DelayEarlier_Click(object sender, RoutedEventArgs e) => SetDelay(_subtitleDelay - 0.1);
    private void DelayLater_Click(object sender, RoutedEventArgs e) => SetDelay(_subtitleDelay + 0.1);
    private void DelayReset_Click(object sender, RoutedEventArgs e) => SetDelay(0);

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayback();
    private void TogglePlayback()
    {
        if (_currentPath is null)
        {
            if (QueueList.SelectedItem is QueueEntry selected) PlayFile(selected.Path);
            else if (_queue.Count > 0) PlayFile(_queue[0].Path);
            else OpenVideo_Click(this, new RoutedEventArgs());
            return;
        }
        if (Playback.CanRestart) { PlayFile(_currentPath, resume: false); return; }
        if (_mediaLoaded) RunPlayer(_player.TogglePause);
    }
    private void Previous_Click(object sender, RoutedEventArgs e) => MoveInQueue(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => MoveInQueue(1);
    private void MoveInQueue(int direction) => _ = NavigateQueueAsync(direction, automatic: false);
    private void QueueList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(QueueList, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: QueueEntry entry }) PlayFile(entry.Path);
    }
    private void QueueList_KeyDown(object sender, KeyEventArgs e)
    {
        if (HandleQueueEditorKey(e, QueueList)) return;
        if (e.Key == Key.Enter && QueueList.SelectedItem is QueueEntry entry) { PlayFile(entry.Path); e.Handled = true; }
    }

    private void SidebarTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !ReferenceEquals(e.Source, SidebarTabs)) return;
        SubtitlePicker.IsDropDownOpen = SecondarySubtitlePicker.IsDropDownOpen = EncodingPicker.IsDropDownOpen = false;
        if (PlaylistTab.IsSelected && _queueScrollPending)
        {
            _queueScrollPending = false;
            Dispatcher.BeginInvoke(() =>
            {
                if (!_closing && PlaylistTab.IsSelected && QueueList.SelectedItem is not null)
                    QueueList.ScrollIntoView(QueueList.SelectedItem);
            }, DispatcherPriority.Loaded);
        }
    }
    private void MediaEnded(PlaybackSession session)
    {
        if (!Playback.End(session)) return;
        ClearSeekPreview();
        SeekSlider.IsEnabled = false;
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
        QueueProgressSave();
        MarkQueuePlaying();
        PlayButton.Content = "▶";
        if (!_mediaOpen.IsPending && _folderQueueScan is null) _ = NavigateQueueAsync(1, automatic: true);
    }

    private void UpdateVolumeLabel(double volume)
    {
        VolumeText.Text = $"{volume:0}%";
        MuteButton.Content = volume < 1 ? "静音" : "音量";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        UpdateVolumeLabel(e.NewValue);
        _preferences.Value.Volume = e.NewValue;
        if (_player.IsInitialized && RunPlayer(() => _player.SetVolume(e.NewValue)))
            ShowVolumeOsd(e.NewValue);
    }
    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (VolumeSlider.Value > 0) { _volumeBeforeMute = VolumeSlider.Value; VolumeSlider.Value = 0; }
        else VolumeSlider.Value = Math.Max(1, _volumeBeforeMute);
    }
    private void SpeedPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || SpeedPicker.SelectedItem is not ComboBoxItem item) return;
        var speed = double.Parse((string)item.Tag, CultureInfo.InvariantCulture);
        if (_mediaLoaded && !RunPlayer(() => _player.SetSpeed(speed))) return;
        _preferences.Value.Speed = speed;
        ShowOsd($"播放速度  {speed:0.0#}×");
    }
    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _updatingControls || !_mediaLoaded || _ended) return;
        if (SeekSlider.IsAdjusting)
        {
            _seekTextPending = true;
            PositionText.Text = FormatTime(e.NewValue);
        }
        else if (SeekSlider.IsKeyboardFocusWithin) RunPlayer(() => _player.Seek(e.NewValue));
    }
    private void SeekSlider_AdjustmentCompleted(object? sender, EventArgs e)
    {
        if (!_mediaLoaded || _ended || _closing) return;
        var target = SeekSlider.Value;
        if (RunPlayer(() => _player.Seek(target))) ShowOsd(FormatTime(target));
    }
    private void AutoNext_Changed(object sender, RoutedEventArgs e) { if (_ready) _preferences.Value.AutoNext = AutoNextCheck.IsChecked == true; }

    private void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _ended) { StatusText.Text = "请先播放视频再截图。"; return; }
        var dialog = new SaveFileDialog { Title = "保存视频截图", Filter = "PNG 图片|*.png", FileName = $"{Path.GetFileNameWithoutExtension(_currentPath)}_{DateTime.Now:yyyyMMdd_HHmmss}.png" };
        if (dialog.ShowDialog(this) == true && RunPlayer(() => _player.Screenshot(dialog.FileName))) StatusText.Text = "截图已保存：" + dialog.FileName;
    }
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void ToggleFullscreen() => SetFullscreen(!_fullscreen);

    private void SetFullscreen(bool enabled)
    {
        if (_fullscreen == enabled) return;
        if (_queueWindow is { IsDrawer: true }) _queueWindow.Close();
        _videoClickTimer.Stop();
        ClearSeekPreview();
        if (enabled) RememberWindowOptions();
        SpeedPicker.IsDropDownOpen = SubtitlePicker.IsDropDownOpen = SecondarySubtitlePicker.IsDropDownOpen = EncodingPicker.IsDropDownOpen = false;
        try
        {
            if (enabled)
            {
                _fullscreenWindow.Enter();
                _fullscreen = true;
                _fullscreenOverlayVisibility.Enter(Environment.TickCount64);
                ApplyFullscreenLayout(true);
                _lastFullscreenPointer = null;
                SetFullscreenControlsVisible(_fullscreenOverlayVisibility.IsVisible);
                _fullscreenUiTimer.Start();
            }
            else
            {
                _fullscreenUiTimer.Stop();
                if (FullscreenDragHandle.IsDragging) FullscreenDragHandle.CancelDrag();
                _fullscreenOverlayVisibility.Exit();
                _fullscreen = false;
                ApplyFullscreenLayout(false);
                _fullscreenWindow.Exit();
            }
        }
        catch (Exception exception)
        {
            _fullscreenUiTimer.Stop();
            _fullscreenOverlayVisibility.Exit();
            _fullscreen = false;
            ApplyFullscreenLayout(false);
            try { _fullscreenWindow.Exit(); } catch (Exception restoreError) { Log(restoreError.ToString()); }
            StatusText.Text = "无法切换全屏：" + exception.Message;
            Log(exception.ToString());
        }
    }

    // Kept separate from native window transitions so bounds and restoration can
    // be checked in a detached visual tree without showing a desktop window.
    private void ApplyFullscreenLayout(bool enabled)
    {
        FullscreenDock.Visibility = Visibility.Collapsed;
        VideoSurface.BorderThickness = new Thickness(enabled ? 0 : 1);
        VideoSurface.CornerRadius = new CornerRadius(enabled ? 0 : 10);
        PlaybackPane.RowDefinitions[2].Height = enabled ? new GridLength(0) : GridLength.Auto;
        if (enabled)
        {
            Header.Visibility = Footer.Visibility = Sidebar.Visibility = VideoHeading.Visibility = Visibility.Collapsed;
            RootLayout.RowDefinitions[0].Height = RootLayout.RowDefinitions[3].Height = new GridLength(0);
            RootLayout.RowDefinitions[2].Height = GridLength.Auto;
            SidebarColumn.Width = PlaybackPane.RowDefinitions[0].Height = new GridLength(0);
            ContentBody.Margin = PlaybackPane.Margin = new Thickness(0);

            _fullscreenSubtitlesExpanded = false;
            UpdateSubtitleDetailsButton();
            RootLayout.Children.Remove(PlaybackControls);
            PlaybackPane.Children.Remove(ActiveSubtitleBar);
            if (!FullscreenDockPanel.Children.Contains(ActiveSubtitleBar)) FullscreenDockPanel.Children.Add(ActiveSubtitleBar);
            if (!FullscreenDockPanel.Children.Contains(PlaybackControls)) FullscreenDockPanel.Children.Add(PlaybackControls);
            PlaybackControls.Margin = new Thickness(16, 0, 16, 0);
            ActiveSubtitleBar.Margin = new Thickness(16, 6, 16, 0);
            PlaybackControls.Visibility = ActiveSubtitleBar.Visibility = Visibility.Collapsed;
            ApplyTransportLayout(false);
            UpdateCompactControls(false);
        }
        else
        {
            FullscreenTools.Visibility = FullscreenDragHandle.Visibility = Visibility.Collapsed;
            MoveFullscreenToolsTo(TransportStart);
            FullscreenDockPanel.Children.Remove(PlaybackControls);
            FullscreenDockPanel.Children.Remove(ActiveSubtitleBar);
            if (!RootLayout.Children.Contains(PlaybackControls)) RootLayout.Children.Add(PlaybackControls);
            if (!PlaybackPane.Children.Contains(ActiveSubtitleBar)) PlaybackPane.Children.Add(ActiveSubtitleBar);
            PlaybackControls.Height = double.NaN;
            SeekRow.Height = new GridLength(30);
            ActiveSubtitleBar.Margin = new Thickness(0, 10, 0, 0);
            PlaybackControls.Visibility = Visibility.Visible;
            ApplyWindowedLayout();
        }
        FullscreenButton.Content = enabled ? "退出全屏" : "全屏";
    }

    private void ShowFullscreenControls()
    {
        if (!_fullscreen) return;
        _fullscreenOverlayVisibility.Show(Environment.TickCount64);
        SetFullscreenControlsVisible(true);
    }

    private void HideFullscreenControls(bool pointerAtBottomEdge)
    {
        if (!_fullscreen) return;
        _fullscreenOverlayVisibility.HideManually(pointerAtBottomEdge);
        SetFullscreenControlsVisible(false);
    }

    private void ToggleFullscreenControls()
    {
        if (!_fullscreen) return;
        _fullscreenOverlayVisibility.Toggle(Environment.TickCount64, IsPointerAtBottomEdge());
        SetFullscreenControlsVisible(_fullscreenOverlayVisibility.IsVisible);
    }

    private void SetFullscreenControlsVisible(bool visible)
    {
        if (!_fullscreen) return;
        var restoreFocus = !visible && IsActive && FullscreenDock.IsKeyboardFocusWithin;
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ActiveSubtitleBar.Visibility = visible && _fullscreenSubtitlesExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (FullscreenDock.Visibility == visibility) return;

        if (visible) FitFullscreenTransport(RootLayout.ActualWidth);
        else if (FullscreenDragHandle.IsDragging) FullscreenDragHandle.CancelDrag();
        FullscreenDock.Visibility = PlaybackControls.Visibility = FullscreenTools.Visibility = visibility;
        if (restoreFocus) Keyboard.Focus(this);
    }

    private void UpdateFullscreenControls()
    {
        if (!_fullscreen) return;
        if (!IsActive)
        {
            _fullscreenOverlayVisibility.Suspend();
            SetFullscreenControlsVisible(false);
            return;
        }
        if (GetCursorPos(out var pointer))
        {
            var moved = _lastFullscreenPointer is not { } previous || Math.Abs(pointer.X - previous.X) + Math.Abs(pointer.Y - previous.Y) > 2;
            _lastFullscreenPointer = pointer;
            var local = RootLayout.PointFromScreen(new Point(pointer.X, pointer.Y));
            EvaluateFullscreenPointer(local, moved, FullscreenDock.IsMouseOver, Environment.TickCount64);
        }
    }

    private void EvaluateFullscreenPointer(Point? local, bool moved, bool overlayHovered, long now)
    {
        if (!_fullscreen) return;
        var inside = local is { } point && point.X >= 0 && point.Y >= 0 && point.X < RootLayout.ActualWidth && point.Y < RootLayout.ActualHeight;
        var bottomEdge = inside && local!.Value.Y >= RootLayout.ActualHeight - 12;
        _fullscreenOverlayVisibility.Evaluate(now, moved, inside, bottomEdge,
            overlayHovered || FullscreenDock.IsMouseCaptureWithin || SeekSlider.IsAdjusting || SpeedPicker.IsDropDownOpen ||
            _playbackMenu?.IsOpen == true || IsSeekPreviewVisible);
        SetFullscreenControlsVisible(_fullscreenOverlayVisibility.IsVisible);
    }

    private bool IsPointerAtBottomEdge()
    {
        if (!IsVisible || !GetCursorPos(out var pointer)) return false;
        var local = RootLayout.PointFromScreen(new Point(pointer.X, pointer.Y));
        return local.X >= 0 && local.X < RootLayout.ActualWidth
            && local.Y >= RootLayout.ActualHeight - 12 && local.Y < RootLayout.ActualHeight;
    }

    private void VideoSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInputControlFocused(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount == 2) RunPlaybackAction("toggle-fullscreen");
        else ScheduleVideoClick();
        e.Handled = true;
    }

    private void HandleVideoAction(string action)
    {
        if (!IsActive) return;
        RunPlaybackAction(action);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleShortcut(key, Keyboard.Modifiers, e.IsRepeat)) e.Handled = true;
    }
    private bool HandleShortcut(Key key, ModifierKeys modifiers, bool repeat) =>
        HandleShortcutFrom(key, modifiers, repeat, Keyboard.FocusedElement as DependencyObject);

    private bool HandleShortcutFrom(Key key, ModifierKeys modifiers, bool repeat, DependencyObject? focus)
    {
        var anyDropDown = SpeedPicker.IsDropDownOpen || SubtitlePicker.IsDropDownOpen ||
            SecondarySubtitlePicker.IsDropDownOpen || EncodingPicker.IsDropDownOpen;
        if (key == Key.F11 && modifiers == ModifierKeys.None || key == Key.Enter && modifiers == ModifierKeys.Alt)
        { return RunPlaybackAction("toggle-fullscreen", repeat); }
        if (key == Key.Escape && _fullscreen && !anyDropDown) { SetFullscreen(false); return true; }
        if (anyDropDown) return false;
        if (!_shortcutActions.TryGetValue((key, modifiers), out var action))
        {
            if (modifiers != ModifierKeys.Shift || !_shortcutActions.TryGetValue((key, ModifierKeys.None), out action) ||
                action is not ("toggle-fullscreen" or "toggle-controls")) return false;
        }
        if (action == "toggle-controls" && !_fullscreen) return false;
        // A click leaves keyboard focus on the transport. Arrow keys must not
        // nudge the seek thumb or change playback speed when adjusting volume.
        if (modifiers == ModifierKeys.None && key is Key.Up or Key.Down &&
            action is "volume-up" or "volume-down" && focus == SpeedPicker)
            return RunPlaybackAction(action, repeat);
        if (IsTextEntryFocused(focus)) return false;
        if (modifiers == ModifierKeys.None && IsInputControlFocused(focus))
        {
            if (action is "seek-back" or "seek-forward" or "volume-up" or "volume-down")
            {
                if (focus is not (Button or PlaybackSlider) && !SeekSlider.IsKeyboardFocusWithin && !VolumeSlider.IsKeyboardFocusWithin)
                    return false;
            }
            else if (action is "toggle-pause" or "previous" or "next") return false;
        }
        return RunPlaybackAction(action, repeat);
    }

    private static bool IsInputControlFocused(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is TextBoxBase or ComboBox or ComboBoxItem or Slider or ButtonBase or ListBox or ListBoxItem or TabItem or TabControl) return true;
            current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private static bool IsTextEntryFocused(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is TextBoxBase or ComboBox or ComboBoxItem) return true;
            current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return;
        e.Effects = VideoDropTarget.OpenEffect(e.AllowedEffects);
        e.Handled = true;
    }
    private void Window_Drop(object sender, DragEventArgs e)
    {
        Window_DragOver(sender, e);
        if (!e.Handled || e.Effects == DragDropEffects.None) return;
        if (e.Data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } paths) QueueFileDrop(paths);
        else e.Effects = DragDropEffects.None;
    }

    private void QueueFileDrop(string[] paths) => OnUi(() => HandleFileDrop(paths));

    private PlaybackBookmark GetBookmark() =>
        _history.Bookmark(_currentPath ?? throw new InvalidOperationException("尚未打开视频。"));

    private void UpdateProgress()
    {
        if (_mediaLoaded && _snapshot is not null) GetBookmark().SubtitleDelay = _subtitleDelay;
        _history.Record();
    }

    private void QueueProgressSave()
    {
        UpdateProgress();
        _ = SaveInBackgroundAsync();
    }

    private async Task SaveInBackgroundAsync()
    {
        if (_closing) return;
        bool saved = await _preferences.SaveInBackground().ConfigureAwait(false);
        OnUi(() =>
        {
            _preferences.ApplyRemoteHistoryClears();
            if (!saved)
            {
                StatusText.Text = "本次更改尚未保存，将在下次保存时重试。";
                Log(StatusText.Text, LogLevel.Warning);
            }
        });
    }

    private bool _shutdownComplete;
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownComplete) return;
        e.Cancel = true;
        if (_closing) return;
        IsEnabled = false;
        _ = CloseAfterShutdownAsync();
    }

    private async Task CloseAfterShutdownAsync()
    {
        await ShutdownAsync();
        if (!Dispatcher.HasShutdownStarted)
            await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background);
    }

    // Also used by hidden playback tests. Keep the native host alive while
    // libmpv releases its renderer, even when a driver is slow to exit.
    internal async Task ShutdownAsync()
    {
        _closing = true;
        _subtitleOpen.CancelPending();
        CancelPendingFolderQueueScan();
        _queueAvailability?.Cancel();
        _saveTimer.Stop();
        _performanceTimer.Stop();
        _fullscreenUiTimer.Stop();
        _videoClickTimer.Stop();
        ClearSeekPreview();
        _fullscreenWindow.Dispose();
        RememberWindowOptions();
        UpdateProgress();
        var save = _preferences.SaveInBackground();
        var shutdown = Task.WhenAll(save, _player.DisposeAsync().AsTask(), _thumbnails.DisposeAsync().AsTask(),
            Task.Run(_subtitleWatcher.Dispose));
        try
        {
            if (await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != shutdown)
                Log("退出等待已超过 5 秒，正在等待播放资源释放和配置写入。", LogLevel.Warning);
            await shutdown.ConfigureAwait(false);
            if (!save.Result) Log("退出时保存播放进度失败。");
        }
        catch (Exception error) { Log(error.ToString()); }
        await _log.FlushAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            _videoHost.Dispose();
            _shutdownComplete = true;
        });
    }

    private bool RunPlayer(Action action)
    {
        try { action(); return true; }
        catch (Exception exception) { StatusText.Text = exception.Message; Log(exception.ToString()); return false; }
    }
    private void OnUi(Action action)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() => { if (!_closing) action(); });
    }
    private void Log(string message, LogLevel level = LogLevel.Error,
        [System.Runtime.CompilerServices.CallerMemberName] string source = "") =>
        _log.Write(level, source, message);

    private static bool SamePath(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Max(0, seconds) : 0);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}" : $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";
    }
    private sealed record SubtitleChoice(long Id, string Name);
}
