using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using LocalPlayer.Controls;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void RunSliderChecks()
    {
        Run("Up and Down adjust volume after transport clicks without moving the playhead", () => WithQueueRegressionState(_ =>
        {
            var (window, root) = NewWindow();
            var seek = (Slider)Element(window, "SeekSlider");
            var volume = (Slider)Element(window, "VolumeSlider");
            var speed = (ComboBox)Element(window, "SpeedPicker");
            var originalSpeed = speed.SelectedIndex;
            bool Press(Key key, FrameworkElement focus, bool repeat = false) =>
                (bool)Invoke(window, "HandleShortcutFrom", key, ModifierKeys.None, repeat, focus)!;
            seek.IsEnabled = true;
            seek.Maximum = 300;
            seek.Value = 90;
            volume.Value = 45;
            foreach (var full in new[] { false, true })
            {
                Apply(window, full);
                if (full) Invoke(window, "SetFullscreenControlsVisible", true);
                Layout(root, 1280, 720);
                foreach (var name in new[] { "PlayButton", "MuteButton", "SeekSlider", "VolumeSlider", "SpeedPicker" })
                {
                    var focus = Element(window, name);
                    True(Press(Key.Up, focus) && Press(Key.Up, focus, true), $"Up was blocked by {name}.");
                    Near(55, volume.Value, $"Up did not add five points per event after using {name}.");
                    True(Press(Key.Down, focus) && Press(Key.Down, focus), $"Down was blocked by {name}.");
                    Near(45, volume.Value, $"Two Down taps were lost after using {name}.");
                }
                Near(90, seek.Value, "Volume keys moved the seek thumb.");
                Equal(originalSpeed, speed.SelectedIndex, "Volume keys changed the speed.");
            }
            Invoke(window, "SetFullscreenControlsVisible", false);
            volume.Value = 98;
            True(Press(Key.Up, window), "Hidden dock blocked Up.");
            Near(100, volume.Value, "Volume was not clamped to 100.");
            volume.Value = 2;
            True(Press(Key.Down, window), "Hidden dock blocked Down.");
            Near(0, volume.Value, "Volume was not clamped to zero.");
            True(Press(Key.Up, window), "Up did not restore volume from mute.");
            Equal("5%", ((TextBlock)Element(window, "VolumeText")).Text, "Displayed volume was stale.");
            Apply(window, false);
            foreach (var focus in new FrameworkElement[] { new TextBox(), Element(window, "QueueList"),
                         new ListBoxItem(), Element(window, "SubtitlePicker"), new ComboBoxItem(), Element(window, "PlaylistTab") })
                True(!Press(Key.Up, focus) && !Press(Key.Down, focus), $"Volume keys interrupted {focus.GetType().Name}.");
            Near(5, volume.Value, "Navigation changed volume.");
        }));

        Run("Both transport sliders accept the first unfocused press and release exactly once", () =>
        {
            var (window, root) = NewWindow();
            Layout(root, 1280, 820);
            foreach (var name in new[] { "SeekSlider", "VolumeSlider" })
            {
                var slider = (PlaybackSlider)Element(window, name);
                slider.IsEnabled = true;
                slider.Value = slider.Maximum;
                int commits = 0;
                slider.AdjustmentCompleted += (_, _) => commits++;
                // With no presentation source, GetPosition returns the left edge
                // and capture fails. The tap must still reach the commit handler.
                var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
                slider.RaiseEvent(press);
                True(press.Handled && !slider.IsAdjusting && !slider.IsKeyboardFocusWithin, $"{name}: press was lost or stuck.");
                Equal(slider.Minimum, slider.Value, $"{name}: missed the start of the track.");
                slider.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 1, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
                Equal(1, commits, $"{name}: unexpected commit count.");
            }
        });
        Run("Track edges, vertical hit areas and rapid alternate taps work in both window modes", () =>
        {
            var (window, root) = NewWindow();
            var seek = (PlaybackSlider)Element(window, "SeekSlider");
            var volume = (PlaybackSlider)Element(window, "VolumeSlider");
            seek.Maximum = 7200;
            seek.IsEnabled = true;
            foreach (var full in new[] { false, true })
            {
                Apply(window, full);
                if (full) Invoke(window, "SetFullscreenControlsVisible", true);
                Layout(root, 1280, 720);
                foreach (var slider in new[] { seek, volume })
                {
                    var bounds = Bounds(slider, root);
                    foreach (var x in new[] { 1d, bounds.Width * .25, bounds.Width * .75, bounds.Width - 1 })
                    foreach (var y in new[] { 1d, bounds.Height - 1 })
                    {
                        // A raw visual hit also returns the old bounds of collapsed
                        // window chrome. Exclude it as WPF's input routing does.
                        DependencyObject? hit = null;
                        VisualTreeHelper.HitTest(root,
                            node => node is UIElement ui && (!ui.IsHitTestVisible || ui.Visibility != Visibility.Visible)
                                ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
                            result => { hit = result.VisualHit; return HitTestResultBehavior.Stop; },
                            new PointHitTestParameters(new Point(bounds.X + x, bounds.Y + y)));
                        True(hit == slider || (hit != null && slider.IsAncestorOf(hit)), $"{slider.Name}: hit area missed {x},{y}.");
                    }
                    foreach (double fraction in new[] { 1d, .25, .75, .52, .50, 0d })
                    {
                        TapSlider(slider, fraction);
                        Near(slider.Maximum * fraction, slider.Value, $"{slider.Name}: stale thumb after rapid tap.");
                    }
                    Invoke(slider, "BeginAdjustment", -10d);
                    Equal(slider.Minimum, slider.Value, "Dragging left must clamp.");
                    Invoke(slider, "UpdateAdjustment", slider.ActualWidth + 10);
                    Equal(slider.Maximum, slider.Value, "Dragging right must clamp.");
                    slider.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 2) { RoutedEvent = Mouse.LostMouseCaptureEvent });
                    True(!slider.IsAdjusting, "Loss of pointer capture left the slider active.");
                }
            }
        });
    }

    private static double SliderX(PlaybackSlider slider, double fraction)
    {
        var track = (Track)slider.Template.FindName("PART_Track", slider);
        return track.Thumb.ActualWidth / 2 + fraction * (track.ActualWidth - track.Thumb.ActualWidth);
    }

    private static void TapSlider(PlaybackSlider slider, double fraction)
    {
        Invoke(slider, "BeginAdjustment", SliderX(slider, fraction));
        Invoke(slider, "CompleteAdjustment");
    }

    private static void VerifySliderPlayback()
    {
        var folder = Path.Combine(output, "slider-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH", Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        using var host = new HwndSource(new HwndSourceParameters("Hidden slider test")
        {
            Width = 640, Height = 360, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, root) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        var seek = (PlaybackSlider)Element(window, "SeekSlider");
        var volume = (PlaybackSlider)Element(window, "VolumeSlider");
        PlayerSnapshot? State() => window.Playback.Snapshot;
        try
        {
            Layout(root, 1280, 820);
            player.Initialize(host.Handle);
            Invoke(window, "PlayFile", Path.Combine(RepositoryRoot(), "artifacts", "smoke", "同名字幕演示.avi"), false, false);
            PumpUntil(() => State()?.Position > .1, "Sample did not start.");
            player.SetPause(true);
            PumpUntil(() => State()?.IsPaused == true && seek.IsEnabled, "Could not pause sample.");
            TapSlider(seek, .4);
            PumpUntil(() => State() is { IsPaused: true, Position: > 3.89 and < 4.11 }, "First unfocused seek failed.");
            Apply(window, true);
            Invoke(window, "SetFullscreenControlsVisible", true);
            Layout(root, 1280, 720);
            TapSlider(volume, .25);
            TapSlider(volume, .75);
            TapSlider(seek, .8);
            TapSlider(seek, .2);
            PumpUntil(() => State() is { Position: > 1.89 and < 2.11, Volume: > 74.9 and < 75.1 },
                "Rapid taps did not leave the last position and volume active.");
            Invoke(seek, "BeginAdjustment", SliderX(seek, .3));
            Invoke(seek, "UpdateAdjustment", SliderX(seek, .6));
            var before = State();
            Invoke(volume, "BeginAdjustment", SliderX(volume, .05));
            Invoke(volume, "UpdateAdjustment", SliderX(volume, .48));
            PumpUntil(() => State() != before && State() is { Volume: > 47.9 and < 48.1 }, "Live volume drag did not reach mpv.");
            Near(6, seek.Value, "A playback update overwrote the seek preview.");
            Near(2, State()!.Position, "Seek was sent prematurely during drag.");
            Invoke(volume, "CompleteAdjustment");
            Invoke(seek, "CompleteAdjustment");
            PumpUntil(() => State() is { IsPaused: true, Position: > 5.89 and < 6.11 }, "Drag release failed.");
        }
        finally { ShutdownWindow(window); }
    }
}
