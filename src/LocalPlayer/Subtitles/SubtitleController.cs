using System.IO;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

namespace LocalPlayer.Subtitles;

internal readonly record struct SubtitleFile(string Path, SubtitleFileStamp Stamp);
internal enum SubtitleLoad { Added, Reloaded, Unchanged }
internal sealed record SubtitleLoadSummary(SubtitleCandidate[] Candidates, int Added, int Refreshed,
    int Pending, IReadOnlyList<string> Failed);

/// <summary>Tracks successfully loaded external files for one playback session.</summary>
internal sealed class SubtitleController
{
    private readonly Dictionary<string, SubtitleFileStamp> loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> automatic = new(StringComparer.OrdinalIgnoreCase);

    internal void Reset()
    {
        loaded.Clear();
        automatic.Clear();
    }

    // Manual input and saved paths can point at unavailable network drives.
    // Resolve companions and sample file stamps before returning to the UI.
    internal static Task<SubtitleFile?> ProbeAsync(string path) => Task.Run(() =>
        SubtitleMatcher.ResolveLoadPath(path) is { } resolved &&
        SubtitleDirectoryWatcher.ReadStamp(resolved) is { } stamp
            ? new SubtitleFile(resolved, stamp) : (SubtitleFile?)null);

    internal static SubtitleTrack? External(IReadOnlyList<SubtitleTrack> tracks, string path) =>
        tracks.FirstOrDefault(track => track.IsExternal &&
            path.Equals(track.ExternalPath, StringComparison.OrdinalIgnoreCase));

    // This runs on the playback dispatcher. Only filesystem probes leave it.
    // A scan can be superseded while awaiting a manual track, even on the same video.
    internal async Task<SubtitleLoadSummary?> ApplyScanAsync(MpvPlayer player, SubtitleScan scan,
        Func<PlaybackBookmark> getBookmark, Func<bool> current, Action<string> log)
    {
        var candidates = scan.Entries.Select(entry => entry.Candidate).ToArray();
        var paths = candidates.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bookmark = getBookmark();
        var extra = new[] { bookmark.SubtitlePath, bookmark.SecondarySubtitlePath }
            .OfType<string>().Where(path => !paths.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(ProbeAsync).ToArray();
        int added = 0, refreshed = 0;
        var failed = new List<string>();
        var tracks = player.GetSubtitleTracks();
        void TryLoad(SubtitleFile file, bool auto)
        {
            try
            {
                switch (Load(player, file, External(tracks, file.Path), auto))
                {
                    case SubtitleLoad.Added: added++; break;
                    case SubtitleLoad.Reloaded: refreshed++; break;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
            {
                failed.Add(Path.GetFileName(file.Path));
                log($"字幕未加载 {file.Path} · {ex.Message}");
            }
        }

        RemoveMissing(player, tracks, paths, log);
        foreach (var entry in scan.Entries)
            if (entry.ReadyStamp is { } stamp) TryLoad(new(entry.Candidate.Path, stamp), true);

        if (extra.Length > 0)
        {
            var files = await Task.WhenAll(extra);
            if (!current()) return null;
            bookmark = getBookmark();
            tracks = player.GetSubtitleTracks();
            foreach (var file in files.OfType<SubtitleFile>())
                if (file.Path.Equals(bookmark.SubtitlePath, StringComparison.OrdinalIgnoreCase) ||
                    file.Path.Equals(bookmark.SecondarySubtitlePath, StringComparison.OrdinalIgnoreCase))
                    TryLoad(file, false);
        }
        return new(candidates, added, refreshed, scan.Entries.Count(entry => entry.ReadyStamp is null), failed);
    }

    private void RemoveMissing(MpvPlayer player, IReadOnlyList<SubtitleTrack> tracks,
        HashSet<string> candidates, Action<string> log)
    {
        foreach (var path in automatic.Where(path => !candidates.Contains(path)).ToArray())
        {
            try
            {
                if (External(tracks, path) is { } track) player.RemoveSubtitle(track.Id);
                automatic.Remove(path);
                loaded.Remove(path);
            }
            catch (InvalidOperationException ex) { log(ex.Message); }
        }
    }

    internal SubtitleLoad Load(MpvPlayer player, SubtitleFile file, SubtitleTrack? track, bool auto)
    {
        var (path, stamp) = file;
        var result = SubtitleLoad.Unchanged;
        if (track is null)
        {
            player.AddExistingSubtitle(path, select: false);
            result = SubtitleLoad.Added;
        }
        else if (!loaded.TryGetValue(path, out var previous) || previous != stamp)
        {
            try { player.ReloadSubtitle(track.Id); }
            catch (InvalidOperationException)
            {
                // Do not keep displaying old text after a corrupt replacement.
                loaded.Remove(path);
                player.RemoveSubtitle(track.Id);
                throw;
            }
            result = SubtitleLoad.Reloaded;
        }
        // Never mark a failed add or reload as successfully applied.
        loaded[path] = stamp;
        if (auto) automatic.Add(path);
        return result;
    }
}
