using System.ComponentModel;
using System.IO;
using System.Windows.Interop;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void VerifyLaunchReplacement() => WithQueueRegressionState(folder =>
    {
        var root = RepositoryRoot();
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH",
            Path.Combine(root, "runtimes", "win-x64", "native", "libmpv-2.dll"));
        var sample = Path.Combine(root, "artifacts", "smoke", "同名字幕演示.avi");
        string CreateEpisode(string series)
        {
            var directory = Directory.CreateDirectory(Path.Combine(folder, series)).FullName;
            var video = Path.Combine(directory, "第1集.avi");
            File.Copy(sample, video);
            File.Copy(sample, Path.Combine(directory, "第2集.avi"));
            File.WriteAllText(Path.ChangeExtension(video, ".srt"), $"1\n00:00:00,000 --> 00:00:09,500\n{series}\n");
            return video;
        }

        // Identical file names in different folders must not share tracks or queue entries.
        var first = CreateEpisode("第一部");
        var second = CreateEpisode("第二部 (A & B)");
        using var host = new HwndSource(new HwndSourceParameters("Isolated launch replacement")
        {
            Width = 320, Height = 180, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, _) = NewWindow();
        string idleTitle = window.Title;
        var player = (MpvPlayer)Field(window, "_player")!;
        PlayerSnapshot? State() => window.Playback.Snapshot;
        void Open(string video)
        {
            Invoke(window, "OpenLaunchPaths", (object)new[] { video });
            PumpUntil(() => window.Title == $"{Path.GetFileName(video)} — {idleTitle}", "Opening a file lost the player version.");
            var subtitle = Path.ChangeExtension(video, ".srt");
            var next = Path.Combine(Path.GetDirectoryName(video)!, "第2集.avi");
            PumpUntil(() => State() is { Session: { } session, IsPaused: false, Position: > 0 } state &&
                session.Path == video && session == player.CurrentSession &&
                state.SubtitleTracks.Any(t => t.Id == state.SelectedSubtitleId && t.ExternalPath == subtitle),
                $"The existing player did not start {video} with its own subtitle.");
            PumpUntil(() => QueueRows(window).Count == 2 &&
                QueueRows(window).Any(row => row.Path == video && row.IsPlaying) &&
                QueueRows(window).Any(row => row.Path == next && !row.IsPlaying),
                $"The queue did not switch to the folder containing {video}.");
        }

        try
        {
            player.Initialize(host.Handle);
            Open(first);
            var previous = player.CurrentSession!;
            player.SetPause(true);
            PumpUntil(() => State()?.IsPaused == true, "The first video did not pause.");
            player.Seek(2);
            PumpUntil(() => State() is { IsPaused: true, Position: > 1.89 and < 2.11 }, "The first video did not seek.");
            var position = State()!.Position;

            Open(second);
            True(player.CurrentSession!.Generation != previous.Generation &&
                State()!.SubtitleTracks.All(t => t.ExternalPath != Path.ChangeExtension(first, ".srt")),
                "The previous playback session or subtitle survived replacement.");
            PumpUntil(() => new PreferencesStore().Value.Bookmarks.TryGetValue(first, out var saved) &&
                Math.Abs(saved.Position - position) < .01, "The first video's progress was not saved on replacement.");
            Invoke(window, "StopPlayback", true);
            Equal(idleTitle, window.Title, "Closing a file lost the player version.");
        }
        finally { ShutdownWindow(window); }
    });
}
