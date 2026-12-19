using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalPlayer.Infrastructure;
using LocalPlayer.Subtitles;
using LocalPlayer.Views;

namespace LocalPlayer;

public partial class MainWindow
{
    private void SelectEncodingPickerItem(string value)
    {
        EncodingPicker.SelectedItem = EncodingPicker.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(value, item.Tag as string, StringComparison.OrdinalIgnoreCase))
            ?? (ComboBoxItem)EncodingPicker.Items[0];
    }

    private void SubtitlePreferences_Click(object sender, RoutedEventArgs e) => ShowSubtitlePreferences();

    private void ShowSubtitlePreferences()
    {
        var previous = _preferences.Value.SubtitleDiscovery;
        var dialog = new SubtitlePreferencesWindow(previous) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var selected = dialog.Settings;
        if (_player.IsInitialized && selected.TextEncoding != previous.TextEncoding &&
            !RunPlayer(() => _player.SetSubtitleEncoding(selected.TextEncoding))) return;
        _preferences.Value.SubtitleDiscovery = selected;
        _updatingControls = true;
        try { SelectEncodingPickerItem(selected.TextEncoding); }
        finally { _updatingControls = false; }
        if (_mediaLoaded && !_ended && _currentPath is { } path)
        {
            if (selected.TextEncoding != previous.TextEncoding)
            {
                foreach (var track in _snapshot?.SubtitleTracks.Where(track => track.IsExternal) ?? [])
                    RunPlayer(() => _player.ReloadSubtitle(track.Id));
            }
            _rescanRequested = true;
            _subtitleWatcher.Watch(path, selected, immediate: true);
        }
        _ = SaveInBackgroundAsync();
    }

    private void ShowPlaybackPreferences()
    {
        var preferences = _preferences.Value;
        var dialog = NewPlaybackDialog("播放设置与快捷键", 560);
        var root = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel();
        var resume = new CheckBox
        {
            Content = "打开已看过的视频时自动续播", IsChecked = preferences.ResumePlayback,
            Margin = new Thickness(0, 0, 0, 12)
        };
        header.Children.Add(resume);
        header.Children.Add(new TextBlock
        {
            Text = $"轻按快进或快退键跳转 {KeyboardSeekSeconds} 秒，长按连续跳转，松开即停。\n点击快捷键输入框后按下新组合键，点击 × 可取消绑定。\nF11、Alt+Enter 和 Esc 用于全屏操作。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12)
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new StackPanel();
        var error = new TextBlock { Foreground = (System.Windows.Media.Brush)FindResource("ErrorText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) };
        footer.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var reset = new Button { Content = "恢复默认快捷键", Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "保存", IsDefault = true, Style = (Style)FindResource("AccentButton") };
        buttons.Children.Add(reset);
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var rows = new StackPanel();
        var editors = new Dictionary<string, TextBox>();
        foreach (var (action, label, _) in PlaybackShortcuts.Actions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var edit = new TextBox { Text = CurrentShortcut(action), IsReadOnly = true, Width = 145, Padding = new Thickness(7, 5, 7, 5) };
            System.Windows.Automation.AutomationProperties.SetName(edit, label);
            var clear = new Button { Content = "×", Padding = new Thickness(8, 2, 8, 2), MinHeight = 0, Margin = new Thickness(6, 0, 6, 0), ToolTip = $"取消绑定：{label}" };
            clear.Click += (_, _) => edit.Text = "";
            edit.PreviewKeyDown += (sender, e) =>
            {
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key is Key.Tab or Key.Escape) return;
                e.Handled = true;
                if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift) return;
                var value = PlaybackShortcuts.ToDisplay(key, Keyboard.Modifiers);
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows) ||
                    !PlaybackShortcuts.TryGetKeys(value, out _, out _, out _))
                {
                    error.Text = "这个组合键不能绑定。";
                    return;
                }
                edit.Text = value;
                error.Text = "";
            };
            editors[action] = edit;
            DockPanel.SetDock(clear, Dock.Right);
            DockPanel.SetDock(edit, Dock.Right);
            row.Children.Add(clear);
            row.Children.Add(edit);
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            rows.Children.Add(row);
        }
        reset.Click += (_, _) =>
        {
            foreach (var (action, _, initial) in PlaybackShortcuts.Actions) editors[action].Text = initial;
            error.Text = "";
        };
        root.Children.Add(new ScrollViewer { Content = rows, Height = 345, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = root;
        Dictionary<string, string> shortcuts = new();
        save.Click += (_, _) =>
        {
            var used = new HashSet<(Key, ModifierKeys)>();
            shortcuts = new();
            foreach (var (action, label, initial) in PlaybackShortcuts.Actions)
            {
                var value = editors[action].Text;
                if (value.Length > 0)
                {
                    if (!PlaybackShortcuts.TryGetKeys(value, out var key, out var modifiers, out _) || !used.Add((key, modifiers)))
                    {
                        error.Text = $"“{label}”的快捷键重复或无效。";
                        return;
                    }
                }
                if (value != initial) shortcuts[action] = value;
            }
            dialog.DialogResult = true;
        };
        if (dialog.ShowDialog() != true) return;
        var old = preferences.Shortcuts;
        preferences.Shortcuts = shortcuts;
        LoadPlaybackShortcuts();
        if (_player.IsInitialized && !RunPlayer(() => _player.ConfigureShortcuts(_nativeShortcuts)))
        {
            preferences.Shortcuts = old;
            LoadPlaybackShortcuts();
            RunPlayer(() => _player.ConfigureShortcuts(_nativeShortcuts));
            return;
        }
        preferences.ResumePlayback = resume.IsChecked == true;
        _ = SaveInBackgroundAsync();
    }
}
