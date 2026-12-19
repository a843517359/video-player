using System.IO;
using System.Windows;
using System.Windows.Controls;

internal static partial class Program
{
    private static void RunSidebarChecks()
    {
        Run("Header toggle reclaims the sidebar width without losing the selected tab or queue row", () => WithQueueRegressionState(folder =>
        {
            var (window, root) = NewWindow();
            var button = (Button)Element(window, "SidebarToggleButton");
            var label = (TextBlock)Element(window, "SidebarToggleText");
            var sidebar = Element(window, "Sidebar");
            var video = Element(window, "VideoSurface");
            var tabs = (TabControl)Element(window, "SidebarTabs");
            var list = (ListBox)Element(window, "QueueList");
            Invoke(window, "SetQueue", (object)new[] { Path.Combine(folder, "one.mkv"), Path.Combine(folder, "two.mkv") });
            tabs.SelectedItem = Element(window, "PlaylistTab");
            list.SelectedIndex = 1;

            Layout(root, 924, 611);
            var header = (Grid)Element(window, "Header");
            AssertControlsFit(header.Children.Cast<FrameworkElement>().ToArray(), header, header.RenderSize);
            True(button.IsEnabled && button.IsHitTestVisible && button.ActualWidth > 0 &&
                Bounds(button, root).Right <= Bounds(Element(window, "VideoSettingsButton"), root).Left,
                "Sidebar toggle is inaccessible in a narrow window.");
            var original = Bounds(video, root);
            Equal("隐藏侧栏", label.Text, "Default toggle label is wrong.");

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(root, 924, 611);
            Equal(Visibility.Collapsed, sidebar.Visibility, "Sidebar remained visible.");
            Equal("显示侧栏", label.Text, "The restore action is missing.");
            var body = Bounds(Element(window, "ContentBody"), root);
            Near(body.Width, video.ActualWidth, "Hidden sidebar left unused space beside the video.");
            True(video.ActualWidth > original.Width, "The video did not grow.");
            Render(root, 924, 611, "sidebar-hidden.png");

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(root, 924, 611);
            Equal(Visibility.Visible, sidebar.Visibility, "Sidebar did not return.");
            Equal("隐藏侧栏", label.Text, "Toggle label did not reset.");
            NearRect(original, Bounds(video, root), "Restoring the sidebar changed video bounds.");
            Equal(Element(window, "PlaylistTab"), tabs.SelectedItem, "Sidebar lost the selected tab.");
            Equal(1, list.SelectedIndex, "Sidebar lost the selected queue row.");
            AssertNoNativeSurface(window);
        }));

        Run("Sidebar preference survives restart, compact mode and fullscreen, including menu changes", () => WithQueueRegressionState(_ =>
        {
            var (first, _) = NewWindow();
            ((Button)Element(first, "SidebarToggleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => new LocalPlayer.Infrastructure.PreferencesStore().Value.Window.SidebarHidden, "Hidden sidebar was not persisted.");
            var (window, root) = NewWindow();
            var sidebar = Element(window, "Sidebar");
            var label = (TextBlock)Element(window, "SidebarToggleText");
            Equal(Visibility.Collapsed, sidebar.Visibility, "A new window lost the hidden sidebar preference.");
            Equal("显示侧栏", label.Text, "The header ignored the stored preference.");
            Preferences(window).Value.Window.Compact = true;
            Invoke(window, "ApplyWindowedLayout");
            Layout(root, 564, 286);
            Equal(Visibility.Collapsed, Element(window, "Header").Visibility, "Header leaked into compact mode.");
            Apply(window, true);
            Layout(root, 1280, 720);
            AssertFullscreenGeometry(window, root, 1280, 720);
            Apply(window, false);
            Preferences(window).Value.Window.Compact = false;
            Invoke(window, "ApplyWindowedLayout");
            Layout(root, 1280, 820);
            Equal(Visibility.Visible, Element(window, "Header").Visibility, "Header was not restored.");
            Equal(Visibility.Collapsed, sidebar.Visibility, "Changing window modes reopened the sidebar.");
            Invoke(window, "ToggleSidebar");
            Equal("隐藏侧栏", label.Text, "The header did not follow the menu action.");
            PumpUntil(() => !new LocalPlayer.Infrastructure.PreferencesStore().Value.Window.SidebarHidden, "Restoring the sidebar was not persisted.");
            Equal(Visibility.Visible, Element(NewWindow().Window, "Sidebar").Visibility, "Restored sidebar was not persisted.");
        }));
    }
}
