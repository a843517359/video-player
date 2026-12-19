using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;
using LocalPlayer.Subtitles;

internal static partial class Program
{
    private static void RunSubtitleControllerChecks()
    {
        static void Complete(Task work)
        {
            if (!work.IsCompleted) PumpUntil(() => work.IsCompleted, "Subtitle work did not complete.");
            work.GetAwaiter().GetResult();
        }

        Run("Subtitle selection commits only accepted track changes and promotion clears the second bookmark", () =>
        {
            var fixture = new SubtitleFixture();
            var output = fixture.Output;
            var subtitles = fixture.Controller;
            var bookmark = fixture.Bookmark;
            var primary = new SubtitleTrack(1, "中文", "zh", false);
            var second = new SubtitleTrack(2, "English", "en", true, "movie.en.srt");
            int changes = 0;
            subtitles.SelectionChanged += () => changes++;
            subtitles.Select(primary, false);
            subtitles.Select(second, true);
            True(!subtitles.Select(primary, true), "Allowed the primary track to be selected twice.");
            True(bookmark.EmbeddedSubtitleId == 1 && bookmark.SecondarySubtitlePath == second.ExternalPath &&
                changes == 2, "A rejected selection changed saved settings or raised an event.");
            subtitles.Select(second, false);
            True(output.Primary == 2 && output.Secondary == -1 && bookmark.EmbeddedSubtitleId is null &&
                bookmark.SubtitlePath == second.ExternalPath && bookmark.SecondarySubtitlePath is null,
                "Promotion left an inconsistent pair.");
            subtitles.Select(null, false);
            True(bookmark.SubtitlesOff, "Turning off the primary track was not remembered.");
            subtitles.RestoreAuto();
            True(!bookmark.SubtitlesOff && bookmark.SubtitlePath is null, "Automatic selection was not restored.");
        });

        Run("An older manual file probe cannot supersede a direct user selection or a reopened video", () =>
        {
            var fixture = new SubtitleFixture();
            foreach (bool reopen in new[] { false, true })
            {
                var pending = new TaskCompletionSource<SubtitleFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
                fixture.Probe = _ => pending.Task;
                var request = fixture.Controller.LoadManualAsync(fixture.Session, "pending.srt");
                if (reopen) fixture.Session = fixture.Session with { Generation = 2 };
                else fixture.Controller.Select(null, false);
                pending.SetResult(new SubtitleFile("pending.srt", new(9, 1)));
                Complete(request);
                True(request.Result is null && fixture.Output.Tracks.Count == 0 && fixture.Bookmark.SubtitlesOff,
                    "A stale file probe altered playback or the bookmark.");
            }
        });

        Run("A slow remembered subtitle releases startup and can still replace the fallback exactly once", () =>
        {
            var fixture = new SubtitleFixture();
            fixture.Bookmark.SubtitlePath = "preferred.srt";
            fixture.Latest = fixture.Scan(1);
            var pending = new TaskCompletionSource<SubtitleFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Probe = _ => pending.Task;
            var startup = fixture.Controller.StartAsync(fixture.Session);
            PumpUntil(() => fixture.Output.Releases == 1, "A slow lookup indefinitely blocked playback.");
            True(fixture.Output.Primary == 1 && !startup.IsCompleted, "The ready sidecar was not selected first.");
            pending.SetResult(new SubtitleFile("preferred.srt", new(5, 2)));
            Complete(startup);
            True(fixture.Output.Primary == 2 && fixture.Output.Releases == 1,
                "Late preferred track was lost or playback was resumed twice.");
        });

        Run("Subtitle scans discard superseded results and only reload changed sidecars", () =>
        {
            var fixture = new SubtitleFixture();
            var subtitles = fixture.Controller;
            var pending = new TaskCompletionSource<SubtitleFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Probe = _ => pending.Task;
            fixture.Bookmark.SubtitlePath = "old.srt";
            var first = subtitles.ApplyScanAsync(fixture.Session, fixture.Latest = fixture.Scan(1));
            fixture.Bookmark.SubtitlePath = null;
            Complete(subtitles.ApplyScanAsync(fixture.Session, fixture.Latest = fixture.Scan(1)));
            pending.SetResult(new SubtitleFile("old.srt", new(5, 2)));
            Complete(first);
            True(fixture.Output.Tracks.Count == 1 && fixture.Output.Reloads.Count == 0 &&
                fixture.Output.Releases == 1, "Old scan won or an unchanged sidecar was reloaded.");
            Complete(subtitles.ApplyScanAsync(fixture.Session, fixture.Latest = fixture.Scan(2)));
            True(fixture.Output.Reloads is [1] && fixture.Output.Tracks.Count == 1,
                "A changed sidecar was not reloaded in place.");
        });

        Run("Subtitle settings keep independent delays, preview rollback and external-only encoding changes", () =>
        {
            var fixture = new SubtitleFixture();
            var subtitles = fixture.Controller;
            var output = fixture.Output;
            var bookmark = fixture.Bookmark;
            var preview = new SubtitleStyleSettings { FontSize = 300 };
            subtitles.PreviewStyle(true, preview);
            True(output.SecondaryStyle?.FontSize == 144 && fixture.Preferences.SecondarySubtitleStyle is null,
                "Preview escaped normalization or modified saved settings.");
            subtitles.PreviewStyle(true, null);
            True(output.SecondaryStyle is null, "Cancelled preview did not return to native rendering.");
            subtitles.SaveStyle(false, preview, false);
            subtitles.ApplyStyle(false);
            Equal(144d, output.PrimaryStyle!.FontSize, "Saved style was not applied.");
            subtitles.SetDelay(false, -0.18, bookmark);
            subtitles.SetDelay(true, 999, bookmark);
            True(bookmark.SubtitleDelay == -.2 && output.PrimaryDelay == -.2 &&
                bookmark.SecondarySubtitleDelay == 600 && output.SecondaryDelay == 600,
                "Delays were not normalized consistently.");
            var snapshot = new PlayerSnapshot(false, 0, 10, 75, 1, "no",
                [new(1, "embedded", "", false), new(2, "external", "", true, "movie.srt")], 1);
            var discovery = new SubtitleDiscoverySettings { TextEncoding = "gb18030" };
            subtitles.SetDiscovery(discovery, snapshot);
            subtitles.SetDiscovery(discovery, snapshot);
            True(output.Encoding == "gb18030" && output.Reloads is [2], "Encoding change reloaded unrelated tracks.");
        });
    }

