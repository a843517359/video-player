using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LocalPlayer;
using LocalPlayer.Infrastructure;

internal static partial class Program
{
    private static void RunOverlayIntegrationChecks()
    {
        Run("Responsive fullscreen controls stay inside the dock on both sides of each breakpoint", () =>
        {
            var (window, root, _) = DockScenario();
            foreach (int width in new[] { 1920, 1361, 1360, 1080, 1079, 1024, 960, 959, 853, 840, 839, 800, 768, 690, 689, 640 })
            {
                Layout(root, width, 480);
                AssertFullscreenGeometry(window, root, width, 480, dockVisible: true);
                var dock = Element(window, "FullscreenDock");
                True(dock.ActualHeight < 110, $"{width}: the folded toolbar requires more than two rows.");
                var controls = VisibleTransportControls(window);
                foreach (var name in new[] { "PlayButton", "NextButton", "PreviousButton", "SpeedPicker", "FullscreenButton",
                                             "SeekSlider", "SubtitleDetailsButton", "DrawerButton", "HideFullscreenOverlayButton" })
                    True(controls.Any(c => c.Name == name), $"{width}: missing {name}.");
                AssertControlsFit(controls, dock, dock.RenderSize);
                if (width is 640 or 800 or 1920) RenderDock(window, root, $"dock-{width}.png");
            }
            Equal(Visibility.Collapsed, Element(window, "FullscreenDragHandle").Visibility, "The narrow dock has no travel.");
            Apply(window, false);
            Layout(root, 1280, 820);
            Equal(Visibility.Collapsed, Element(window, "FullscreenTools").Visibility, "Fullscreen commands leaked into windowed mode.");
            Equal(Visibility.Visible, Element(window, "ActiveSubtitleBar").Visibility, "Windowed subtitles were lost.");
            Equal(Visibility.Visible, Element(window, "VolumeSlider").Visibility, "Windowed volume was lost.");
            AssertNoNativeSurface(window);
        });
        Run("Opening subtitle details adds a row below the native video and closing it releases that row", () =>
        {
            var (window, root, _) = DockScenario();
            var details = Element(window, "ActiveSubtitleBar");
            var controls = Element(window, "PlaybackControls");
            var button = (Button)Element(window, "SubtitleDetailsButton");
            Equal(Visibility.Collapsed, details.Visibility, "Details should start folded.");
            foreach (int width in new[] { 640, 1920 })
            {
                Layout(root, width, 480);
                var before = Bounds(Element(window, "VideoSurface"), root);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Layout(root, width, 480);
                Equal(Visibility.Visible, details.Visibility, "The subtitle detail button did not expand the dock.");
                AssertFullscreenGeometry(window, root, width, 480, dockVisible: true);
                var video = Bounds(Element(window, "VideoSurface"), root);
                True(video.Bottom <= before.Bottom - details.ActualHeight + .5, "Subtitle details did not reserve enough space.");
                True(Bounds(details, root).Bottom <= Bounds(controls, root).Top + .5, "Subtitle details cover playback controls.");
                RenderDock(window, root, $"dock-details-{width}.png");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Layout(root, width, 480);
                Equal(Visibility.Collapsed, details.Visibility, "Subtitle details stayed open.");
                NearRect(before, Bounds(Element(window, "VideoSurface"), root), "Collapsing details left a gap.");
            }
        });
        Run("Manual hide restores the full video and ignores ordinary pointer motion", () =>
        {
            var (window, root, policy) = DockScenario();
            ((Button)Element(window, "HideFullscreenOverlayButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            EvaluatePointer(window, new Point(500, 400), true, false, 100);
            EvaluatePointer(window, new Point(650, 500), true, true, 5000);
            True(!policy.IsVisible && policy.IsManuallyHidden, "Ordinary pointer motion undid a manual hide.");
            CheckDock(window, root, false);
        });
        Run("Bottom-edge reentry restores the dock after an explicit hide", () =>
        {
            var (window, root, policy) = DockScenario();
            Invoke(window, "HideFullscreenControls", true);
            EvaluatePointer(window, new Point(500, 1079), true, false, 100);
            True(!policy.IsVisible, "A hide click at the bottom edge immediately rebounded.");
            EvaluatePointer(window, new Point(500, 500), true, false, 200);
            True(!policy.IsVisible, "Leaving the edge should only arm a future reentry.");
            EvaluatePointer(window, new Point(500, 1079), true, false, 300);
            True(policy.IsVisible && !policy.IsManuallyHidden, "Bottom-edge reentry did not reveal controls.");
            CheckDock(window, root, true);
        });
        Run("Idle hiding and pointer reactivation resize the video even with subtitle details expanded", () =>
        {
            var (window, root, policy) = DockScenario();
            Invoke(window, "ToggleSubtitleDetails");
            CheckDock(window, root, true);
            var before = Bounds(Element(window, "VideoSurface"), root);
            long now = Environment.TickCount64;
            EvaluatePointer(window, new Point(500, 400), false, false, now + 3000);
            True(!policy.IsManuallyHidden && !policy.IsVisible, "Idle timeout did not hide the dock.");
            CheckDock(window, root, false);
            EvaluatePointer(window, new Point(530, 430), true, false, now + 3100);
            CheckDock(window, root, true);
            NearRect(before, Bounds(Element(window, "VideoSurface"), root), "Reactivation lost the expanded detail row.");
        });
        Run("H toggles the dock once and ignores held-key repeats", () =>
        {
            var (window, root, policy) = DockScenario();
            True((bool)Invoke(window, "HandleShortcut", Key.H, ModifierKeys.None, false)!, "Fullscreen H was not handled.");
            True(policy.IsManuallyHidden && !policy.IsVisible, "H did not manually hide the dock.");
            Invoke(window, "HandleShortcut", Key.H, ModifierKeys.None, true);
            CheckDock(window, root, false);
            Invoke(window, "HandleShortcut", Key.H, ModifierKeys.None, false);
            True(policy.IsVisible && !policy.IsManuallyHidden, "The next H press did not restore controls.");
            CheckDock(window, root, true);
        });
        Run("Dragging moves only the controls horizontally and the idle timer restarts on release", () =>
        {
            var (window, root, policy) = DockScenario();
            var drag = (Thumb)Element(window, "FullscreenDragHandle");
            Equal(Cursors.SizeWE, drag.Cursor, "Handle must advertise horizontal dragging.");
            True(drag.ActualWidth > 0 && drag.Visibility == Visibility.Visible, "The wide screen has no drag handle.");
            var panel = Element(window, "FullscreenDockPanel");
            var start = Bounds(panel, root);
            var video = Bounds(Element(window, "VideoSurface"), root);
            policy.BeginDrag(100);
            Invoke(window, "ApplyOverlayDrag", 170d);
            EvaluatePointer(window, new Point(500, 500), false, false, 50000);
            CheckDock(window, root, true);
            var dragged = Bounds(panel, root);
            Near(170, dragged.Left, "Drag left was not applied.");
            Near(start.Top, dragged.Top, "Dragged controls escaped the dock.");
            True(policy.IsVisible && policy.IsDragging, "Controls hid during an active drag.");
            NearRect(video, Bounds(Element(window, "VideoSurface"), root), "Dragging resized the video.");
            policy.EndDrag(50000);
            EvaluatePointer(window, new Point(500, 500), false, false, 52599);
            True(policy.IsVisible, "The timeout did not restart at drag completion.");
            EvaluatePointer(window, new Point(500, 500), false, false, 52600);
            CheckDock(window, root, false);
        });
        Run("A legacy floating position keeps horizontal placement and cannot cover subtitles", () =>
        {
            var (window, root) = NewWindow();
            Preferences(window).Value.FullscreenOverlayPlacement = new() { HasCustomPosition = true, X = .25, Y = .01 };
            PrepareDock(window, root, 0);
            var panel = Element(window, "FullscreenDockPanel");
            Near((1920 - panel.ActualWidth) / 4, Bounds(panel, root).Left, "Legacy horizontal position was lost.");
            Layout(root, 640, 360);
            AssertFullscreenGeometry(window, root, 640, 360, dockVisible: true);
            Near(0, Bounds(panel, root).Left, "A wide-screen offset clipped the narrow dock.");
            CheckDock(window, root, true);
            Near((1920 - panel.ActualWidth) / 4, Bounds(panel, root).Left, "Returning to a wide screen lost the offset.");
        });
        Run("Horizontal placement survives fullscreen cycles and can be reset to center", () =>
        {
            var (window, root, policy) = DockScenario();
            var panel = Element(window, "FullscreenDockPanel");
            Invoke(window, "ApplyOverlayDrag", 170d);
            CheckDock(window, root, true);
            var saved = Preferences(window).Value.FullscreenOverlayPlacement;
            True(saved.HasCustomPosition, "Dragging did not update the placement model.");
            var before = Bounds(panel, root);
            policy.Exit();
            Apply(window, false);
            Layout(root, 1280, 820);
            PrepareDock(window, root, 10000);
            Equal(saved, Preferences(window).Value.FullscreenOverlayPlacement, "Layout cycling replaced the user's position.");
            NearRect(before, Bounds(panel, root), "Horizontal position was not restored.");
            Invoke(window, "ResetFullscreenOverlayPosition");
            CheckDock(window, root, true);
            True(!Preferences(window).Value.FullscreenOverlayPlacement.HasCustomPosition, "Reset retained a custom position.");
            Near((1920 - panel.ActualWidth) / 2, Bounds(panel, root).Left, "Reset did not center the controls.");
        });
        Run("A canceled drag restores the original placement without lingering drag state", () =>
        {
            var (window, root, policy) = DockScenario();
            var original = Preferences(window).Value.FullscreenOverlayPlacement;
            var panel = Element(window, "FullscreenDockPanel");
            var before = Bounds(panel, root);
            SetField(window, "_overlayDragStartPlacement", original);
            policy.BeginDrag(100);
            Invoke(window, "ApplyOverlayDrag", 170d);
            CheckDock(window, root, true);
            Invoke(window, "FullscreenOverlay_DragCompleted", Element(window, "FullscreenDragHandle"), new DragCompletedEventArgs(0, 0, true));
            CheckDock(window, root, true);
            Equal(original, Preferences(window).Value.FullscreenOverlayPlacement, "Cancel did not restore the original placement.");
            NearRect(before, Bounds(panel, root), "Cancel did not restore the original bounds.");
            True(!policy.IsDragging, "Canceled dragging left interaction pinned open.");
        });
    }

    private static (MainWindow Window, Grid Root, FullscreenOverlayVisibilityPolicy Policy) DockScenario()
    {
        var (window, root) = NewWindow();
        Preferences(window).Value.FullscreenOverlayPlacement = new();
        PrepareDock(window, root, 0);
        return (window, root, OverlayPolicy(window));
    }

    private static void PrepareDock(MainWindow window, Grid root, long now)
    {
        Apply(window, true);
        Layout(root, 1920, 1080);
        OverlayPolicy(window).Enter(now);
        Invoke(window, "SetFullscreenControlsVisible", true);
        CheckDock(window, root, true);
    }

    private static void CheckDock(MainWindow window, Grid root, bool visible)
    {
        Layout(root, 1920, 1080);
        AssertFullscreenGeometry(window, root, 1920, 1080, visible);
    }

    private static FullscreenOverlayVisibilityPolicy OverlayPolicy(MainWindow window) => (FullscreenOverlayVisibilityPolicy)Field(window, "_fullscreenOverlayVisibility")!;
    private static PreferencesStore Preferences(MainWindow window) => (PreferencesStore)Field(window, "_preferences")!;
    private static void EvaluatePointer(MainWindow window, Point point, bool moved, bool hovered, long now) =>
        Invoke(window, "EvaluateFullscreenPointer", point, moved, hovered, now);

    private static void RenderDock(MainWindow window, Grid root, string filename)
    {
        var dock = Bounds(Element(window, "FullscreenDock"), root);
        int top = (int)Math.Floor(dock.Top);
        int width = (int)root.ActualWidth, height = (int)root.ActualHeight;
        Render(root, width, height, filename, new Int32Rect(0, top, width, height - top));
    }
}
