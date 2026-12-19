using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using LocalPlayer.Playback;
using LocalPlayer.Views;

internal static partial class Program
{
    private static void RunThemeChecks()
    {
        Run("Header and window title show the running player version at minimum width", () =>
        {
            var (window, root) = NewWindow();
            Layout(root, 924, 611);
            var name = (TextBlock)Element(window, "PlayerNameText");
            var version = (TextBlock)Element(window, "PlayerVersionText");
            var assembly = typeof(LocalPlayer.App).Assembly;
            var expected = "v" + System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly.Location).ProductVersion!.Split('+')[0];
            Equal(expected, version.Text, "Version does not match the player build.");
            Equal($"本地播放器 {expected}", window.Title, "Unexpected idle title.");
            var bounds = Bounds(version, root);
            True(bounds.Width >= version.DesiredSize.Width && bounds.Height > 0 &&
                bounds.Left > Bounds(name, root).Right && bounds.Right < Bounds(Element(window, "SidebarToggleButton"), root).Left,
                "Version overlaps branding or actions at minimum width.");
            CheckContrast(version.Foreground, ((Border)version.Parent).Background, "Version label");
        });
        Run("Dark dropdowns retain a full-width click target and readable speed labels", () =>
        {
            var (window, root) = NewWindow();
            Layout(root, 1280, 820);
            foreach (var name in new[] { "SubtitlePicker", "SecondarySubtitlePicker", "SpeedPicker" })
            {
                var combo = (ComboBox)Element(window, name);
                var toggle = (ToggleButton)combo.Template.FindName("DropToggle", combo);
                var chevron = Descendants<System.Windows.Shapes.Path>(toggle).Single();
                True(toggle.ActualWidth >= combo.ActualWidth - 2 && toggle.ActualHeight >= combo.ActualHeight - 2,
                    $"{name} does not respond over the full field.");
                True(Bounds(chevron, combo).Left > combo.ActualWidth - 30, $"{name} arrow overlaps the value.");
                CheckContrast(combo.Foreground, combo.Background, name);
            }
            var speed = (ComboBox)Element(window, "SpeedPicker");
            CheckContrast(((ComboBoxItem)speed.SelectedItem).Foreground, speed.Background, "Selected speed");
            var open = (Button)Element(window, "EmptyOpenButton");
            CheckContrast(open.Foreground, open.Background, "Open button");
            Equal(Visibility.Collapsed, Element(window, "VideoHeading").Visibility, "Empty metadata takes up space.");
            Layout(root, 924, 611);
            Render(root, 924, 611, "cinema-minimum.png");
        });
        Run("Transport glyphs follow state and both slider fills span their active track", () =>
        {
            var (window, root) = NewWindow();
            var play = (Button)Element(window, "PlayButton");
            var seek = (Slider)Element(window, "SeekSlider");
            seek.IsEnabled = true;
            seek.Value = 0.6;
            Layout(root, 1280, 820);
            string Glyph() => Descendants<System.Windows.Shapes.Path>(play).Single().Data.ToString();
            var first = Glyph();
            play.Content = "⏸";
            Layout(root, 1280, 820);
            True(first != Glyph(), "Play and pause look identical.");
            foreach (var name in new[] { "SeekSlider", "VolumeSlider" })
            {
                var slider = (Slider)Element(window, name);
                var track = Descendants<Track>(slider).Single();
                var fill = Descendants<Border>(track.DecreaseRepeatButton).Single();
                True(fill.ActualWidth > 20 && fill.ActualWidth >= Bounds(track.Thumb, slider).Left - 1, $"{name} has no visible progress.");
            }
        });
        Run("Quality dialog renders all decoder and quality choices in the application theme", () =>
        {
            var dialog = new VideoSettingsWindow(new());
            var content = (FrameworkElement)dialog.Content;
            dialog.Content = null;
            var root = new Border { Background = dialog.Background, Child = content };
            root.Resources.MergedDictionaries.Add(dialog.Resources);
            TextBlock.SetForeground(root, dialog.Foreground);
            TextBlock.SetFontFamily(root, dialog.FontFamily);
            TextBlock.SetFontSize(root, dialog.FontSize);
            Layout(root, 704, 721);
            var choices = Descendants<RadioButton>(root).ToList();
            Equal(10, choices.Count, "Missing video settings choices.");
            Equal(3, choices.Count(item => item.IsChecked is true), "Missing selected modes.");
            foreach (var choice in choices) CheckContrast(choice.Foreground, choice.Background, "Quality choice");
            Render(root, 704, 721, "cinema-quality.png");
            var previews = 0;
            dialog.PreviewChanged += _ => previews++;
            foreach (var id in new[] { "sharpen", "quality", "d3d11va", "amd" })
                choices.Single(item => Equals(item.Tag, id)).IsChecked = true;
            Equal(4, previews, "One independent preview is expected per click.");
            Equal("amd", dialog.Settings.EnhancementMode, "Enhancement was lost.");
            Equal("quality", dialog.Settings.QualityPreset, "Enhancement changed the quality preset.");
            Equal("d3d11va", dialog.Settings.DecoderMode, "Enhancement changed the decoder.");
            dialog.SetEnhancementStatus("未增强 · 当前画面无需放大");
            Layout(root, 584, 441);
            Render(root, 584, 441, "cinema-enhancement-small.png");
        });
    }

    private static void VerifyCodecWarning(string fixture) => WithQueueRegressionState(folder =>
    {
        var video = Path.Combine(folder, "RealVideo.rmvb");
        File.Copy(fixture, video);
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH",
            Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        using var host = new HwndSource(new HwndSourceParameters("RealVideo playback")
        {
            Width = 640, Height = 360, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, _) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        var settings = new VideoPlaybackSettings { DecoderMode = "d3d11va", EnhancementMode = "amd", QualityPreset = "quality" };
        var dialog = new VideoSettingsWindow(settings);
        var badge = (TextBlock)Element(window, "DecoderBadge");
        var status = (TextBlock)dialog.FindName("EnhancementStatusText");
        var actual = (TextBlock)dialog.FindName("PlaybackStatusText");
        SetField(window, "_videoSettingsDialog", dialog);
        SetField(window, "_previewVideoSettings", settings);
        try
        {
            player.ApplyVideoSettings(settings);
            player.Initialize(host.Handle);
            Invoke(window, "OpenLaunchPaths", (object)new[] { video });
            PumpUntil(() => status.Text.Contains("RealVideo (RV20) 格式不支持硬解") &&
                actual.Text.Contains("软件解码") && badge.Text.Contains("格式不支持硬解"), "Missing RealVideo explanation.");
            player.SetPause(true);
            var content = (FrameworkElement)dialog.Content;
            dialog.Content = null;
            var root = new Border { Background = dialog.Background, Child = content };
            root.Resources.MergedDictionaries.Add(dialog.Resources);
            TextBlock.SetForeground(root, dialog.Foreground);
            TextBlock.SetFontFamily(root, dialog.FontFamily);
            TextBlock.SetFontSize(root, dialog.FontSize);
            Layout(root, 704, 721);
            Render(root, 704, 721, "realvideo-quality.png");
            var manual = settings with { DecoderMode = "no" };
            SetField(window, "_previewVideoSettings", manual);
            player.ApplyVideoSettings(manual);
            PumpUntil(() => !badge.Text.Contains("格式不支持") && status.Text.Contains("已选择软件解码"),
                "Manual software choice kept the codec warning.");
        }
        finally { ShutdownWindow(window); }
    });

    private static void CheckContrast(Brush foreground, Brush background, string name)
    {
        static double Channel(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        static double Luminance(Color c) =>
            0.2126 * Channel(c.R / 255d) + 0.7152 * Channel(c.G / 255d) + 0.0722 * Channel(c.B / 255d);
        var ink = Luminance(((SolidColorBrush)foreground).Color);
        IEnumerable<Color> surfaces = background is GradientBrush gradient
            ? gradient.GradientStops.Select(stop => stop.Color) : [((SolidColorBrush)background).Color];
        foreach (var color in surfaces)
        {
            var paper = Luminance(color);
            True((Math.Max(ink, paper) + 0.05) / (Math.Min(ink, paper) + 0.05) >= 4.5, $"{name}: poor contrast.");
        }
    }
}
