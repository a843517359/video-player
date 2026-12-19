using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LocalPlayer.Infrastructure;

namespace LocalPlayer;

public partial class MainWindow
{
    private bool _fullscreenSubtitlesExpanded;

    private void Drawer_Click(object sender, RoutedEventArgs e) => ShowQueueWindow();
    private void SubtitleDetails_Click(object sender, RoutedEventArgs e) => ToggleSubtitleDetails();
    private void HideFullscreenOverlay_Click(object sender, RoutedEventArgs e) => HideFullscreenControls(IsPointerAtBottomEdge());

    private void ToggleSubtitleDetails()
    {
        if (!_fullscreen) return;
        _fullscreenSubtitlesExpanded = !_fullscreenSubtitlesExpanded;
        UpdateSubtitleDetailsButton();
        ShowFullscreenControls();
    }

    private void UpdateSubtitleDetailsButton()
    {
        SubtitleDetailsButton.Content = _fullscreenSubtitlesExpanded ? "字幕  ▾" : "字幕  ▴";
        SubtitleDetailsButton.ToolTip = _fullscreenSubtitlesExpanded ? "收起字幕详情" : "展开当前字幕与样式设置";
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

    private void FitFullscreenTransport(double viewportWidth)
    {
        if (viewportWidth <= 0) return;
        var width = Math.Min(viewportWidth, FullscreenDockPanel.MaxWidth);
        FullscreenDockPanel.Width = width;
        PositionDockPanel(viewportWidth);
        FullscreenDragHandle.Visibility = viewportWidth > width ? Visibility.Visible : Visibility.Collapsed;

        // Keep two rows even on high-DPI screens. Move the extra commands
        // next to the timeline before they can crowd the transport buttons.
        bool inline = width >= 1080;
        MoveFullscreenToolsTo(inline ? TransportStart : Timeline);
        SeekRow.Height = new GridLength(inline ? 30 : 36);
        PlaybackControls.Height = SeekRow.Height.Value + 48;
        bool narrow = width < 960;
        TransportStartColumn.Width = TransportEndColumn.Width = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        TransportCenterColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        VideoSettingsControlButton.Visibility = ScreenshotButton.Visibility = width >= 840 ? Visibility.Visible : Visibility.Collapsed;
        VolumeSlider.Visibility = VolumeText.Visibility = width >= 690 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoveFullscreenToolsTo(Panel parent)
    {
        if (FullscreenTools.Parent == parent) return;
        ((Panel)FullscreenTools.Parent).Children.Remove(FullscreenTools);
        parent.Children.Add(FullscreenTools);
    }

    private void PositionDockPanel(double viewportWidth)
    {
        var left = FullscreenOverlayGeometry.ResolveLeft(viewportWidth, FullscreenDockPanel.Width,
            _preferences.Value.FullscreenOverlayPlacement);
        FullscreenDockPanel.Margin = new Thickness(left, 0, 0, 0);
    }

    private void FullscreenDragHandle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        ResetFullscreenOverlayPosition();
        e.Handled = true;
    }

    private void FullscreenOverlay_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (!_fullscreen) return;
        _overlayDragStartPlacement = _preferences.Value.FullscreenOverlayPlacement;
        _dragPointerOffset = Mouse.GetPosition(FullscreenDockPanel).X;
        _fullscreenOverlayVisibility.BeginDrag(Environment.TickCount64);
    }

    private void FullscreenOverlay_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_fullscreenOverlayVisibility.IsDragging)
            ApplyOverlayDrag(Mouse.GetPosition(RootLayout).X - _dragPointerOffset);
    }

    private void ApplyOverlayDrag(double left)
    {
        if (!_fullscreen || FullscreenDock.Visibility != Visibility.Visible || RootLayout.ActualWidth <= FullscreenDockPanel.Width) return;
        _preferences.Value.FullscreenOverlayPlacement = FullscreenOverlayGeometry.FromLeft(
            RootLayout.ActualWidth, FullscreenDockPanel.Width, left);
        PositionDockPanel(RootLayout.ActualWidth);
    }

    private void FullscreenOverlay_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled && _overlayDragStartPlacement is not null)
            _preferences.Value.FullscreenOverlayPlacement = _overlayDragStartPlacement;
        _overlayDragStartPlacement = null;
        _fullscreenOverlayVisibility.EndDrag(Environment.TickCount64);
        if (_fullscreen) PositionDockPanel(RootLayout.ActualWidth);
        if (!e.Canceled) _ = SaveInBackgroundAsync();
    }

    private void ResetFullscreenOverlayPosition()
    {
        _preferences.Value.FullscreenOverlayPlacement = new();
        PositionDockPanel(RootLayout.ActualWidth);
        ShowFullscreenControls();
        StatusText.Text = "全屏底栏控件已居中";
        _ = SaveInBackgroundAsync();
    }
}
