using System.IO;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

namespace LocalPlayer.Subtitles;

internal readonly record struct SubtitleFile(string Path, SubtitleFileStamp Stamp);
internal enum SubtitleLoad { Added, Reloaded, Unchanged }
internal sealed record SubtitleLoadSummary(SubtitleCandidate[] Candidates, int Added, int Refreshed,
    int Pending, IReadOnlyList<string> Failed);

/// <summary>Coordinates both tracks on the playback dispatcher. Only disk probes run on workers.</summary>
internal sealed class SubtitleController(
    ISubtitlePlayback player, PlayerPreferences preferences, Func<PlaybackBookmark> getBookmark,
    Func<PlaybackSession, bool> isActive, Func<SubtitleScan?> latestScan, Action<string> log,
    Func<string, Task<SubtitleFile?>>? probe = null)
{
    private readonly Func<string, Task<SubtitleFile?>> probeFile = probe ?? ProbeAsync;
    private readonly Dictionary<string, SubtitleFileStamp> loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> automatic = new(StringComparer.OrdinalIgnoreCase);
    private SubtitleScan? appliedScan;
    private bool startupFinished;
    private bool rescanRequested;
    private long manualRequest;
    private SubtitleStyleSettings? previewPrimary;
    private SubtitleStyleSettings? previewSecondary;

    internal event Action? SelectionChanged;
    internal event Action<SubtitleLoadSummary, SubtitleSelection, bool>? ScanCompleted;

    internal void Reset()
    {
        loaded.Clear();
        automatic.Clear();
        manualRequest++;
        appliedScan = null;
        rescanRequested = startupFinished = false;
    }

    internal void Rescan(SubtitleDirectoryWatcher watcher, string path)
    {
        watcher.Watch(path, preferences.SubtitleDiscovery, immediate: true);
        rescanRequested = true;
    }

    // Ready sidecars are installed before playback. A remembered path on a slow
    // share may finish later, but it must never hold the first frame indefinitely.
    internal Task StartAsync(PlaybackSession session)
    {
        if (!isActive(session)) return Task.CompletedTask;
        var initial = latestScan() is { } scan ? ApplyScanAsync(session, scan) : Task.CompletedTask;
        return startupFinished ? initial : Task.WhenAll(initial, ReleaseAfterDeadlineAsync(session));
    }

    private async Task ReleaseAfterDeadlineAsync(PlaybackSession session)
    {
        await Task.Delay(200);
        if (startupFinished || !isActive(session)) return;
        var delayed = latestScan() is { } scan ? ApplyScanAsync(session, scan) : Task.CompletedTask;
        if (!startupFinished)
        {
            try { SelectAvailable(appliedScan?.Entries.Select(entry => entry.Candidate).ToArray() ?? []); }
            finally { FinishStartup(session); }
        }
        await delayed;
    }

    private void FinishStartup(PlaybackSession session)
    {
        if (startupFinished) return;
        startupFinished = true;
        player.FinishSubtitleStartup(session);
    }

    internal async Task ApplyScanAsync(PlaybackSession session, SubtitleScan scan)
    {
        bool Current() => isActive(session) && ReferenceEquals(scan, latestScan());
        if (ReferenceEquals(scan, appliedScan) || !Current() ||
            !session.Path.Equals(scan.VideoPath, StringComparison.OrdinalIgnoreCase)) return;
        appliedScan = scan;
        try
        {
            var result = await LoadFilesAsync(scan, Current);
            if (result is null || !Current()) return;
            var selection = SelectAvailable(result.Candidates);
            ScanCompleted?.Invoke(result, selection, rescanRequested);
        }
        finally
        {
            if (Current())
            {
                rescanRequested = false;
                FinishStartup(session);
            }
        }
    }

    private SubtitleSelection SelectAvailable(IReadOnlyList<SubtitleCandidate> candidates)
    {
        var bookmark = getBookmark();
        var choice = SubtitleTrackPolicy.Choose(player.GetSubtitleTracks(), candidates, preferences.SubtitleDiscovery,
            bookmark.SubtitlesOff, bookmark.SubtitlePath, bookmark.EmbeddedSubtitleId,
            bookmark.SecondarySubtitlePath, bookmark.SecondaryEmbeddedSubtitleId);
        player.SelectSubtitlePair(choice.Primary, choice.Secondary);
        SelectionChanged?.Invoke();
        return choice;
    }

    internal async Task<SubtitleTrack?> LoadManualAsync(PlaybackSession session, string path)
    {
        if (!isActive(session)) return null;
        var request = ++manualRequest;
        var file = await probeFile(path);
        if (!isActive(session) || request != manualRequest) return null;
        if (file is not { } ready)
            throw new IOException("字幕不可读或尚未写入完成。VobSub 需要同名 IDX 和 SUB 文件。");
        Load(ready, External(player.GetSubtitleTracks(), ready.Path), auto: false);
        var selected = External(player.GetSubtitleTracks(), ready.Path)
            ?? throw new IOException("播放器无法读取该字幕轨道。");
        return Select(selected, secondary: false) ? selected : null;
    }

    internal bool Select(SubtitleTrack? track, bool secondary)
    {
        if (!secondary) manualRequest++;
        if (!player.ChangeSubtitleTrack(track?.Id ?? -1, secondary, out var promoted)) return false;
        var bookmark = getBookmark();
        var path = track?.IsExternal == true ? track.ExternalPath : null;
        var embedded = track?.IsExternal == false ? track.Id : (long?)null;
        if (secondary || promoted)
        {
            bookmark.SecondarySubtitlePath = secondary ? path : null;
            bookmark.SecondaryEmbeddedSubtitleId = secondary ? embedded : null;
        }
        if (!secondary)
        {
            bookmark.SubtitlesOff = track is null;
            bookmark.SubtitlePath = path;
            bookmark.EmbeddedSubtitleId = embedded;
        }
        SelectionChanged?.Invoke();
        return true;
    }

    internal void RestoreAuto()
    {
        manualRequest++;
        var bookmark = getBookmark();
        bookmark.SubtitlesOff = false;
        bookmark.SubtitlePath = null;
        bookmark.EmbeddedSubtitleId = null;
    }

    internal void SetDiscovery(SubtitleDiscoverySettings settings, PlayerSnapshot? snapshot)
    {
        settings = settings.Normalize();
        var changeEncoding = player.IsInitialized && settings.TextEncoding != preferences.SubtitleDiscovery.TextEncoding;
        if (changeEncoding) player.SetSubtitleEncoding(settings.TextEncoding);
        preferences.SubtitleDiscovery = settings;
        if (!changeEncoding || snapshot is null) return;
        foreach (var track in snapshot.SubtitleTracks.Where(track => track.IsExternal))
        {
            try { player.ReloadSubtitle(track.Id); }
            catch (InvalidOperationException ex)
            {
                loaded.Remove(track.ExternalPath);
                log($"字幕编码切换失败 {track.ExternalPath} · {ex.Message}");
            }
        }
    }

    internal double SetDelay(bool secondary, double seconds, PlaybackBookmark? bookmark)
    {
        var value = double.IsFinite(seconds) ? Math.Clamp(Math.Round(seconds, 1), -600, 600) : 0;
        if (player.IsInitialized) player.SetDelay(secondary, value);
        if (bookmark is not null)
        {
            if (secondary) bookmark.SecondarySubtitleDelay = value;
            else bookmark.SubtitleDelay = value;
        }
        return value;
    }

    internal void ApplyStyle(bool secondary) => player.ApplyStyle(secondary, secondary
        ? previewSecondary ?? preferences.SecondarySubtitleStyle
        : previewPrimary ?? preferences.SubtitleStyle);

    internal void PreviewStyle(bool secondary, SubtitleStyleSettings? style)
    {
        if (secondary) previewSecondary = style?.Normalize();
        else previewPrimary = style?.Normalize();
        ApplyStyle(secondary);
    }

    internal void SaveStyle(bool secondary, SubtitleStyleSettings style, bool restoreNative)
    {
        if (secondary) preferences.SecondarySubtitleStyle = restoreNative ? null : style.Normalize();
        else preferences.SubtitleStyle = style.Normalize();
    }

    // Manual input and saved paths can point at unavailable network drives.
    // Resolve companions and sample file stamps before returning to the UI.
    private static Task<SubtitleFile?> ProbeAsync(string path) => Task.Run(() =>
        SubtitleMatcher.ResolveLoadPath(path) is { } resolved &&
        SubtitleDirectoryWatcher.ReadStamp(resolved) is { } stamp
            ? new SubtitleFile(resolved, stamp) : (SubtitleFile?)null);

    private static SubtitleTrack? External(IReadOnlyList<SubtitleTrack> tracks, string path) =>
        tracks.FirstOrDefault(track => track.IsExternal &&
            path.Equals(track.ExternalPath, StringComparison.OrdinalIgnoreCase));

    // This runs on the playback dispatcher. Only filesystem probes leave it.
    // A scan can be superseded while awaiting a manual track, even on the same video.
    private async Task<SubtitleLoadSummary?> LoadFilesAsync(SubtitleScan scan, Func<bool> current)
    {
        var candidates = scan.Entries.Select(entry => entry.Candidate).ToArray();
        var paths = candidates.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bookmark = getBookmark();
        var extra = new[] { bookmark.SubtitlePath, bookmark.SecondarySubtitlePath }
            .OfType<string>().Where(path => !paths.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(probeFile).ToArray();
        int added = 0, refreshed = 0;
        var failed = new List<string>();
        var tracks = player.GetSubtitleTracks();
        void TryLoad(SubtitleFile file, bool auto)
        {
            try
            {
                switch (Load(file, External(tracks, file.Path), auto))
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

        RemoveMissing(tracks, paths);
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

    private void RemoveMissing(IReadOnlyList<SubtitleTrack> tracks, HashSet<string> candidates)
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

    private SubtitleLoad Load(SubtitleFile file, SubtitleTrack? track, bool auto)
    {
        var (path, stamp) = file;
        var result = SubtitleLoad.Unchanged;
        if (track is null)
        {
            player.AddSubtitleTrack(path);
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
