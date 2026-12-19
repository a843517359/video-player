using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void VerifyTransportPlayback()
    {
        string folder = Path.Combine(output, "transport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", Path.Combine(folder, "state"));
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH", Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        var video = Path.Combine(folder, "片名 (A) & B!.avi");
        File.Copy(Path.Combine(RepositoryRoot(), "artifacts", "smoke", "同名字幕演示.avi"), video);
        using var host = new HwndSource(new HwndSourceParameters("Hidden transport test")
        {
            Width = 640, Height = 360, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, _) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        PlayerSnapshot? State() => window.Playback.Snapshot;
        void KeyAction(Key key, bool held = false) =>
            True((bool)Invoke(window, "HandleShortcut", key, ModifierKeys.None, held)!, $"Key not handled: {key}");
        void Wait(int ms)
        {
            var clock = Stopwatch.StartNew();
            PumpUntil(() => clock.ElapsedMilliseconds >= ms, "UI pump failed.");
        }
        byte[] Capture(string name)
        {
            var target = Path.Combine(folder, name + ".png");
            Invoke(player, "RunCommand", (object)new[] { "screenshot-to-file", target, "window" });
            using var stream = File.OpenRead(target);
            var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            int stride = (image.PixelWidth * image.Format.BitsPerPixel + 7) / 8;
            byte[] bytes = new byte[stride * image.PixelHeight];
            image.CopyPixels(bytes, stride, 0);
            return bytes;
        }
        try
        {
            player.Initialize(host.Handle);
            Invoke(window, "HandleFileDrop", (object)new[] { video });
            PumpUntil(() => State()?.Position > .1, "Dropped video did not start.");
            player.SetPause(true);
            PumpUntil(() => State()?.IsPaused == true, "Pause did not take effect.");
            player.Seek(1);
            PumpUntil(() => Math.Abs((State()?.Position ?? -1) - 1) < .11, "Failed initial positioning.");
            ((Slider)Element(window, "VolumeSlider")).Value = 43;
            Wait(1450);
            var plain = Capture("plain");
            KeyAction(Key.Up);
            PumpUntil(() => State() is { Volume: 48, IsPaused: true }, "Up did not raise mpv volume by 5.");
            Wait(140);
            var osd = Capture("volume");
            True(!plain.SequenceEqual(osd), "Native volume OSD has not appeared on the paused frame.");
            KeyAction(Key.Down);
            PumpUntil(() => State() is { Volume: 43, IsPaused: true }, "Down did not restore mpv volume.");
            Wait(1500);
            True(plain.SequenceEqual(Capture("cleared")), "Volume feedback remained after its timeout.");
            KeyAction(Key.Right);
            PumpUntil(() => State() is { IsPaused: true, Position: > 3.89 and < 4.11 }, "Right key must advance 3s once.");
            Capture("seek");
            Wait(380);
            KeyAction(Key.Right, true);
            KeyAction(Key.Right, true);
            PumpUntil(() => State() is { IsPaused: true, Position: > 6.89 and < 7.11 }, "Held Right must advance again, with rapid repeats limited.");
            KeyAction(Key.Left);
            PumpUntil(() => State() is { IsPaused: true, Position: > 3.89 and < 4.11 }, "Left key must rewind 3s.");
            Wait(380);
            KeyAction(Key.Left, true);
            PumpUntil(() => State() is { IsPaused: true, Position: > .89 and < 1.11 }, "Held Left must rewind again.");
            Wait(400);
            True(State() is { IsPaused: true, Position: > .89 and < 1.11 }, "Seeking continued after key release.");
            ((ComboBox)Element(window, "SpeedPicker")).SelectedIndex = 4;
            PumpUntil(() => State()?.Speed == 1.5, "Speed did not change.");
            Capture("speed");
        }
        finally { ShutdownWindow(window); }
    }
}
