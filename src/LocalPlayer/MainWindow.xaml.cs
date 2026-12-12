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
    private readonly SubtitleDirectoryWatcher _subtitleWatcher = new();
    private readonly QueueCollection _queue = new();
    private readonly Dictionary<string, SubtitleFileStamp> _loadedSubtitles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoSubtitlePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly NativeVideoHost _videoHost = new();
    private PlayerSnapshot? _snapshot;
    private PlaybackSession? _session;
    private string? _currentPath;
    private bool _mediaLoaded;
    private bool _opening;
    private bool _ready;
    private bool _closing;
    private bool _updatingControls;
    private bool _seeking;
    private bool _ended;
    private bool _fullscreen;
    private readonly FullscreenWindowController _fullscreenWindow;
    private readonly Popup _fullscreenOverlay = new() { AllowsTransparency = true, StaysOpen = true, Focusable = false, Placement = PlacementMode.Relative };
    private readonly StackPanel _fullscreenOverlayPanel = new();
    private readonly Border _fullscreenOverlaySurface;
    private readonly Grid _fullscreenOverlayHeader = new() { Margin = new Thickness(12, 6, 12, 0), Visibility = Visibility.Collapsed };
    private readonly Thumb _fullscreenDragHandle;
    private readonly FullscreenOverlayVisibilityPolicy _fullscreenOverlayVisibility = new();
    private readonly DispatcherTimer _fullscreenUiTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private bool _fullscreenControlsVisible;
    private NativePoint? _lastFullscreenPointer;
    private Point _overlayDragStartPointer;
    private Point _overlayDragStartOffset;
    private FullscreenOverlayPlacement? _overlayDragStartPlacement;
    private double _subtitleDelay;
    private double _volumeBeforeMute = 75;
    private string _trackSignature = "";
    private bool _queueScrollPending;
    private SubtitleStyleSettings? _previewSubtitleStyle;
    private ActiveSubtitlePresentation? _activeSubtitle;
    private VideoPlaybackSettings? _previewVideoSettings;
    private VideoSettingsWindow? _videoSettingsDialog;

    public MainWindow()
    {
        InitializeComponent();
        _fullscreenWindow = new FullscreenWindowController(this);
        _fullscreenOverlayHeader.ColumnDefinitions.Add(new ColumnDefinition());
        _fullscreenOverlayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _fullscreenOverlayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _fullscreenDragHandle = new Thumb
        {
            Name = "FullscreenDragHandle", Cursor = Cursors.SizeAll, MinHeight = 28,
            Template = (ControlTemplate)FindResource("FullscreenDragHandleTemplate"),
            ToolTip = "按住拖动控制条，位置会自动记住；按 H 隐藏或显示"
        };
        System.Windows.Automation.AutomationProperties.SetName(_fullscreenDragHandle, "拖动全屏控制条位置");
        _fullscreenDragHandle.DragStarted += FullscreenOverlay_DragStarted;
        _fullscreenDragHandle.DragDelta += FullscreenOverlay_DragDelta;
        _fullscreenDragHandle.DragCompleted += FullscreenOverlay_DragCompleted;
        var resetOverlay = new Button { Name = "ResetFullscreenOverlayButton", Content = "回到底部", Padding = new Thickness(10, 4, 10, 4), MinHeight = 28, Margin = new Thickness(8, 0, 0, 0), ToolTip = "恢复控制条默认位置" };
        var hideOverlay = new Button { Name = "HideFullscreenOverlayButton", Content = "隐藏", Padding = new Thickness(10, 4, 10, 4), MinHeight = 28, Margin = new Thickness(8, 0, 0, 0), ToolTip = "手动隐藏；鼠标重新移入屏幕底边可唤出" };
        resetOverlay.Click += (_, _) => ResetFullscreenOverlayPosition();
        hideOverlay.Click += (_, _) => HideFullscreenControls(IsPointerAtBottomEdge());
        Grid.SetColumn(resetOverlay, 1);
        Grid.SetColumn(hideOverlay, 2);
        _fullscreenOverlayHeader.Children.Add(_fullscreenDragHandle);
        _fullscreenOverlayHeader.Children.Add(resetOverlay);
        _fullscreenOverlayHeader.Children.Add(hideOverlay);
        _fullscreenOverlayPanel.Children.Add(_fullscreenOverlayHeader);
        _fullscreenOverlaySurface = new Border
        {
            Background = (Brush)FindResource("PanelBackground"), BorderBrush = (Brush)FindResource("BorderColor"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(6),
            Child = _fullscreenOverlayPanel
        };
        ConfigureFullscreenTools();
        System.Windows.Documents.TextElement.SetFontFamily(_fullscreenOverlaySurface, FontFamily);
        System.Windows.Documents.TextElement.SetFontSize(_fullscreenOverlaySurface, FontSize);
        _fullscreenOverlay.Child = _fullscreenOverlaySurface;
        _fullscreenOverlay.PlacementTarget = RootLayout;
        _fullscreenOverlaySurface.PreviewKeyDown += Window_PreviewKeyDown;
        _fullscreenUiTimer.Tick += (_, _) => UpdateFullscreenControls();
        SizeChanged += (_, _) => { if (_fullscreen) PositionFullscreenOverlay(); };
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
        SubtitlePicker.ItemsSource = new[] { new SubtitleChoice(-1, "不显示字幕") };
        SubtitlePicker.SelectedIndex = 0;
        VolumeSlider.Value = _preferences.Value.Volume;
        VolumeText.Text = $"{VolumeSlider.Value:0}%";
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
        _player.FilesDropped += paths => OnUi(() => HandleFileDrop(paths));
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
        if (App.StartupPaths is [var file] && File.Exists(file) && !MediaFiles.IsSubtitle(file))
            OpenWithFolderQueue(file);
        else if (App.StartupPaths.Length > 0) HandleFileDrop(App.StartupPaths);
    }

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

    private void OpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开视频", Multiselect = true,
            Filter = "视频文件|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.flv;*.webm;*.m4v;*.ts;*.mts;*.m2ts;*.mpg;*.mpeg;*.rm;*.rmvb;*.vob;*.ogv;*.3gp;*.asf;*.mxf|所有文件|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        if (dialog.FileNames.Length == 1) OpenWithFolderQueue(dialog.FileName);
        else { SetQueue(dialog.FileNames); PlayFile(dialog.FileNames[0]); }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择视频文件夹" };
        if (dialog.ShowDialog(this) != true) return;
        StatusText.Text = "正在后台读取文件夹中的视频…";
        _ = ScanFolderQueueAsync(dialog.FolderName, expectedPath: null, playFirst: true);
    }

    private void OpenWithFolderQueue(string path)
    {
        path = Path.GetFullPath(path);
        SetQueue(new[] { path });
        PlayFile(path);
        if (SamePath(_currentPath, path) && (_mediaLoaded || _opening))
            _ = ScanFolderQueueAsync(Path.GetDirectoryName(path)!, path, playFirst: false);
    }

    private void SetQueue(IEnumerable<string> paths)
    {
        SetQueueCore(paths);
    }

    private void PlayFile(string path, bool resume = true, bool forceResume = false)
    {
        CancelPendingFolderQueueScan();
        var target = _queue.FirstOrDefault(entry => SamePath(entry.Path, path));
        if (!(target?.RefreshAvailability() ?? File.Exists(path)))
        {
            StatusText.Text = $"视频文件已移动或暂时不可用：{Path.GetFileName(path)}";
            QueueList.SelectedItem = _queue.FirstOrDefault(entry => SamePath(entry.Path, _currentPath));
            return;
        }
        PlaybackSession next;
        try
        {
            path = Path.GetFullPath(path);
            QueueProgressSave();
            InitializePlayer();
            var bookmark = _preferences.Value.Bookmarks.GetValueOrDefault(path);
            var position = forceResume || resume && _preferences.Value.ResumePlayback ? bookmark?.Position ?? 0 : 0;
            next = _player.Open(path, position, waitForSubtitles: true);
        }
        catch (Exception exception)
        {
            if (_session is null) _videoHost.Visibility = Visibility.Collapsed;
            StatusText.Text = $"无法打开 {Path.GetFileName(path)}：{exception.Message}";
            Log(exception.ToString());
            return;
        }
        _session = next;
        _subtitleWatcher.Stop();
        _videoClickTimer.Stop();
        ClearSeekPreview();
        _mediaLoaded = false;
        _opening = true;
        _ended = _stopped = _seeking = false;
        _snapshot = null;
        _currentPath = next.Path;
        MarkQueuePlaying();
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
        _loadedSubtitles.Clear();
        _autoSubtitlePaths.Clear();
        _trackSignature = "";
        _appliedScan = null;
        _rescanRequested = false;
        _subtitleDelay = 0;
        _updatingControls = true;
        var encoding = _preferences.Value.SubtitleDiscovery.TextEncoding;
        SelectEncodingPickerItem(encoding);
        _updatingControls = false;
        RunPlayer(() => _player.SetSubtitleEncoding(encoding));
        RunPlayer(() => _subtitleWatcher.Watch(path, _preferences.Value.SubtitleDiscovery, immediate: true));
        RunPlayer(() => _player.SetABLoop(null, null));
        _loopA = _loopB = null;
        RunPlayer(() => _player.SetLoopFile(_preferences.Value.PlaybackOrder == PlaybackOrder.RepeatOne));
        MediaTitle.Text = Path.GetFileName(path);
        MediaFolder.Text = Path.GetDirectoryName(path);
        Title = $"{MediaTitle.Text} — 本地播放器";
        EmptyState.Visibility = Visibility.Collapsed;
        _videoHost.Visibility = Visibility.Visible;
        QueueList.SelectedItem = target;
        if (PlaylistTab.IsSelected && QueueList.SelectedItem is not null) QueueList.ScrollIntoView(QueueList.SelectedItem);
        else _queueScrollPending = true;
        StatusText.Text = "正在打开视频…";
        SubtitleStatus.Text = "正在查找匹配字幕…";
        SeekSlider.IsEnabled = false;
        SeekSlider.Value = 0;
        PositionText.Text = "00:00";
        DurationText.Text = "00:00";
    }

    private bool IsActiveSession(PlaybackSession? session) =>
        session is not null && _session?.Generation == session.Generation;

    private void HandlePlaybackError(PlaybackFailure failure)
    {
        if (failure.Session is not null && !IsActiveSession(failure.Session)) return;
        if (failure.IsFatal && (failure.Session is not null || !_player.IsInitialized))
            ResetPlaybackView(closeFile: false);
        StatusText.Text = failure.Message;
        Log(failure.Message);
    }

    private void MediaLoaded(PlaybackSession session)
    {
        if (!_opening || !IsActiveSession(session) || _currentPath is null) return;
        _mediaLoaded = true;
        _opening = false;
        _ended = false;
        RunPlayer(() => _player.ApplySubtitleStyle(_previewSubtitleStyle ?? _preferences.Value.SubtitleStyle));
        RunPlayer(() => _player.ApplyVideoSettings(_previewVideoSettings ?? _preferences.Value.VideoSettings));
        var bookmark = _preferences.Value.Bookmarks.GetValueOrDefault(_currentPath);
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
        if (!_mediaLoaded || !IsActiveSession(snapshot.Session)) return;
        if (_ended && snapshot.Duration == 0) return;
        _snapshot = snapshot;
        _updatingControls = true;
        try
        {
            if (!_seeking)
            {
                SeekSlider.Maximum = Math.Max(1, snapshot.Duration);
                SeekSlider.Value = Math.Min(snapshot.Position, SeekSlider.Maximum);
                PositionText.Text = FormatTime(snapshot.Position);
            }
            DurationText.Text = FormatTime(snapshot.Duration);
            SeekSlider.IsEnabled = snapshot.Duration > 0 && !_ended;
            PlayButton.Content = snapshot.IsPaused || _ended ? "▶" : "⏸";
            UpdateSubtitlePickers(snapshot);
        }
        finally { _updatingControls = false; }
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
    }

    private void AddSubtitle_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded) { StatusText.Text = "请先打开一个视频。"; return; }
        var dialog = new OpenFileDialog { Title = "添加字幕", Filter = "字幕文件|*.srt;*.ass;*.ssa;*.vtt;*.idx;*.sub;*.sup|所有文件|*.*" };
        if (dialog.ShowDialog(this) == true) LoadManualSubtitle(dialog.FileName);
    }

    private void LoadManualSubtitle(string path)
    {
        if (SubtitleMatcher.ResolveLoadPath(path) is not { } resolved)
        {
            StatusText.Text = "无法加载字幕。VobSub 字幕需要同名 IDX 和 SUB 文件。";
            return;
        }
        path = resolved;
        if (!RunPlayer(() =>
        {
            if (SubtitleDirectoryWatcher.ReadStamp(path) is not { } stamp)
                throw new IOException("字幕尚未写入完成或暂时不可读，请稍后再试。");
            if (!_loadedSubtitles.ContainsKey(path)) _player.AddSubtitle(path, select: false);
            _loadedSubtitles[path] = stamp;
            var selected = _player.GetSubtitleTracks().First(track => track.IsExternal && SamePath(track.ExternalPath, path));
            ChoosePrimary(selected);
        })) return;
        SubtitleStatus.Text = "已选择：" + Path.GetFileName(path);
    }

    private void EncodingPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingControls || EncodingPicker.SelectedItem is not ComboBoxItem { Tag: string encoding }) return;
        if (_player.IsInitialized && !RunPlayer(() => _player.SetSubtitleEncoding(encoding))) return;
        _preferences.Value.SubtitleDiscovery = _preferences.Value.SubtitleDiscovery with { TextEncoding = encoding };
        foreach (var track in _snapshot?.SubtitleTracks.Where(t => t.IsExternal) ?? [])
            RunPlayer(() => _player.ReloadSubtitle(track.Id));
        _preferences.Save();
        StatusText.Text = "已更新字幕编码";
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded) { StatusText.Text = "请先打开一个视频。"; return; }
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
                    StatusText.Text = _preferences.Save() ? "画质与解码设置已保存" : "设置已应用，但暂时未能保存到磁盘";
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
        var settings = (_previewVideoSettings ?? _preferences.Value.VideoSettings).Normalize();
        var quality = VideoPlaybackOptions.QualityPresets.First(option => option.Id == settings.QualityPreset);
        var requested = VideoPlaybackOptions.Decoders.First(option => option.Id == settings.DecoderMode);
        var qualityName = quality.Name.Replace("（推荐）", "");
        var actual = _ended ? "播放已结束" : !_mediaLoaded || _snapshot is null ? "等待播放" : _snapshot.HardwareDecoder switch
        {
            "no" or "" => settings.DecoderMode == "no" ? "软件解码" : "软件解码（硬解未启用或已回退）",
            "d3d11va" => "D3D11VA 硬解",
            "d3d11va-copy" => "D3D11VA 兼容硬解",
            var other => "硬解 · " + other
        };
        DecoderBadge.Text = qualityName + " · " + actual;
        var description = $"画质：{quality.Name}\n解码选择：{requested.Name}\n实际：{actual}\n{quality.Description}";
        DecoderBadge.ToolTip = description;
        VideoSettingsButton.ToolTip = VideoSettingsControlButton.ToolTip = description;
        VideoSettingsControlButton.Content = qualityName;
        _videoSettingsDialog?.SetPlaybackStatus(_mediaLoaded ? "实际解码：" + actual : "未打开视频，设置将在播放时生效");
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
        if (_ended || _stopped) { PlayFile(_currentPath, resume: false); return; }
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
        if (!_mediaLoaded || _ended || !IsActiveSession(session)) return;
        _ended = true;
        ClearSeekPreview();
        SeekSlider.IsEnabled = false;
        UpdateActiveSubtitleDisplay();
        UpdateVideoSettingsDisplay();
        if (_currentPath is not null) GetBookmark().Position = 0;
        QueueProgressSave();
        MarkQueuePlaying();
        PlayButton.Content = "▶";
        _ = NavigateQueueAsync(1, automatic: true);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        VolumeText.Text = $"{e.NewValue:0}%";
        MuteButton.Content = e.NewValue < 1 ? "静音" : "音量";
        _preferences.Value.Volume = e.NewValue;
        if (_player.IsInitialized && RunPlayer(() => _player.SetVolume(e.NewValue)))
            ShowOsd(e.NewValue < 1 ? "已静音" : $"音量  {e.NewValue:0}%");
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
    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (SeekSlider.IsEnabled) _seeking = true; }
    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => FinishSeek();
    private void SeekSlider_LostMouseCapture(object sender, MouseEventArgs e) => FinishSeek();
    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _updatingControls || !_mediaLoaded) return;
        if (_seeking) PositionText.Text = FormatTime(e.NewValue);
        else if (SeekSlider.IsKeyboardFocusWithin) RunPlayer(() => _player.Seek(e.NewValue));
    }
    private void FinishSeek()
    {
        if (!_seeking) return;
        _seeking = false;
        if (_mediaLoaded && RunPlayer(() => _player.Seek(SeekSlider.Value))) ShowOsd(FormatTime(SeekSlider.Value));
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
                if (_fullscreenOverlayVisibility.IsDragging) _fullscreenDragHandle.CancelDrag();
                _fullscreenOverlayVisibility.Exit();
                _fullscreenOverlay.IsOpen = false;
                _fullscreen = false;
                ApplyFullscreenLayout(false);
                _fullscreenWindow.Exit();
            }
        }
        catch (Exception exception)
        {
            _fullscreenUiTimer.Stop();
            _fullscreenOverlayVisibility.Exit();
            _fullscreenOverlay.IsOpen = false;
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
        _fullscreenOverlay.IsOpen = false;
        Header.Visibility = Footer.Visibility = Sidebar.Visibility = VideoHeading.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        RootLayout.RowDefinitions[0].Height = new GridLength(enabled ? 0 : 76);
        RootLayout.RowDefinitions[2].Height = new GridLength(enabled ? 0 : 120);
        RootLayout.RowDefinitions[3].Height = new GridLength(enabled ? 0 : 34);
        SidebarColumn.Width = new GridLength(enabled ? 0 : 330);
        ContentBody.Margin = enabled ? new Thickness(0) : new Thickness(24, 0, 24, 0);
        PlaybackPane.Margin = enabled ? new Thickness(0) : new Thickness(0, 0, 18, 0);
        PlaybackPane.RowDefinitions[0].Height = new GridLength(enabled ? 0 : 48);
        PlaybackPane.RowDefinitions[2].Height = enabled ? new GridLength(0) : GridLength.Auto;
        VideoSurface.BorderThickness = new Thickness(enabled ? 0 : 1);
        VideoSurface.CornerRadius = new CornerRadius(enabled ? 0 : 10);
        if (enabled)
        {
            _fullscreenSubtitlesExpanded = false;
            _subtitleDetailsButton.Content = "字幕  ▴";
            _fullscreenOverlayHeader.Visibility = Visibility.Collapsed;
            RootLayout.Children.Remove(PlaybackControls);
            PlaybackPane.Children.Remove(ActiveSubtitleBar);
            if (!_fullscreenOverlayPanel.Children.Contains(ActiveSubtitleBar)) _fullscreenOverlayPanel.Children.Add(ActiveSubtitleBar);
            if (!_fullscreenOverlayPanel.Children.Contains(PlaybackControls)) _fullscreenOverlayPanel.Children.Add(PlaybackControls);
            PlaybackControls.Height = 80;
            PlaybackControls.Margin = new Thickness(12, 0, 12, 2);
            ActiveSubtitleBar.Margin = new Thickness(12, 8, 12, 0);
            PlaybackControls.Visibility = ActiveSubtitleBar.Visibility = Visibility.Collapsed;
            // Reset compact decorations now. The owner can still have the
            // *previous* window's width until fullscreen layout is arranged.
            ApplyTransportLayout(false);
            UpdateCompactControls(false);
            _fullscreenControlsVisible = false;
        }
        else
        {
            _fullscreenOverlayHeader.Visibility = Visibility.Collapsed;
            _fullscreenOverlayPanel.Children.Remove(PlaybackControls);
            _fullscreenOverlayPanel.Children.Remove(ActiveSubtitleBar);
            if (!RootLayout.Children.Contains(PlaybackControls)) RootLayout.Children.Add(PlaybackControls);
            if (!PlaybackPane.Children.Contains(ActiveSubtitleBar)) PlaybackPane.Children.Add(ActiveSubtitleBar);
            PlaybackControls.Height = double.NaN;
            PlaybackControls.Margin = new Thickness(24, 15, 24, 0);
            ActiveSubtitleBar.Margin = new Thickness(0, 10, 0, 0);
            PlaybackControls.Visibility = ActiveSubtitleBar.Visibility = Visibility.Visible;
            ApplyWindowedLayout();
            _fullscreenControlsVisible = false;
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
        var restoreKeyboardFocus = !visible && _fullscreenOverlay.IsOpen && IsActive && _fullscreenOverlaySurface.IsKeyboardFocusWithin;
        var wasVisible = _fullscreenControlsVisible;
        _fullscreenControlsVisible = visible;
        _fullscreenOverlayHeader.Visibility = PlaybackControls.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ActiveSubtitleBar.Visibility = visible && _fullscreenSubtitlesExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            if (!wasVisible)
            {
                // A closed Popup can still cache the collapsed children's height.
                // Measure the expanded content before restoring normalized offsets.
                _fullscreenOverlayHeader.InvalidateMeasure();
                ActiveSubtitleBar.InvalidateMeasure();
                PlaybackControls.InvalidateMeasure();
                _fullscreenOverlayPanel.InvalidateMeasure();
                _fullscreenOverlaySurface.InvalidateMeasure();
            }
            PositionFullscreenOverlay();
        }
        // Detached rendering tests never open a Popup or create its native HWND.
        _fullscreenOverlay.IsOpen = visible && IsVisible && IsActive;
        if (restoreKeyboardFocus) Keyboard.Focus(this);
    }

    private void PositionFullscreenOverlay()
    {
        if (!_fullscreen || !_fullscreenControlsVisible || RootLayout.ActualWidth < 1 || RootLayout.ActualHeight < 1) return;
        var width = Math.Max(1, Math.Min(1160, RootLayout.ActualWidth - 32));
        FitFullscreenTransport(width);
        _fullscreenOverlay.Width = _fullscreenOverlaySurface.Width = width;
        _fullscreenOverlaySurface.Measure(new Size(width, double.PositiveInfinity));
        var height = _fullscreenOverlaySurface.DesiredSize.Height;
        var offset = FullscreenOverlayGeometry.Resolve(RootLayout.ActualWidth, RootLayout.ActualHeight, width, height,
            _preferences.Value.FullscreenOverlayPlacement);
        _fullscreenOverlay.HorizontalOffset = offset.X;
        _fullscreenOverlay.VerticalOffset = offset.Y;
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
            EvaluateFullscreenPointer(local, moved, _fullscreenOverlaySurface.IsMouseOver, Environment.TickCount64);
        }
    }

    private void EvaluateFullscreenPointer(Point? local, bool moved, bool overlayHovered, long now)
    {
        if (!_fullscreen) return;
        var inside = local is { } point && point.X >= 0 && point.Y >= 0 && point.X < RootLayout.ActualWidth && point.Y < RootLayout.ActualHeight;
        var bottomEdge = inside && local!.Value.Y >= RootLayout.ActualHeight - 12;
        _fullscreenOverlayVisibility.Evaluate(now, moved, inside, bottomEdge,
            overlayHovered || _fullscreenOverlaySurface.IsMouseCaptureWithin || _seeking || SpeedPicker.IsDropDownOpen ||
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

    private void FullscreenOverlay_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (!_fullscreen) return;
        _overlayDragStartPlacement = _preferences.Value.FullscreenOverlayPlacement;
        _overlayDragStartOffset = new Point(_fullscreenOverlay.HorizontalOffset, _fullscreenOverlay.VerticalOffset);
        _overlayDragStartPointer = GetCursorPos(out var pointer)
            ? RootLayout.PointFromScreen(new Point(pointer.X, pointer.Y)) : new Point();
        _fullscreenOverlayVisibility.BeginDrag(Environment.TickCount64);
        SetFullscreenControlsVisible(true);
    }

    private void FullscreenOverlay_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_fullscreen || !_fullscreenOverlayVisibility.IsDragging) return;
        if (GetCursorPos(out var pointer))
        {
            // Screen-based displacement avoids feedback from moving the captured
            // Thumb's own HWND underneath the pointer while the Popup is dragged.
            var local = RootLayout.PointFromScreen(new Point(pointer.X, pointer.Y));
            ApplyOverlayDrag(_overlayDragStartOffset.X + local.X - _overlayDragStartPointer.X,
                _overlayDragStartOffset.Y + local.Y - _overlayDragStartPointer.Y);
        }
    }

    private void ApplyOverlayDrag(double left, double top)
    {
        if (!_fullscreen || !_fullscreenControlsVisible) return;
        PositionFullscreenOverlay();
        _preferences.Value.FullscreenOverlayPlacement = FullscreenOverlayGeometry.FromOffset(
            RootLayout.ActualWidth, RootLayout.ActualHeight, _fullscreenOverlay.Width,
            _fullscreenOverlaySurface.DesiredSize.Height, left, top);
        PositionFullscreenOverlay();
    }

    private void FullscreenOverlay_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled && _overlayDragStartPlacement is not null)
            _preferences.Value.FullscreenOverlayPlacement = _overlayDragStartPlacement;
        _overlayDragStartPlacement = null;
        _fullscreenOverlayVisibility.EndDrag(Environment.TickCount64);
        if (_fullscreen) PositionFullscreenOverlay();
        if (!e.Canceled) _preferences.Save();
    }

    private void ResetFullscreenOverlayPosition()
    {
        _preferences.Value.FullscreenOverlayPlacement = new();
        PositionFullscreenOverlay();
        if (_fullscreen) ShowFullscreenControls();
        StatusText.Text = _preferences.Save() ? "全屏控制条已恢复到底部" : "位置已恢复，但暂时未能保存";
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
    private bool HandleShortcut(Key key, ModifierKeys modifiers, bool repeat)
    {
        var anyDropDown = SpeedPicker.IsDropDownOpen || SubtitlePicker.IsDropDownOpen ||
            SecondarySubtitlePicker.IsDropDownOpen || EncodingPicker.IsDropDownOpen;
        if (key == Key.F11 && modifiers == ModifierKeys.None || key == Key.Enter && modifiers == ModifierKeys.Alt)
        { return RunPlaybackAction("toggle-fullscreen", repeat); }
        if (key == Key.Escape && _fullscreen && !anyDropDown) { SetFullscreen(false); return true; }
        if (anyDropDown || IsTextEntryFocused(Keyboard.FocusedElement as DependencyObject)) return false;
        if (!_shortcutActions.TryGetValue((key, modifiers), out var action))
        {
            if (modifiers != ModifierKeys.Shift || !_shortcutActions.TryGetValue((key, ModifierKeys.None), out action) ||
                action is not ("toggle-fullscreen" or "toggle-controls")) return false;
        }
        if (action == "toggle-controls" && !_fullscreen) return false;
        if (modifiers == ModifierKeys.None && IsInputControlFocused())
        {
            if (action is "seek-back" or "seek-forward")
            {
                if (!SeekSlider.IsKeyboardFocusWithin && Keyboard.FocusedElement is not Button) return false;
            }
            else if (action is "volume-up" or "volume-down" or "toggle-pause" or "previous" or "next") return false;
        }
        return RunPlaybackAction(action, repeat);
    }

    private static bool IsInputControlFocused() => IsInputControlFocused(Keyboard.FocusedElement as DependencyObject);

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
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        HandleFileDrop(paths);
        e.Handled = true;
    }

    private void HandleFileDrop(string[] paths)
    {
        paths = paths.Where(path => Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path))).ToArray();
        if (paths.Length == 0) return;
        if (paths.Length == 1 && MediaFiles.IsSubtitle(paths[0])) { if (_mediaLoaded) LoadManualSubtitle(paths[0]); else StatusText.Text = "请先打开视频，再拖入字幕。"; return; }
        if (paths.Any(Directory.Exists))
        {
            StatusText.Text = "正在后台读取文件夹中的视频…";
            _ = ScanSourcesAsync(token => Task.Run(() => MediaFiles.ExpandSelection(paths, token), token),
                expectedPath: null, playFirst: true);
            return;
        }
        var videos = paths.Where(File.Exists).Where(MediaFiles.IsVideo).ToArray();
        if (videos.Length == 1) OpenWithFolderQueue(videos[0]);
        else if (videos.Length > 1) { SetQueue(videos); PlayFile(videos[0]); }
        else StatusText.Text = "请拖入视频文件、视频文件夹或字幕文件。";
    }

    private PlaybackBookmark GetBookmark()
    {
        if (_currentPath is null) throw new InvalidOperationException("尚未打开视频。");
        if (!_preferences.Value.Bookmarks.TryGetValue(_currentPath, out var bookmark))
            _preferences.Value.Bookmarks[_currentPath] = bookmark = new PlaybackBookmark();
        return bookmark;
    }
    private void UpdateProgress()
    {
        if (_mediaLoaded && _currentPath is not null && _snapshot is not null)
        {
            var bookmark = GetBookmark();
            if (ShouldRecordResumeProgress())
            {
                bookmark.LastPlayedUtc = PlaybackActivityUtc();
                bookmark.Position = CurrentResumePosition();
            }
            bookmark.SubtitleDelay = _subtitleDelay;
        }
        RecordRecentPlayback();
    }
    private void SaveProgress()
    {
        UpdateProgress();
        if (!_preferences.Save()) Log("保存播放进度失败。");
    }
    private void QueueProgressSave()
    {
        UpdateProgress();
        _ = SaveInBackgroundAsync();
    }
    private async Task SaveInBackgroundAsync()
    {
        bool saved = await _preferences.SaveInBackground().ConfigureAwait(false);
        OnUi(() =>
        {
            _preferences.ApplyRemoteHistoryClears();
            if (!saved) StatusText.Text = "本次更改尚未保存，将在下次保存时重试。";
        });
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        _closing = true;
        CancelPendingFolderQueueScan();
        _queueAvailability?.Cancel();
        _saveTimer.Stop();
        _fullscreenUiTimer.Stop();
        _videoClickTimer.Stop();
        ClearSeekPreview();
        _thumbnails.Dispose();
        _fullscreenOverlay.IsOpen = false;
        _fullscreenWindow.Dispose();
        RememberWindowOptions();
        SaveProgress();
        _subtitleWatcher.Dispose();
        _player.Dispose();
        _videoHost.Dispose();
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
    private void Log(string message)
    {
        try { Directory.CreateDirectory(_preferences.DataDirectory); File.AppendAllText(Path.Combine(_preferences.DataDirectory, "session.log"), $"{DateTime.Now:O} {message}{Environment.NewLine}"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
    private static bool SamePath(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Max(0, seconds) : 0);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}" : $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";
    }
    private sealed record SubtitleChoice(long Id, string Name);
}
