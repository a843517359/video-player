using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

internal static partial class Program
{
    // Mount the actual WPF tree in a hidden parent so libmpv resizes with the
    // native child HWND. A detached WPF layout alone cannot verify that.
    private static void VerifyDockPlayback()
    {
        string folder = Path.Combine(output, "dock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH", Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        using var host = new HwndSource(new HwndSourceParameters("Hidden fullscreen dock test")
        {
            Width = 1440, Height = 810, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, root) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        PlayerSnapshot? State() => window.Playback.Snapshot;
        try
        {
            Apply(window, true);
            host.RootVisual = root;
            var policy = (FullscreenOverlayVisibilityPolicy)Field(window, "_fullscreenOverlayVisibility")!;
            policy.Enter(Environment.TickCount64);
            Invoke(window, "SetFullscreenControlsVisible", true);
            root.UpdateLayout();
            Invoke(window, "PlayFile", Path.Combine(RepositoryRoot(), "artifacts", "smoke", "同名字幕演示.avi"), false, false);
            PumpUntil(() => State() is { Position: > 1, SelectedSubtitleId: > 0 }, "Subtitle sample did not start.");
            player.SetPause(true);
            PumpUntil(() => State()?.IsPaused == true, "Test clip did not pause.");
            CheckFrame("visible", true);
            Invoke(window, "ToggleSubtitleDetails");
            CheckFrame("expanded", true);
            Invoke(window, "HideFullscreenControls", false);
            CheckFrame("hidden", false);
            Invoke(window, "ToggleFullscreenControls");
            CheckFrame("restored", true);
        }
        finally { ShutdownWindow(window); }

        void CheckFrame(string label, bool dockVisible)
        {
            root.UpdateLayout();
            AssertFullscreenGeometry(window, root, root.ActualWidth, root.ActualHeight, dockVisible);
            var scale = VisualTreeHelper.GetDpi(root);
            double bottom = dockVisible ? Bounds(Element(window, "FullscreenDock"), root).Top : root.ActualHeight;
            string path = Path.Combine(folder, label + ".png");
            BitmapFrame? frame = null;
            PumpUntil(() =>
            {
                Invoke(player, "RunCommand", (object)new[] { "screenshot-to-file", path, "window" });
                using var stream = File.OpenRead(path);
                frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                return Math.Abs(frame.PixelHeight - bottom * scale.DpiScaleY) <= 1 &&
                    Math.Abs(frame.PixelWidth - root.ActualWidth * scale.DpiScaleX) <= 1;
            }, $"Native frame does not match the video area with dock {label}.");
            Console.WriteLine($"Dock {label}: video {frame!.PixelWidth}×{frame.PixelHeight}, expected bottom {bottom * scale.DpiScaleY:F1}px");
            if (label != "visible") return;

            // RenderTargetBitmap omits child HWNDs. Include the verified native
            // frame at its measured location for the layout preview.
            var preview = new RenderTargetBitmap(frame.PixelWidth, (int)Math.Round(root.ActualHeight * scale.DpiScaleY),
                scale.PixelsPerInchX, scale.PixelsPerInchY, PixelFormats.Pbgra32);
            preview.Render(root);
            var video = new DrawingVisual();
            using (var drawing = video.RenderOpen())
                drawing.DrawImage(frame, new Rect(0, 0, frame.PixelWidth / scale.DpiScaleX, frame.PixelHeight / scale.DpiScaleY));
            preview.Render(video);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(preview));
            using var file = File.Create(Path.Combine(output, "dock-playback.png"));
            encoder.Save(file);
        }
    }
}