    private sealed class SubtitleFixture
    {
        internal readonly SubtitleOutput Output = new();
        internal readonly PlaybackBookmark Bookmark = new();
        internal readonly PlayerPreferences Preferences = new();
        internal readonly SubtitleController Controller;
        internal PlaybackSession Session = new(1, 42, "movie.mkv");
        internal SubtitleScan? Latest;
        internal Func<string, Task<SubtitleFile?>> Probe = _ => Task.FromResult<SubtitleFile?>(null);

        internal SubtitleFixture() => Controller = new(Output, Preferences, () => Bookmark,
            session => session == Session, () => Latest, message => throw new InvalidOperationException(message),
            path => Probe(path));

        internal SubtitleScan Scan(long stamp) => new(Session.Path,
            [new(new SubtitleCandidate("movie.srt", "movie", "zh", 0), new SubtitleFileStamp(10, stamp))]);
    }

    private sealed class SubtitleOutput : ISubtitlePlayback
    {
        internal long Primary = -1, Secondary = -1;
        internal int Releases;
        internal string? Encoding;
        internal SubtitleStyleSettings? PrimaryStyle, SecondaryStyle;
        internal double PrimaryDelay, SecondaryDelay;
        internal readonly List<long> Reloads = [];
        internal readonly List<SubtitleTrack> Tracks = [];
        public bool IsInitialized => true;
        public IReadOnlyList<SubtitleTrack> GetSubtitleTracks() => Tracks.ToArray();
        public void AddSubtitleTrack(string path) => Tracks.Add(new(Tracks.Count + 1, path, "", true, path));
        public void ReloadSubtitle(long id) => Reloads.Add(id);
        public void RemoveSubtitle(long id) => Tracks.RemoveAll(track => track.Id == id);
        public void FinishSubtitleStartup(PlaybackSession session) => Releases++;
        public void SetSubtitleEncoding(string codepage) => Encoding = codepage;
        public void SelectSubtitlePair(long primary, long secondary) => (Primary, Secondary) = (primary, secondary);
        public bool ChangeSubtitleTrack(long id, bool secondary, out bool promoted)
        {
            promoted = !secondary && id > 0 && id == Secondary;
            if (secondary && id > 0 && id == Primary) return false;
            if (secondary) Secondary = id;
            else Primary = id;
            if (promoted) Secondary = -1;
            return true;
        }
        public void SetDelay(bool secondary, double seconds)
        {
            if (secondary) SecondaryDelay = seconds;
            else PrimaryDelay = seconds;
        }
        public void ApplyStyle(bool secondary, SubtitleStyleSettings? style)
        {
            if (secondary) SecondaryStyle = style;
            else PrimaryStyle = style;
        }
    }
}
