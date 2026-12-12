using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;
using LocalPlayer.Subtitles;

internal static partial class Program
{
    private static void VerifySubtitlePlayback()
    {
        var folder = Path.Combine(output, "subtitles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", Path.Combine(folder, "settings"));
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH", Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        var video = Path.Combine(folder, "首句.avi");
        File.Copy(Path.Combine(RepositoryRoot(), "artifacts", "smoke", "同名字幕演示.avi"), video);
        var primary = Path.ChangeExtension(video, ".srt");
        var second = Path.ChangeExtension(video, ".en.srt");
        File.WriteAllText(primary, "1\n00:00:00,000 --> 00:00:00,350\nOPENING\n\n2\n00:00:01,000 --> 00:00:09,500\nPRIMARY\n");
        File.WriteAllText(second, "1\n00:00:00,000 --> 00:00:09,500\nSECONDARY\n");

        using var host = new HwndSource(new HwndSourceParameters("Hidden subtitle integration test")
        {
            Width = 640, Height = 360, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, _) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        var preferences = ((PreferencesStore)Field(window, "_preferences")!).Value;
        preferences.SecondarySubtitleStyle = new SubtitleStyleSettings { VerticalPosition = 8, FontSize = 62, TextColor = "#00FF00" };
        PlayerSnapshot? Snapshot() => Field(window, "_snapshot") as PlayerSnapshot;
        string? Read(string key) { lock (Field(player, "_gate")!) return (string?)Invoke(player, "ReadString", key); }
        string Label(string field) => ((TextBlock)Element(window, field)).Text;
        bool HasGreenText(string path)
        {
            using var file = File.OpenRead(path);
            var image = new FormatConvertedBitmap(BitmapFrame.Create(file, BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad), PixelFormats.Bgra32, null, 0);
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            int green = 0;
            for (int i = 0; i < pixels.Length / 3; i += 4)
                if (pixels[i] < 80 && pixels[i + 1] > 200 && pixels[i + 2] < 80) green++;
            return green > 12;
        }
        try
        {
            player.Initialize(host.Handle);
            ((ComboBox)Element(window, "SpeedPicker")).SelectedIndex = 5;
            Invoke(window, "PlayFile", video, false, false);
            bool seen = false;
            PumpUntil(() => seen |= Read("sub-text") == "OPENING", "The first 350 ms cue was missed at 2x.");
            PumpUntil(() => Snapshot() is { Position: > 1.4, Speed: 2 } s && s.SubtitleTracks.Count == 2, "Playback did not advance.");
            player.SetPause(true);
            PumpUntil(() => Snapshot()?.IsPaused == true, "Could not pause.");
            var id = Snapshot()!.SubtitleTracks.First(track => track.ExternalPath == second).Id;
            ((ComboBox)Element(window, "SecondarySubtitlePicker")).SelectedValue = id;
            PumpUntil(() => Snapshot()?.SelectedSecondarySubtitleId == id && Read("secondary-sub-text") == "SECONDARY",
                "The secondary picker did not select the English track.");
            Invoke(window, "SetDelay", -0.2);
            Invoke(window, "SetSecondaryDelay", 0.1);
            string screenshot = Path.Combine(folder, "dual.png");
            player.Screenshot(screenshot);
            True(HasGreenText(screenshot), "The actual screenshot omitted the styled second track at the top.");
            Invoke(window, "SelectPrimarySubtitle", -1L);
            PumpUntil(() => Snapshot() is { SelectedSubtitleId: < 0, SelectedSecondarySubtitleId: > 0 }, "Cannot turn off primary alone.");
            Equal("仅第二字幕", Label("ActiveSubtitleState"), "Wrong state after disabling only the primary track.");
            True(Element(window, "CopySecondaryPathButton").IsEnabled, "Cannot copy the second subtitle's path.");
            Invoke(window, "Rescan_Click", window, new RoutedEventArgs());
            PumpUntil(() => Label("StatusText").Contains("扫描完成"), "An unchanged rescan never completed.");
            Invoke(window, "PlayFile", video, false, false);
            PumpUntil(() => Snapshot() is { SelectedSubtitleId: < 0, SelectedSecondarySubtitleId: > 0 }, "The saved pair was not restored.");
            True(Read("sub-delay")?.StartsWith("-0.2", StringComparison.Ordinal) == true &&
                Read("secondary-sub-delay")?.StartsWith("0.1", StringComparison.Ordinal) == true, "Primary and secondary delays were not restored.");
            Invoke(window, "SelectPrimarySubtitle", Snapshot()!.SelectedSecondarySubtitleId);
            PumpUntil(() => Snapshot() is { SelectedSubtitleId: > 0, SelectedSecondarySubtitleId: < 0 }, "Could not promote secondary.");
            Invoke(window, "StopPlayback", true);
            File.WriteAllText(second, "broken");
            Invoke(window, "PlayFile", video, false, false);
            PumpUntil(() => Snapshot() is { SelectedSubtitleId: > 0 } s && s.SubtitleTracks.Any(t =>
                t.Id == s.SelectedSubtitleId && t.ExternalPath == primary), "A broken remembered file suppressed the good primary.");
            True(Label("SubtitleStatus").Contains("自动切换"), "Missing fallback notice.");
            Invoke(window, "RestoreAutoSubtitles_Click", window, new RoutedEventArgs());
            PumpUntil(() => Label("StatusText").Contains("扫描完成"), "Restoring automatic selection did not finish.");
            True(preferences.Bookmarks[video].SubtitlePath is null && !preferences.Bookmarks[video].SubtitlesOff, "Manual override was not cleared.");
        }
        finally { Invoke(window, "Window_Closing", window, new CancelEventArgs()); }
    }
}
