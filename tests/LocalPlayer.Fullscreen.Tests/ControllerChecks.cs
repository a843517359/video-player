using System.IO;
using LocalPlayer;
using LocalPlayer.Controllers;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void SeedPlaying(MainWindow window, string path, PlayerSnapshot? snapshot = null, bool ended = false)
    {
        var current = window.Playback;
        var session = new PlaybackSession((current.Session?.Generation ?? 0) + 1, 11, path);
        current.Begin(session);
        True(current.Loaded(session), "The fixture could not enter playback.");
        if (snapshot is not null) True(current.Apply(snapshot with { Session = session }), "Rejected a valid snapshot.");
        if (ended) True(current.End(session), "Could not finish the fixture session.");
    }

    private static void FlushProgress(MainWindow window)
    {
        Invoke(window, "UpdateProgress");
        var store = Preferences(window);
        var save = store.SaveInBackground();
        PumpUntil(() => save.IsCompleted, "Pending preference save did not finish.");
        True(save.GetAwaiter().GetResult(), "Progress could not be persisted.");
        store.ApplyRemoteHistoryClears();
    }

    private static void ShutdownWindow(MainWindow window)
    {
        var shutdown = window.ShutdownAsync();
        PumpUntil(() => shutdown.IsCompleted, "Asynchronous player shutdown did not finish.");
        shutdown.GetAwaiter().GetResult();
    }

    private static void RunControllerChecks()
    {
        Run("Playback state rejects duplicate, out-of-order and late events including reopening the same file", () =>
        {
            var state = new PlaybackController();
            var first = new PlaybackSession(1, 10, "movie.mp4");
            var second = new PlaybackSession(2, 11, first.Path);
            var snapshot = new PlayerSnapshot(false, 2, 90, 50, 1, "no", [], -1) { Session = first };
            Equal(PlaybackPhase.Idle, state.Phase, "Initial state");
            state.Begin(first);
            True(!state.End(first) && !state.Apply(snapshot), "Opening accepted a premature event.");
            True(state.Loaded(first) && !state.Loaded(first), "Duplicate FileLoaded accepted.");
            True(state.Apply(snapshot with { IsPaused = true }) && state.Phase == PlaybackPhase.Paused, "Pause lost.");
            True(state.Apply(snapshot) && state.Phase == PlaybackPhase.Playing, "Resume lost.");
            True(state.End(first) && !state.End(first) && !state.Apply(snapshot), "Late event reactivated an ended session.");
            state.Begin(second);
            True(!state.Loaded(first) && state.Loaded(second) && !state.Apply(snapshot), "Stale callbacks crossed sessions.");
            state.Stop(false, failed: true);
            True(state.CanRestart && state.Path == first.Path && state.Session is null && state.Phase == PlaybackPhase.Failed,
                "A failed open should be retryable.");
            state.Begin(second);
            state.Stop(false);
            True(!state.Loaded(second) && state.Phase == PlaybackPhase.Stopped, "Late load after stop.");
            state.Stop(true);
            True(state.Path is null && !state.CanRestart, "Closing left stale playback data.");
        });
        Run("Time-only updates preserve subtitle card and decoder description", () =>
        {
            var (window, _) = NewWindow();
            SeedPlaying(window, "movie.mp4");
            var sample = new PlayerSnapshot(false, 2, 120, 70, 1, "no", [], -1) { Session = window.Playback.Session };
            Invoke(window, "UpdateSnapshot", sample);
            var card = Field(window, "_activeSubtitle");
            var tip = Element(window, "DecoderBadge").ToolTip;
            Invoke(window, "UpdateSnapshot", sample with { Position = 3 });
            True(card is not null && ReferenceEquals(card, Field(window, "_activeSubtitle")) &&
                ReferenceEquals(tip, Element(window, "DecoderBadge").ToolTip), "Time update rebuilt unchanged controls.");
            Equal("00:03", ((System.Windows.Controls.TextBlock)Element(window, "PositionText")).Text, "Time did not advance.");
        });
        Run("New media commands supersede delayed work even when probes ignore cancellation", () =>
        {
            var service = new MediaOpenService();
            using var first = service.Begin();
            using var second = service.Begin();
            True(first.IsCancellationRequested && !service.Complete(first) && service.IsPending, "The old request won.");
            True(service.Complete(second) && !service.IsPending && !service.Complete(second), "Double commit.");
            using var closed = service.Begin();
            service.CancelPending();
            True(!service.Complete(closed), "An open survived closing the window.");
        });
        Run("File, subtitle, folder, queue and explicit unknown paths follow consistent open rules", () => WithQueueRegressionState(dir =>
        {
            string Make(string name) { var path = Path.Combine(dir, name); File.WriteAllText(path, ""); return path; }
            var video = Make("video.mkv");
            var sub = Make("video.zh.srt");
            var other = Make("unknown.extension");
            MediaOpenKind Resolve(string path, bool item = false, bool allow = false) =>
                MediaOpenService.Resolve([path], item, allow, default).Kind;
            Equal(MediaOpenKind.Single, Resolve(video), "Video was not recognized.");
            Equal(MediaOpenKind.QueueItem, Resolve(video, item: true), "An existing queue would be replaced.");
            Equal(MediaOpenKind.Selection, Resolve(dir), "Folder opening failed.");
            Equal(MediaOpenKind.Subtitle, Resolve(sub), "Subtitle drop replaced the video.");
            Equal(MediaOpenKind.Unavailable, Resolve(other), "Unknown dropped files should be ignored.");
            Equal(MediaOpenKind.Single, Resolve(other, allow: true), "Explicit All Files selection was ignored.");
            Equal(MediaOpenKind.Unavailable, Resolve(video + ".missing", item: true), "Missing file accepted.");
            var prefs = new PlayerPreferences { ResumePlayback = false };
            prefs.Bookmarks[video] = new PlaybackBookmark { Position = 42 };
            Equal(0d, MediaOpenService.StartPosition(prefs, video, true, false), "Resume setting ignored.");
            Equal(42d, MediaOpenService.StartPosition(prefs, video, true, true), "Explicit resume ignored.");
        }));
        Run("Session log rotates and flushes categorized messages", () => WithQueueRegressionState(dir =>
        {
            var file = Path.Combine(dir, "session.log");
            File.WriteAllBytes(file, new byte[SessionLog.MaxBytes]);
            var log = new SessionLog(dir);
            log.Write(LogLevel.Warning, "Preview", "test warning");
            log.FlushAsync().GetAwaiter().GetResult();
            True(File.Exists(file + ".1") && File.ReadAllText(file).Contains("[Warning] [Preview] test warning"),
                "The new log or previous segment was lost.");
        }));
    }
}
