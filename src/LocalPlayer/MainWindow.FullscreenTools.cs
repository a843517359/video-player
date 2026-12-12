using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace LocalPlayer;

public partial class MainWindow
{
    private bool _fullscreenSubtitlesExpanded;
    private readonly Button _subtitleDetailsButton = new()
    {
        Name = "SubtitleDetailsButton", Content = "字幕  ▴", ToolTip = "展开当前字幕与样式设置"
    };

    private void ConfigureFullscreenTools()
    {
        // Resolve these through the popup only. The same controls inherit the
        // light palette again as soon as they return to the main window.
        var colors = new ResourceDictionary { Source = new Uri("/LocalPlayer;component/Themes/Fullscreen.xaml", UriKind.Relative) };
        _fullscreenOverlaySurface.Resources = colors;
        _fullscreenOverlaySurface.Background = (Brush)colors["OverlayBackground"];
        _fullscreenOverlaySurface.BorderBrush = (Brush)colors["BorderColor"];
        TextElement.SetForeground(_fullscreenOverlaySurface, (Brush)colors["PrimaryText"]);

        var queue = new Button { Name = "DrawerButton", Content = "播放队列", ToolTip = "打开右侧播放队列" };
        queue.Click += (_, _) => ShowQueueWindow();
        _subtitleDetailsButton.Click += (_, _) => ToggleSubtitleDetails();
        foreach (var button in new[] { _subtitleDetailsButton, queue })
        {
            _fullscreenOverlayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(button, _fullscreenOverlayHeader.ColumnDefinitions.Count - 1);
            _fullscreenOverlayHeader.Children.Add(button);
        }
        foreach (var button in _fullscreenOverlayHeader.Children.OfType<Button>())
        {
            button.Padding = new Thickness(9, 3, 9, 3);
            button.MinHeight = 26;
            button.FontSize = 12;
            button.Margin = new Thickness(6, 0, 0, 0);
            button.BorderThickness = new Thickness(0);
        }
    }

    private void ToggleSubtitleDetails()
    {
        if (!_fullscreen) return;
        _fullscreenSubtitlesExpanded = !_fullscreenSubtitlesExpanded;
        _subtitleDetailsButton.Content = _fullscreenSubtitlesExpanded ? "字幕  ▾" : "字幕  ▴";
        _subtitleDetailsButton.ToolTip = _fullscreenSubtitlesExpanded ? "收起字幕详情" : "展开当前字幕与样式设置";
        ShowFullscreenControls();
    }

    private void Drawer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { e.Handled = true; _queueWindow?.Close(); return; }
        if (IsTextEntryFocused(e.OriginalSource as DependencyObject)) return;
        if (key == Key.F11 || (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            if (!e.IsRepeat) SetFullscreen(false);
            e.Handled = true;
            return;
        }
        if (!_shortcutActions.TryGetValue((key, Keyboard.Modifiers), out var action)) return;
        // Keep arrows for list navigation and Ctrl+Up/Down for ordering.
        if (key is Key.Up or Key.Down or Key.Enter or Key.Delete) return;
        if (key == Key.Space && Keyboard.FocusedElement is Button) return;
        if (action is "queue" or "toggle-fullscreen" or "toggle-pause" or "toggle-mute"
            or "seek-back" or "seek-forward" or "speed-down" or "speed-up" or "speed-normal" or "next-subtitle")
            e.Handled = RunPlaybackAction(action, e.IsRepeat);
    }

    private void FitFullscreenTransport(double width)
    {
        // Preserve the three central transport buttons and the speed selector
        // even at 200% scaling. Reserve both side groups' intrinsic widths.
        if (!_fullscreen) return;
        bool narrow = width < 960;
        TransportStartColumn.Width = TransportEndColumn.Width = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        TransportCenterColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        VideoSettingsControlButton.Visibility = ScreenshotButton.Visibility = width >= 840 ? Visibility.Visible : Visibility.Collapsed;
        VolumeSlider.Visibility = VolumeText.Visibility = width >= 690 ? Visibility.Visible : Visibility.Collapsed;
    }
}
