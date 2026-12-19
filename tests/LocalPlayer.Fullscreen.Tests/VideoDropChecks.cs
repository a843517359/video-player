using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LocalPlayer;
using LocalPlayer.Controls;
using LocalPlayer.Playback;

internal static partial class Program
{
    // Exercise Windows OLE hit testing, including the disabled child HWND created
    // by embedded mpv. Move only this non-activating test window, never the pointer.
    private static void VerifyVideoDrop() => VerifyVideoDrop(direct: false);

    // Drive the registered target with a real CF_HDROP data object without
    // needing a stationary desktop pointer. --video-drop also checks hit testing.
    private static void VerifyVideoDrop(bool direct) => WithQueueRegressionState(folder =>
    {
        var sample = Path.Combine(RepositoryRoot(), "artifacts", "smoke", "同名字幕演示.avi");
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH",
            Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        string Clip(string name)
        {
            var path = Path.Combine(folder, name + ".avi");
            File.Copy(sample, path);
            File.WriteAllText(Path.ChangeExtension(path, ".srt"), $"1\n00:00:00,000 --> 00:00:09,500\n{name}\n");
            return path;
        }
        var first = Clip("视频 1");
        var second = Clip("视频 2 (A & B)!");
        var third = Clip("视频 3");
        var window = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
            Width = 1520, Height = 660, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Opacity = 0.01, ShowInTaskbar = false, ShowActivated = false, Topmost = !direct
        };
        var video = (NativeVideoHost)Field(window, "_videoHost")!;
        var surface = Element(window, "VideoContainer");
        PlayerSnapshot? State() => window.Playback.Snapshot;
        void WaitForClip(string path) => PumpUntil(() =>
            State() is { Session: { } session, IsPaused: false, Position: > .1 } state && session.Path == path &&
            state.SubtitleTracks.Any(t => t.Id == state.SelectedSubtitleId && t.ExternalPath == Path.ChangeExtension(path, ".srt")),
            "Dropped clip or sidecar did not load: " + path);

        try
        {
            window.Show();
            PumpUntil(() => window.IsLoaded && surface.ActualWidth > 0, "Window did not load.");
            nint hwnd = new WindowInteropHelper(window).Handle;
            bool OverPlayer()
            {
                if (!GetCursorPos(out var point)) return false;
                nint target = WindowFromPoint(point);
                return target == hwnd || IsChild(hwnd, target);
            }
            int nativeDrops = 0;
            video.FilesDropped += _ => nativeDrops++;
            void DropAt(double fraction, params string[] paths)
            {
                window.UpdateLayout();
                var relative = new Point(surface.ActualWidth * fraction, surface.ActualHeight / 2);
                if (direct)
                {
                    var target = video.RegisteredDropTarget ??
                        throw new InvalidOperationException("Video host did not register its OLE target.");
                    var data = (System.Runtime.InteropServices.ComTypes.IDataObject)new DataObject(DataFormats.FileDrop, paths);
                    var point = surface.PointToScreen(relative);
                    long coordinates = ((long)(int)point.Y << 32) | (uint)(int)point.X;
                    var allowed = DragDropEffects.Copy | DragDropEffects.Move;
                    target.DragEnter(data, 0, coordinates, ref allowed);
                    Equal(DragDropEffects.Copy, allowed, "Drag must not move the original file.");
                    target.Drop(data, 0, coordinates, ref allowed);
                    Equal(DragDropEffects.Copy, allowed, "Drop did not deliver the files.");
                    return;
                }
                for (int i = 0; i < 2; i++)
                {
                    True(GetCursorPos(out var point), "Cannot locate pointer for OLE test.");
                    var target = surface.PointToScreen(relative);
                    var origin = window.PointToScreen(new Point());
                    True(SetWindowPos(hwnd, 0, (int)(origin.X + point.X - target.X), (int)(origin.Y + point.Y - target.Y),
                        0, 0, 0x0015), "Test window positioning failed.");
                    window.UpdateLayout();
                }
                True(OverPlayer(), "Pointer is not over this test window. Skipping drop.");
                var info = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
                };
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
                    info.ArgumentList.Add(typeof(Program).Assembly.Location);
                info.ArgumentList.Add("--drop-source");
                info.ArgumentList.Add(hwnd.ToString());
                info.ArgumentList.Add(video.Handle.ToString());
                foreach (var path in paths) info.ArgumentList.Add(path);
                using var child = Process.Start(info)!;
                try { PumpUntil(() => child.HasExited, "OLE drop timed out."); }
                finally { if (!child.HasExited) child.Kill(); }
                var result = (DragDropEffects)child.ExitCode;
                if (result != DragDropEffects.Copy) Console.WriteLine(child.StandardOutput.ReadToEnd());
                SetWindowPos(hwnd, 0, -32000, -32000, 0, 0, 0x0015);
                Console.WriteLine($"Drop at {fraction:P0} of the video area: {result}, native drops: {nativeDrops}");
                Equal(DragDropEffects.Copy, result, "Drop rejected or unsafe effect.");
            }
            if (direct) window.OpenLaunchPaths([first]);
            else DropAt(.5, first);
            WaitForClip(first);
            long generation = State()!.Session!.Generation;
            True(surface.ActualWidth > 2.5 * surface.ActualHeight, "Fixture must have black side bars.");
            DropAt(.89, second);
            WaitForClip(second);
            Equal(generation + 1, State()!.Session!.Generation, "Drop on black bar loaded more than once.");
            Apply(window, true);
            DropAt(.5, third, first);
            WaitForClip(third);
            Equal(generation + 2, State()!.Session!.Generation, "Drop on video loaded more than once.");
            True(QueueRows(window).Select(row => row.Path).SequenceEqual(new[] { third, first }), "Drop order lost.");
            Equal(2, nativeDrops, "Playing video was not handled by the native host.");
            var subtitle = Path.Combine(folder, "外置字幕.srt");
            File.Copy(Path.ChangeExtension(first, ".srt"), subtitle);
            DropAt(.5, subtitle);
            PumpUntil(() => State() is { } state && state.SubtitleTracks.Any(track =>
                track.Id == state.SelectedSubtitleId && track.ExternalPath == subtitle), "Subtitle drop failed.");
            Equal(generation + 2, State()!.Session!.Generation, "Subtitle drop replaced the video.");
        }
        finally { window.Close(); PumpUntil(() => !window.IsLoaded, "The drop test window did not close."); }
    });

    private static int RunDropSource(nint hwnd, nint video, string[] paths)
    {
        if (paths.Length == 0 || paths.Any(path => !Path.GetFullPath(path).StartsWith(
                Path.Combine(output, "queue-regression") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            return 0;
        var source = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20, Top = -20, Width = 4, Height = 4, Opacity = 0
        };
        source.Show();
        GetCursorPos(out var start);
        bool OverTestWindow()
        {
            if (!GetCursorPos(out var point)) return false;
            nint hit = WindowFromPoint(point);
            if (hit != 0 && (hit == hwnd || hit == video || IsChild(hwnd, hit))) return true;
            var kind = new System.Text.StringBuilder(256);
            if (hit != 0) GetClassName(hit, kind, kind.Capacity);
            Console.WriteLine($"Pointer left the test target; cancelling. Delta {point.X - start.X},{point.Y - start.Y}, hit {kind}.");
            return false;
        }
        try
        {
            var clock = Stopwatch.StartNew();
            bool accepted = false;
            source.PreviewGiveFeedback += (_, e) =>
            {
                accepted = (e.Effects & DragDropEffects.Copy) != 0;
                e.UseDefaultCursors = false;
                e.Handled = true;
            };
            source.PreviewQueryContinueDrag += (_, e) =>
            {
                e.Action = e.EscapePressed || !OverTestWindow() || clock.ElapsedMilliseconds > 2000
                    ? DragAction.Cancel : accepted ? DragAction.Drop : DragAction.Continue;
                e.Handled = true;
            };
            if (!OverTestWindow()) return 0;
            var data = new DataObject(DataFormats.FileDrop, paths);
            nint own = new WindowInteropHelper(source).Handle;
            GetCursorPos(out var screen);
            var origin = source.PointToScreen(new Point());
            int position = (((screen.Y - (int)origin.Y) & 65535) << 16) | ((screen.X - (int)origin.X) & 65535);
            // Wake OLE on the hidden source's own message queue at the current
            // pointer position. No system mouse events or clipboard are needed.
            using var wake = new Timer(_ => PostMessage(own, 0x0200, 0, position), null, 20, 20);
            var result = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            Console.WriteLine($"OLE accepted={accepted} after {clock.ElapsedMilliseconds} ms.");
            return (int)result;
        }
        finally { source.Close(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, System.Text.StringBuilder buffer, int length);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
}
