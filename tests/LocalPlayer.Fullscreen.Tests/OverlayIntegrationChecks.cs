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
        Run("Fullscreen buttons do not collide between 640 and 1920 logical pixels", () =>
        {
            var (window, root, _) = OverlayScenario();
            var surface = (Border)Field(window, "_fullscreenOverlaySurface")!;
            foreach (int viewport in new[] { 1920, 1024, 992, 960, 872, 853, 800, 768, 722, 640 })
            {
                Layout(root, viewport, 480);
                Invoke(window, "PositionFullscreenOverlay");
                double width = surface.Width;
                double height = surface.DesiredSize.Height;
                Layout(surface, width, height);
                True(height < 150, "The collapsed overlay takes too much of the video.");
                var controls = Descendants<FrameworkElement>(surface)
                    .Where(c => c is Button or ComboBox or Slider)
                    .Where(c => c.Visibility == Visibility.Visible && c.ActualWidth > 0 && c.ActualHeight > 0)
                    .Where(c => !Descendants<FrameworkElement>(Element(window,"ActiveSubtitleBar")).Contains(c))
                    .ToArray();
                foreach (var name in new[] { "PlayButton", "NextButton", "PreviousButton", "SpeedPicker", "FullscreenButton", "SeekSlider" })
                    True(controls.Any(c => c.Name == name), $"{viewport}: missing {name}.");
                for (int i = 0; i < controls.Length; i++)
                {
                    var bounds = Bounds(controls[i], surface);
                    True(bounds.Left >= -.5 && bounds.Right <= width + .5 && bounds.Top >= -.5 && bounds.Bottom <= height + .5,
                        $"{viewport}: {controls[i].Name} falls outside the control bar.");
                    foreach (var other in controls.Skip(i + 1))
                    {
                        var overlap = Rect.Intersect(bounds, Bounds(other, surface));
                        True(overlap.IsEmpty || overlap.Width < .5 || overlap.Height < .5,
                            $"{viewport}: {controls[i].Name} overlaps {other.Name} by {overlap.Width:F1} DIP.");
                    }
                }
                if (viewport is 640 or 800) Render(surface, (int)width, (int)Math.Ceiling(height), $"overlay-{viewport}.png");
            }
            Equal(Visibility.Collapsed, Element(window, "ActiveSubtitleBar").Visibility, "Extra subtitle details should start folded.");
            Invoke(window, "ToggleSubtitleDetails");
            Equal(Visibility.Visible, Element(window, "ActiveSubtitleBar").Visibility, "Cannot inspect subtitles in fullscreen.");
            Layout(surface, surface.Width, surface.DesiredSize.Height);
            Render(surface, (int)surface.Width, (int)Math.Ceiling(surface.DesiredSize.Height), "overlay-details.png");
            Apply(window, false);
            Layout(root, 1280, 820);
            Equal(Visibility.Visible, Element(window, "ActiveSubtitleBar").Visibility, "Windowed subtitles were lost.");
            Equal(Visibility.Visible, Element(window, "VolumeSlider").Visibility, "Windowed volume was lost.");
            AssertPopupRemainsClosed(window);
        });
        Run("Overlay header provides drag, hide and reset controls only in fullscreen", () =>
        {
            var (window, root) = NewWindow();
            Grid header = OverlayHeader(window);
            Equal(Visibility.Collapsed, header.Visibility, "Overlay header must be hidden outside fullscreen.");
            Thumb drag = (Thumb)Field(window, "_fullscreenDragHandle")!;
            True(header.Children.Contains(drag), "The drag handle is not in the fullscreen header.");
            Equal(Cursors.SizeAll, drag.Cursor, "The drag handle must advertise dragging.");
            True(header.Children.OfType<Button>().Any(button => button.Name == "HideFullscreenOverlayButton"), "Manual hide button is missing.");
            True(header.Children.OfType<Button>().Any(button => button.Name == "ResetFullscreenOverlayButton"), "Reset position button is missing.");

            PrepareOverlay(window, root, 0);
            Equal(Visibility.Visible, header.Visibility, "Visible fullscreen controls must show the header.");
            RenderOverlayHeader(window);
            Apply(window, false);
            Equal(Visibility.Collapsed, header.Visibility, "Exiting fullscreen must hide the overlay-only header.");
            AssertPopupRemainsClosed(window);
            AssertNoNativeSurface(window);
        });
        Run("Main-window pointer integration does not undo manual hiding on ordinary motion", () =>
        {
            var (window, root, policy) = OverlayScenario();
            Invoke(window, "HideFullscreenControls", false);
            EvaluatePointer(window, new Point(500, 400), true, false, 100);
            EvaluatePointer(window, new Point(650, 500), true, true, 5000);
            True(!policy.IsVisible && policy.IsManuallyHidden, "Ordinary pointer motion undid a manual hide.");
            Equal(Visibility.Collapsed, OverlayHeader(window).Visibility, "Manual hide was not reflected in the header.");
            AssertFullscreenGeometry(window, root, 1920, 1080);
        });
        Run("Main-window bottom-edge reentry explicitly restores a manually hidden overlay", () =>
        {
            var (window, _, policy) = OverlayScenario();
            Invoke(window, "HideFullscreenControls", true);
            EvaluatePointer(window, new Point(500, 1079), true, false, 100);
            True(!policy.IsVisible, "A hide click at the bottom edge immediately rebounded.");
            EvaluatePointer(window, new Point(500, 500), true, false, 200);
            True(!policy.IsVisible, "Leaving the edge should only arm a future reentry.");
            EvaluatePointer(window, new Point(500, 1079), true, false, 300);
            True(policy.IsVisible && !policy.IsManuallyHidden, "Bottom-edge reentry did not explicitly reveal controls.");
            Equal(Visibility.Visible, OverlayHeader(window).Visibility, "Revealed controls did not include the header.");
        });
        Run("The managed H shortcut toggles visibility once and ignores held-key repeats", () =>
        {
            var (window, _, policy) = OverlayScenario();
            True((bool)Invoke(window, "HandleShortcut", Key.H, ModifierKeys.None, false)!, "Fullscreen H was not handled.");
            True(policy.IsManuallyHidden && !policy.IsVisible, "H did not manually hide the overlay.");
            Invoke(window, "HandleShortcut", Key.H, ModifierKeys.None, true);
            True(!policy.IsVisible, "A held H key repeatedly toggled controls.");
            Invoke(window, "HandleShortcut", Key.H, ModifierKeys.None, false);
            True(policy.IsVisible && !policy.IsManuallyHidden, "The next H press did not restore controls.");
            AssertPopupRemainsClosed(window);
        });
        Run("Dragging changes overlay position without resizing video or autohiding mid-drag", () =>
        {
            var (window, root, policy) = OverlayScenario();
            Rect videoBounds = Bounds(Element(window, "VideoSurface"), root);
            policy.BeginDrag(100);
            Invoke(window, "ApplyOverlayDrag", 170d, 140d);
            EvaluatePointer(window, new Point(500, 500), false, false, 50000);
            Point position = OverlayOffset(window);
            Near(170, position.X, "Drag left was not applied.");
            Near(140, position.Y, "Drag top was not applied.");
            True(policy.IsVisible && policy.IsDragging, "The overlay hid during an active drag.");
            Equal(videoBounds, Bounds(Element(window, "VideoSurface"), root), "Dragging resized the video.");
            AssertFullscreenGeometry(window, root, 1920, 1080);
            policy.EndDrag(50000);
            EvaluatePointer(window, new Point(500, 500), false, false, 52599);
            True(policy.IsVisible, "The timeout did not restart at drag completion.");
            EvaluatePointer(window, new Point(500, 500), false, false, 52600);
            True(!policy.IsVisible, "Controls did not hide after the post-drag deadline.");
        });
        Run("Custom overlay placement survives a fullscreen layout cycle", () =>
        {
            var (window, root, policy) = OverlayScenario();
            List<object> diagnostic = [OverlayDiagnostics(window, "initial")];
            Invoke(window, "ApplyOverlayDrag", 170d, 140d);
            diagnostic.Add(OverlayDiagnostics(window, "dragged"));
            FullscreenOverlayPlacement saved = Preferences(window).Value.FullscreenOverlayPlacement;
            True(saved.HasCustomPosition, "Dragging did not update the placement model.");
            Point before = OverlayOffset(window);
            policy.Exit();
            Apply(window, false);
            Layout(root, 1280, 820);
            PrepareOverlay(window, root, 10000);
            diagnostic.Add(OverlayDiagnostics(window, "reentered"));
            System.IO.File.WriteAllText(System.IO.Path.Combine(output, "overlay-position-diagnostics.json"), System.Text.Json.JsonSerializer.Serialize(diagnostic, JsonOptions));
            Equal(saved, Preferences(window).Value.FullscreenOverlayPlacement, "Layout cycling replaced the user's position.");
            Point after = OverlayOffset(window);
            Near(before.X, after.X, "Horizontal position was not restored.");
            Near(before.Y, after.Y, "Vertical position was not restored.");
        });
        Run("Reset returns a custom overlay to the default bottom-center position", () =>
        {
            var (window, root, _) = OverlayScenario();
            Invoke(window, "ApplyOverlayDrag", 170d, 140d);
            Invoke(window, "ResetFullscreenOverlayPosition");
            True(!Preferences(window).Value.FullscreenOverlayPlacement.HasCustomPosition, "Reset retained a custom position.");
            Popup popup = OverlayPopup(window);
            Border surface = (Border)Field(window, "_fullscreenOverlaySurface")!;
            Point reset = OverlayOffset(window);
            Near((1920 - popup.Width) / 2, reset.X, "Reset did not center the overlay.");
            Near(1080 - surface.DesiredSize.Height - 12, reset.Y, "Reset did not return to the bottom inset.");
            AssertFullscreenGeometry(window, root, 1920, 1080);
        });
        Run("A canceled drag restores the original placement without lingering drag state", () =>
        {
            var (window, _, policy) = OverlayScenario();
            FullscreenOverlayPlacement original = Preferences(window).Value.FullscreenOverlayPlacement;
            Point originalOffset = OverlayOffset(window);
            SetField(window, "_overlayDragStartPlacement", original);
            policy.BeginDrag(100);
            Invoke(window, "ApplyOverlayDrag", 170d, 140d);
            Invoke(window, "FullscreenOverlay_DragCompleted", Field(window, "_fullscreenDragHandle")!, new DragCompletedEventArgs(0, 0, true));
            Equal(original, Preferences(window).Value.FullscreenOverlayPlacement, "Cancel did not restore the original placement.");
            Near(originalOffset.X, OverlayOffset(window).X, "Cancel did not restore the horizontal offset.");
            Near(originalOffset.Y, OverlayOffset(window).Y, "Cancel did not restore the vertical offset.");
            True(!policy.IsDragging, "Canceled dragging left interaction pinned open.");
        });
    }

    private static (MainWindow Window, Grid Root, FullscreenOverlayVisibilityPolicy Policy) OverlayScenario()
    {
        var (window, root) = NewWindow();
        Preferences(window).Value.FullscreenOverlayPlacement = new();
        PrepareOverlay(window, root, 0);
        return (window, root, OverlayPolicy(window));
    }

    private static void PrepareOverlay(MainWindow window, Grid root, long now)
    {
        Apply(window, true);
        Layout(root, 1920, 1080);
        OverlayPolicy(window).Enter(now);
        Invoke(window, "SetFullscreenControlsVisible", true);
        Layout(root, 1920, 1080);
    }

    private static FullscreenOverlayVisibilityPolicy OverlayPolicy(MainWindow window) => (FullscreenOverlayVisibilityPolicy)Field(window, "_fullscreenOverlayVisibility")!;
    private static PreferencesStore Preferences(MainWindow window) => (PreferencesStore)Field(window, "_preferences")!;
    private static Grid OverlayHeader(MainWindow window) => (Grid)Field(window, "_fullscreenOverlayHeader")!;
    private static Popup OverlayPopup(MainWindow window) => (Popup)Field(window, "_fullscreenOverlay")!;
    private static Point OverlayOffset(MainWindow window) => new(OverlayPopup(window).HorizontalOffset, OverlayPopup(window).VerticalOffset);
    private static void EvaluatePointer(MainWindow window, Point point, bool moved, bool hovered, long now) =>
        Invoke(window, "EvaluateFullscreenPointer", point, moved, hovered, now);

    private static void RenderOverlayHeader(MainWindow window)
    {
        Border surface = (Border)Field(window, "_fullscreenOverlaySurface")!;
        double width = OverlayPopup(window).Width;
        surface.Measure(new Size(width, double.PositiveInfinity));
        double height = surface.DesiredSize.Height;
        surface.Arrange(new Rect(0, 0, width, height));
        surface.UpdateLayout();
        Render(surface, (int)Math.Ceiling(width), (int)Math.Ceiling(height), "fullscreen-overlay.png");
        AssertPopupRemainsClosed(window);
    }

    private static object OverlayDiagnostics(MainWindow window, string state)
    {
        Border surface = (Border)Field(window, "_fullscreenOverlaySurface")!;
        StackPanel panel = (StackPanel)Field(window, "_fullscreenOverlayPanel")!;
        return new { state, offset = OverlayOffset(window).ToString(),
            desiredWidth = surface.DesiredSize.Width, desiredHeight = surface.DesiredSize.Height,
            actualWidth = surface.ActualWidth, actualHeight = surface.ActualHeight,
            placement = Preferences(window).Value.FullscreenOverlayPlacement,
            children = panel.Children.OfType<FrameworkElement>().Select(child => new
            { type = child.GetType().Name, name = child.Name, desiredWidth = child.DesiredSize.Width, desired = child.DesiredSize.Height,
                actualWidth = child.ActualWidth, actual = child.ActualHeight, margin = child.Margin.ToString(), height = child.Height.ToString(), child.Visibility }).ToArray() };
    }
}
