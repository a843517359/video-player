using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Interop;
using System.Windows.Threading;
using LocalPlayer;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void VerifyStaleWindowCallbacks()
    {
        var (window, _) = NewWindow();
        var current = new PlaybackSession(2, 21, Path.Combine(output, "same.mkv"));
        var stale = new PlaybackSession(1, 20, current.Path);
        SetField(window, "_session", current);
        SetField(window, "_currentPath", current.Path);
        SetField(window, "_opening", true);
        Invoke(window, "MediaLoaded", stale);
        Invoke(window, "HandlePlaybackError", new PlaybackFailure(stale, "earlier file failed"));
        True((bool)Field(window, "_opening")!, "A stale callback consumed the current load request.");
        SetField(window, "_mediaLoaded", true);
        SetField(window, "_opening", false);
        Invoke(window, "MediaEnded", stale);
        var oldSnapshot = new PlayerSnapshot(true, 22, 60, 75, 1, "no", [], -1) { Session = stale };
        Invoke(window, "UpdateSnapshot", oldSnapshot);
        True(!(bool)Field(window, "_ended")! && Field(window, "_snapshot") is null, "An old callback changed the active file.");
        Invoke(window, "UpdateSnapshot", oldSnapshot with { Position = 5, Session = current });
        Equal(5d, ((PlayerSnapshot)Field(window, "_snapshot")!).Position, "The current session snapshot should reach the UI.");
        AssertNoNativeSurface(window);
    }

    // Opt-in real libmpv integration under a hidden HWND. The user's main
    // window, preferences, media files and keyboard focus are never involved.
    private static void VerifyWindowPlayback()
    {
        var root = RepositoryRoot();
        var folder = Path.Combine(output, "playback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", Path.Combine(folder, "settings"));
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH", Path.Combine(root, "runtimes", "win-x64", "native", "libmpv-2.dll"));
        var video = Path.Combine(folder, "演示.avi");
        File.Copy(Path.Combine(root, "artifacts", "smoke", "同名字幕演示.avi"), video);
        const string text = "1\n00:00:00,000 --> 00:00:09,500\n字幕测试\n";
        var chinese = Path.Combine(folder, "演示.zh-CN.srt");
        var english = Path.Combine(folder, "演示.en.srt");
        File.WriteAllText(chinese, text);
        File.WriteAllText(english, text);

        using var host = new HwndSource(new HwndSourceParameters("LocalPlayer isolated window playback")
        {
            Width = 320, Height = 180, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, _) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        PlayerSnapshot? Snapshot() => Field(window, "_snapshot") as PlayerSnapshot;
        try
        {
            player.Initialize(host.Handle);
            using (var lockFile = File.Open(english, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                Invoke(window, "PlayFile", video, false, false);
                PumpUntil(() => Snapshot()?.Duration > 0, "The normal Open flow never reached a loaded snapshot.");
                player.SetPause(true);
                PumpUntil(() => Snapshot() is { IsPaused: true } s && s.SubtitleTracks.Any(t =>
                    t.Id == s.SelectedSubtitleId && t.ExternalPath == chinese), "The ready Chinese subtitle was not automatically selected.");
                True(Snapshot()!.SubtitleTracks.All(t => t.ExternalPath != english), "The file still being written was passed to libmpv.");
                var session = player.CurrentSession;
                Invoke(window, "PlayFile", Path.Combine(folder, "unavailable.mp4"), false, false);
                Equal(session!, player.CurrentSession!, "Opening a missing file replaced the active media.");
                True((bool)Field(window, "_mediaLoaded")! && !(bool)Field(window, "_opening")!, "Missing entry reset the active UI.");
                Invoke(window, "TogglePlayback");
                PumpUntil(() => Snapshot() is { IsPaused: false }, "The original media cannot be resumed after the failed open.");
                Invoke(window, "TogglePlayback");
                PumpUntil(() => Snapshot() is { IsPaused: true }, "The original media cannot be paused after the failed open.");
            }
            PumpUntil(() => Snapshot()?.SubtitleTracks.Any(t => t.ExternalPath == english) == true,
                "A released subtitle was never added.");
            var state = Snapshot()!;
            True(state.SubtitleTracks.Any(t => t.ExternalPath == chinese && t.Id == state.SelectedSubtitleId),
                "The newly ready lower priority track displaced the Chinese subtitle.");
            var unreadable = Path.Combine(folder, "invalid.mp4");
            File.WriteAllBytes(unreadable, []);
            Invoke(window, "PlayFile", unreadable, false, false);
            PumpUntil(() => (bool)Field(window, "_stopped")! && Field(window, "_session") is null,
                "The engine rejected the replacement but the UI still considers it active.");
            Invoke(window, "PlayFile", video, false, false);
            PumpUntil(() => Snapshot()?.Session?.Path == video && Snapshot()!.Duration > 0,
                "A valid file cannot be opened after a decoder failure.");
            Invoke(window, "StopPlayback", true);
            True(player.CurrentSession is null && Field(window, "_currentPath") is null &&
                !(bool)Field(window, "_mediaLoaded")!, "Close did not clear both the engine and the UI.");
        }
        finally { Invoke(window, "Window_Closing", window, new CancelEventArgs()); }
    }

    private static void PumpUntil(Func<bool> predicate, string failure)
    {
        var timeout = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) => { if (predicate() || timeout.Elapsed.TotalSeconds >= 8) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        True(predicate(), failure);
    }
}
