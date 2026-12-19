using System.Windows;
using LocalPlayer.Infrastructure;

namespace LocalPlayer;

public partial class MainWindow
{
    private WindowPreferences WindowOptions => _preferences.Value.Window ??= new();
    private Rect _normalBeforeCompact = Rect.Empty;
    private bool _maximizedBeforeCompact;

    private void RestoreWindowOptions()
    {
        Topmost = WindowOptions.AlwaysOnTop;
        ApplyWindowedLayout();
        if (WindowOptions.Width is >= 940 and <= 12000 && WindowOptions.Height is >= 650 and <= 12000)
        {
            Width = WindowOptions.Width.Value;
            Height = WindowOptions.Height.Value;
        }
        if (WindowOptions.Left is { } left && WindowOptions.Top is { } top &&
            double.IsFinite(left) && double.IsFinite(top) &&
            left >= SystemParameters.VirtualScreenLeft && top >= SystemParameters.VirtualScreenTop &&
            left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        if (WindowOptions.Maximized) WindowState = WindowState.Maximized;
    }

    private void RestoreCompactMode()
    {
        if (!WindowOptions.Compact) return;
        WindowOptions.Compact = false;
        ToggleCompactMode();
    }

    private void RememberWindowOptions()
    {
        if (_fullscreen) return;
        var bounds = WindowOptions.Compact ? _normalBeforeCompact : RestoreBounds;
        if (bounds.IsEmpty || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y)) return;
        WindowOptions.Left = bounds.X;
        WindowOptions.Top = bounds.Y;
        WindowOptions.Width = bounds.Width;
        WindowOptions.Height = bounds.Height;
        WindowOptions.Maximized = WindowOptions.Compact ? _maximizedBeforeCompact : WindowState == WindowState.Maximized;
    }

    private void SidebarToggle_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        if (_fullscreen) SetFullscreen(false);
        if (WindowOptions.Compact) ToggleCompactMode();
        WindowOptions.SidebarHidden = !WindowOptions.SidebarHidden;
        ApplyWindowedLayout();
        _ = SaveInBackgroundAsync();
    }

    private void ToggleCompactMode()
    {
        if (_fullscreen) SetFullscreen(false);
        var compact = !WindowOptions.Compact;
        if (compact)
        {
            _normalBeforeCompact = RestoreBounds;
            _maximizedBeforeCompact = WindowState == WindowState.Maximized;
            WindowState = WindowState.Normal;
            MinWidth = 580;
            MinHeight = 325;
            Width = 620;
            Height = 405;
        }
        else
        {
            MinWidth = 940;
            MinHeight = 650;
            if (!_normalBeforeCompact.IsEmpty)
            {
                Left = _normalBeforeCompact.Left;
                Top = _normalBeforeCompact.Top;
                Width = _normalBeforeCompact.Width;
                Height = _normalBeforeCompact.Height;
            }
            if (_maximizedBeforeCompact) WindowState = WindowState.Maximized;
        }
        WindowOptions.Compact = compact;
        ApplyWindowedLayout();
        _ = SaveInBackgroundAsync();
    }

    private void ApplyWindowedLayout()
    {
        if (_fullscreen) return;
        var compact = WindowOptions.Compact;
        var showSidebar = !compact && !WindowOptions.SidebarHidden;
        Header.Visibility = Footer.Visibility = ActiveSubtitleBar.Visibility =
            compact ? Visibility.Collapsed : Visibility.Visible;
        VideoHeading.Visibility = compact || _currentPath is null ? Visibility.Collapsed : Visibility.Visible;
        Sidebar.Visibility = showSidebar ? Visibility.Visible : Visibility.Collapsed;
        SidebarToggleText.Text = showSidebar ? "隐藏侧栏" : "显示侧栏";
        SidebarToggleButton.ToolTip = showSidebar ? "隐藏字幕和播放队列，扩大视频区域" : "显示字幕和播放队列";
        SidebarColumn.Width = new GridLength(showSidebar ? 330 : 0);
        PlaybackPane.Margin = showSidebar ? new Thickness(0, 0, 18, 0) : new Thickness(0);
        ContentBody.Margin = compact ? new Thickness(0) : new Thickness(24, 0, 24, 0);
        RootLayout.RowDefinitions[0].Height = new GridLength(compact ? 0 : 76);
        RootLayout.RowDefinitions[2].Height = new GridLength(compact ? 80 : 120);
        RootLayout.RowDefinitions[3].Height = new GridLength(compact ? 0 : 34);
        PlaybackPane.RowDefinitions[0].Height = GridLength.Auto;
        PlaybackControls.Margin = compact ? new Thickness(8, 4, 8, 0) : new Thickness(24, 15, 24, 0);
        UpdateCompactControls(compact);
        ApplyTransportLayout(compact);
    }

    private void ApplyTransportLayout(bool compact)
    {
        // Let the actual left/right groups reserve their width in the narrow client area.
        TransportStartColumn.Width = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        TransportCenterColumn.Width = compact ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        TransportEndColumn.Width = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ApplyCompactEmptyState(compact);
    }

    private void ApplyCompactEmptyState(bool compact)
    {
        EmptyState.Margin = new Thickness(compact ? 12 : 30);
        EmptyStateIcon.Visibility = EmptyStateFormats.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateTitle.FontSize = compact ? 20 : 24;
        EmptyStateSubtitle.Margin = compact ? new Thickness(0, 6, 0, 12) : new Thickness(0, 12, 0, 24);
        EmptyOpenButton.Padding = compact ? new Thickness(20, 8, 20, 8) : new Thickness(28, 12, 28, 12);
    }
}
