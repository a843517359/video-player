using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

namespace LocalPlayer;

public partial class MainWindow
{
    private ContextMenu? _playbackMenu;
    private double? _loopA;
    private double? _loopB;

    private void PlaybackMenu_Click(object sender, RoutedEventArgs e) => OpenPlaybackMenu(PlaybackMenuButton);

    private void OpenPlaybackMenu(FrameworkElement? anchor = null)
    {
        if (!IsVisible || !IsActive) return;
        _playbackMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        var menu = new ContextMenu
        {
            PlacementTarget = anchor ?? RootLayout,
            Placement = anchor is null ? PlacementMode.MousePoint : PlacementMode.Top,
            FontFamily = FontFamily,
            FontSize = FontSize,
        };
        _playbackMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(_playbackMenu, menu)) _playbackMenu = null; };
        var hasVideo = _mediaLoaded && !_ended;
        var openedSession = _session;
        if (hasVideo && _player.AudioOutputFailed)
            AddCommand(menu, "切回系统默认声音", () => SelectAudioDevice("auto"));
        if (SuggestedPreset is { } suggestion)
            AddCommand(menu, $"持续丢帧，切换到{QualityLabel(suggestion)}", () => ApplySuggestion(suggestion));
        var open = AddMenu(menu, "打开");
        AddCommand(open, "打开视频…", () => OpenVideo_Click(this, new()), "open");
        AddCommand(open, "打开文件夹…", () => OpenFolder_Click(this, new()), "open-folder");
        AddCommand(open, "继续观看", ContinueRecentPlayback);
        AddCommand(open, "最近播放…", ShowHistory);

        var playback = AddMenu(menu, "播放");
        AddCommand(playback, _snapshot?.IsPaused == false && hasVideo ? "暂停" : "播放", TogglePlayback, "toggle-pause");
        AddCommand(playback, "停止", () => StopPlayback(closeFile: false), "stop", hasVideo || _opening);
        AddCommand(playback, "关闭当前视频", () => StopPlayback(closeFile: true), "close", _currentPath is not null);
        AddCommand(playback, "从头播放", () => PlayFile(_currentPath!, resume: false), null, _currentPath is not null);
        playback.Items.Add(new Separator());
        AddCommand(playback, "上一集", () => MoveInQueue(-1), "previous", _queue.Count > 0);
        AddCommand(playback, "下一集", () => MoveInQueue(1), "next", _queue.Count > 0);
        AddCommand(playback, "跳到时间…", ShowJumpToTime, "jump", hasVideo);
        AddCommand(playback, "保存截图…", () => Screenshot_Click(this, new()), "screenshot", hasVideo);
        var chapters = AddMenu(playback, "章节", hasVideo);
        if (hasVideo)
        {
            RunPlayer(() =>
            {
                foreach (var chapter in _player.GetChapters())
                    AddCommand(chapters, $"{FormatTime(chapter.Time)}  {chapter.Title}", () => RunPlayer(() => _player.SeekChapter(chapter.Index)));
            });
        }
        if (chapters.Items.Count == 0) AddCommand(chapters, "无章节", () => { }, null, false);
        var order = AddMenu(playback, "播放顺序");
        AddChoice(order, "顺序播放", _preferences.Value.PlaybackOrder == PlaybackOrder.Sequential, () => SetPlaybackOrder(PlaybackOrder.Sequential));
        AddChoice(order, "单集循环", _preferences.Value.PlaybackOrder == PlaybackOrder.RepeatOne, () => SetPlaybackOrder(PlaybackOrder.RepeatOne));
        AddChoice(order, "列表循环", _preferences.Value.PlaybackOrder == PlaybackOrder.RepeatQueue, () => SetPlaybackOrder(PlaybackOrder.RepeatQueue));
        AddChoice(order, "随机播放", _preferences.Value.PlaybackOrder == PlaybackOrder.Shuffle, () => SetPlaybackOrder(PlaybackOrder.Shuffle));
        var ab = AddMenu(playback, "A–B 片段循环", hasVideo);
        AddCommand(ab, _loopA is { } a ? $"设置 A 点（{FormatTime(a)}）" : "把当前时间设为 A 点", SetLoopStart);
        AddCommand(ab, _loopB is { } b ? $"设置 B 点（{FormatTime(b)}）" : "把当前时间设为 B 点", SetLoopEnd, null, _loopA is not null);
        AddCommand(ab, "清除 A–B 循环", ClearABLoop, null, _loopA is not null);

        var audio = AddMenu(menu, "声音");
        var tracks = AddMenu(audio, "音轨", hasVideo);
        IReadOnlyList<AudioTrackInfo> availableTracks = [];
        if (hasVideo)
        {
            RunPlayer(() =>
            {
                availableTracks = _player.GetAudioTracks();
                foreach (var track in availableTracks)
                    AddChoice(tracks, $"{track.Title} {track.Language}".Trim(), track.IsSelected,
                        () => { if (IsActiveSession(openedSession)) ChooseAudioTrack(track); });
            });
        }
        if (tracks.Items.Count == 0) AddCommand(tracks, "无可选音轨", () => { }, null, false);
        var preferred = AudioLanguages.Normalize(_preferences.Value.PreferredAudioLanguage);
        var languages = AddMenu(audio, "首选语言 · " + AudioLanguages.Label(preferred));
        AddChoice(languages, "跟随影片默认音轨", preferred.Length == 0, () => SetPreferredAudio(""));
        foreach (var language in new[] { "zh", "yue", "ja", "en", "ko", "de", "fr", "es", "ru", preferred }
                 .Concat(availableTracks.Select(track => AudioLanguages.Normalize(track.Language)))
                 .Where(id => id.Length > 0).Distinct())
            AddChoice(languages, AudioLanguages.Label(language), language == preferred, () => SetPreferredAudio(language));
        var devices = AddMenu(audio, "输出设备", _player.IsInitialized);
        if (_player.IsInitialized)
        {
            RunPlayer(() =>
            {
                var current = _player.CurrentAudioDevice;
                AddChoice(devices, "系统默认", current == "auto", () => SelectAudioDevice("auto"));
                foreach (var device in _player.GetAudioDevices().Where(device => device.Name != "auto"))
                    AddChoice(devices, string.IsNullOrWhiteSpace(device.Description) ? device.Name : device.Description,
                        current == device.Name, () => SelectAudioDevice(device.Name));
            });
        }
        var channels = AddMenu(audio, "声道", _player.IsInitialized);
        foreach (var (id, label) in new[] { ("auto", "自动"), ("stereo", "立体声"), ("mono", "单声道"), ("left", "仅左声道"), ("right", "仅右声道") })
        {
            AddChoice(channels, label, _preferences.Value.AudioChannels == id, () =>
            {
                if (RunPlayer(() => _player.SetAudioChannelMode(id))) _preferences.Value.AudioChannels = id;
            });
        }
        AddCommand(audio, $"音画同步…（{_preferences.Value.AudioDelay:+0.00;-0.00;0.00} 秒）", ShowAudioDelay, null, _player.IsInitialized);
        AddCommand(audio, "静音 / 恢复", () => Mute_Click(this, new()), "toggle-mute");

        var subtitles = AddMenu(menu, "字幕");
        var primary = AddMenu(subtitles, "主字幕", hasVideo);
        var secondary = AddMenu(subtitles, "第二字幕", hasVideo);
        AddChoice(primary, "关闭主字幕", _snapshot?.SelectedSubtitleId < 0, () => SelectPrimarySubtitle(-1));
        AddChoice(secondary, "关闭第二字幕", _snapshot?.SelectedSecondarySubtitleId < 0, () => SelectSecondSubtitle(-1));
        foreach (var track in _snapshot?.SubtitleTracks ?? [])
        {
            var label = $"{(track.IsExternal ? "外置" : "内嵌")} · {track.Title}";
            AddChoice(primary, label, track.Id == _snapshot?.SelectedSubtitleId, () => SelectPrimarySubtitle(track.Id));
            if (track.Id != _snapshot?.SelectedSubtitleId)
                AddChoice(secondary, label, track.Id == _snapshot?.SelectedSecondarySubtitleId, () => SelectSecondSubtitle(track.Id));
        }
        AddCommand(subtitles, "添加字幕…", () => AddSubtitle_Click(this, new()), "add-subtitle", hasVideo);
        AddCommand(subtitles, "恢复主字幕自动选择", () => RestoreAutoSubtitles_Click(this, new()), null, hasVideo);
        AddCommand(subtitles, "主字幕样式…", () => ShowSubtitleStyle(false));
        AddCommand(subtitles, "第二字幕样式…", () => ShowSubtitleStyle(true));
        void DelayMenu(string label, Func<double> getDelay, Action<double> setDelay)
        {
            var group = AddMenu(subtitles, $"{label}延迟 · {getDelay():+0.0;-0.0;0.0} 秒", hasVideo);
            void Adjust(double delta)
            {
                if (!IsActiveSession(openedSession)) return;
                setDelay(delta == 0 ? 0 : getDelay() + delta);
                ShowOsd($"{label}延迟  {getDelay():+0.0;-0.0;0.0} 秒");
            }
            AddCommand(group, "提前 0.1 秒", () => Adjust(-0.1));
            AddCommand(group, "延后 0.1 秒", () => Adjust(0.1));
            AddCommand(group, "重置", () => Adjust(0));
        }
        DelayMenu("主字幕", () => _subtitleDelay, SetDelay);
        DelayMenu("第二字幕", () => _secondaryDelay, SetSecondaryDelay);
        AddCommand(subtitles, "查找与语言偏好…", ShowSubtitlePreferences);

        AddCommand(menu, "播放队列…", ShowQueueWindow, "queue");
        AddCommand(menu, "媒体信息…", ShowMediaInformation, "info", hasVideo);
        AddCommand(menu, "播放性能…", ShowPerformance);
        var view = AddMenu(menu, "窗口");
        AddCommand(view, _fullscreen ? "退出全屏" : "全屏", ToggleFullscreen, "toggle-fullscreen");
        AddChoice(view, "收起侧栏", WindowOptions.SidebarHidden, ToggleSidebar);
        AddChoice(view, "精简模式", WindowOptions.Compact, ToggleCompactMode);
        AddChoice(view, "窗口置顶", WindowOptions.AlwaysOnTop, ToggleAlwaysOnTop);
        AddCommand(view, "画质与解码…", () => VideoSettings_Click(this, new()));
        AddCommand(menu, "播放设置与快捷键…", ShowPlaybackPreferences);
        menu.IsOpen = true;
    }

    private static MenuItem AddMenu(ItemsControl parent, string title, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = new TextBlock { Text = title, MaxWidth = 450, TextTrimming = TextTrimming.CharacterEllipsis },
            IsEnabled = enabled
        };
        System.Windows.Automation.AutomationProperties.SetName(item, title);
        parent.Items.Add(item);
        return item;
    }

    private void AddCommand(ItemsControl parent, string title, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = AddMenu(parent, title, enabled);
        if (shortcut is not null) item.InputGestureText = CurrentShortcut(shortcut);
        // Close the menu before showing a dialog or changing the video layout.
        item.Click += (_, _) => Dispatcher.BeginInvoke(action);
    }

    private void AddChoice(ItemsControl parent, string title, bool selected, Action action)
    {
        var item = AddMenu(parent, title);
        item.IsCheckable = true;
        item.IsChecked = selected;
        item.Click += (_, _) => Dispatcher.BeginInvoke(action);
    }

    private void SelectAudioDevice(string id)
    {
        if (!RunPlayer(() => _player.SetAudioDevice(id))) return;
        _preferences.Value.AudioDevice = id;
        _ = SaveInBackgroundAsync();
        ShowOsd(id == "auto" ? "正在切回系统默认声音" : "正在切换声音输出");
    }

    private void ChooseAudioTrack(AudioTrackInfo track)
    {
        if (!RunPlayer(() => _player.SelectAudioTrack(track.Id))) return;
        var language = AudioLanguages.Normalize(track.Language);
        if (language.Length == 0)
        {
            ShowOsd("已切换音轨 · 未标注语言，仅用于本片");
            return;
        }
        var title = track.Title == $"音轨 {track.Id}" ? "" : track.Title;
        RememberAudioPreference(language, title);
        ShowOsd($"已选 {track.Title} · 后续优先{AudioLanguages.Label(language)}");
    }

    private void RememberAudioPreference(string language, string title)
    {
        _preferences.Value.PreferredAudioLanguage = language;
        _preferences.Value.PreferredAudioTitle = title;
        _player.SetAudioPreference(language, title);
        _ = SaveInBackgroundAsync();
    }

    private void SetPreferredAudio(string language)
    {
        RememberAudioPreference(language, "");
        if (language.Length == 0)
        {
            StatusText.Text = "下次打开视频时跟随影片默认音轨";
            ShowOsd(StatusText.Text);
            return;
        }
        var label = AudioLanguages.Label(language);
        AudioTrackInfo? match = null;
        if (_mediaLoaded && !_ended && !RunPlayer(() =>
            {
                match = AudioLanguages.Match(_player.GetAudioTracks(), language, "");
                if (match is not null && !match.IsSelected) _player.SelectAudioTrack(match.Id);
            })) return;
        StatusText.Text = match is null ? $"后续优先{label} · 当前没有匹配音轨" : $"已选择{label}，后续影片沿用";
        ShowOsd(StatusText.Text);
    }

    private void ToggleAlwaysOnTop()
    {
        if (_fullscreen) SetFullscreen(false);
        Topmost = WindowOptions.AlwaysOnTop = !WindowOptions.AlwaysOnTop;
        _ = SaveInBackgroundAsync();
    }

    private void SetPlaybackOrder(PlaybackOrder order)
    {
        if (order != _preferences.Value.PlaybackOrder)
        {
            CancelQueueNavigation();
            _navigator.Reset(_mediaLoaded ? _currentPath : null);
        }
        _preferences.Value.PlaybackOrder = order;
        if (_mediaLoaded) RunPlayer(() => _player.SetLoopFile(order == PlaybackOrder.RepeatOne));
        UpdatePlayOrderControls();
        _ = SaveInBackgroundAsync();
    }

    private void UpdatePlayOrderControls()
    {
        AutoNextCheck.IsEnabled = _preferences.Value.PlaybackOrder == PlaybackOrder.Sequential;
        AutoNextCheck.ToolTip = AutoNextCheck.IsEnabled ? "顺序播放时，播完自动打开队列中的下一集" : "当前由循环或随机模式决定下一集";
    }

    private void SetLoopStart()
    {
        if (!RunPlayer(() => _player.SetABLoop(null, null))) return;
        _loopA = _snapshot?.Position;
        _loopB = null;
    }

    private void SetLoopEnd()
    {
        if (_loopA is not { } a || _snapshot?.Position is not { } b || Math.Abs(a - b) < 0.1)
        {
            StatusText.Text = "请先设定 A 点，再移动到另一个时间设定 B 点";
            return;
        }
        if (!RunPlayer(() => _player.SetABLoop(Math.Min(a, b), Math.Max(a, b)))) return;
        _loopA = Math.Min(a, b);
        _loopB = Math.Max(a, b);
    }

    private void ClearABLoop()
    {
        if (!RunPlayer(() => _player.SetABLoop(null, null))) return;
        _loopA = _loopB = null;
    }

    private void ShowJumpToTime()
    {
        if (!_mediaLoaded || _ended || _snapshot is not { } current || current.Duration <= 0) return;
        ShowNumberDialog("跳到时间", "输入秒数，或输入 分:秒 / 时:分:秒", FormatTime(current.Position),
            value => ParsePosition(value, current.Duration), seconds => RunPlayer(() => _player.Seek(seconds)));
    }

    private static double? ParsePosition(string value, double duration)
    {
        var parts = value.Trim().Split(':');
        if (parts.Length > 3) return null;
        double seconds = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ||
                number < 0 || (i > 0 && number >= 60) || (i < parts.Length - 1 && number % 1 != 0)) return null;
            seconds = seconds * 60 + number;
        }
        return double.IsFinite(seconds) && seconds <= duration ? seconds : null;
    }

    private void ShowAudioDelay()
    {
        ShowNumberDialog("音画同步", "秒数（−10 至 10）。正数让声音延后，负数让声音提前。",
            _preferences.Value.AudioDelay.ToString("0.00", CultureInfo.InvariantCulture),
            value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var delay) && delay is >= -10 and <= 10 ? delay : null,
            delay =>
            {
                if (RunPlayer(() => _player.SetAudioDelay(delay))) _preferences.Value.AudioDelay = delay;
            });
    }

    private Window NewPlaybackDialog(string title, double width) => new()
    {
        Owner = this, Title = title, Width = width, SizeToContent = SizeToContent.Height, MaxHeight = 700,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        FontFamily = FontFamily, FontSize = FontSize, Background = (System.Windows.Media.Brush)FindResource("PageBackground"),
        Foreground = Foreground,
    };

    private void ShowNumberDialog(string title, string label, string initial, Func<string, double?> parse, Action<double> apply)
    {
        var dialog = NewPlaybackDialog(title, 420);
        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        var input = new TextBox { Text = initial, Margin = new Thickness(0, 12, 0, 12), Padding = new Thickness(8) };
        System.Windows.Automation.AutomationProperties.SetName(input, title);
        content.Children.Add(input);
        var error = new TextBlock
        {
            Text = "输入值无效或超出范围", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8),
            Foreground = (System.Windows.Media.Brush)FindResource("ErrorText"),
        };
        input.TextChanged += (_, _) => error.Visibility = Visibility.Collapsed;
        content.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "确定", IsDefault = true, MinWidth = 80, Style = (Style)FindResource("AccentButton") };
        double result = 0;
        ok.Click += (_, _) =>
        {
            if (parse(input.Text) is not { } parsed) { error.Visibility = Visibility.Visible; return; }
            result = parsed;
            dialog.DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (dialog.ShowDialog() == true) { apply(result); _ = SaveInBackgroundAsync(); }
    }

    private void ShowMediaInformation()
    {
        if (!_mediaLoaded || _ended) return;
        IReadOnlyList<(string Label, string Value)> details = [];
        if (!RunPlayer(() => details = _player.GetMediaInfo())) return;
        var dialog = NewPlaybackDialog("媒体信息", 640);
        var panel = new DockPanel { Margin = new Thickness(20) };
        var close = new Button { Content = "关闭", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close);
        var text = new TextBox
        {
            Text = string.Join(Environment.NewLine, details.Select(pair => $"{pair.Label}  {pair.Value}")),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(12), MaxHeight = 570,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
        };
        panel.Children.Add(text);
        dialog.Content = panel;
        dialog.ShowDialog();
    }
}
