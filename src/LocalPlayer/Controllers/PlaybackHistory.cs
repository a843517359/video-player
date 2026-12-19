using LocalPlayer.Infrastructure;

namespace LocalPlayer.Controllers;

/// <summary>Keeps the bookmark and the history row on a single resume rule and activity clock.</summary>
internal sealed class PlaybackHistory(PlayerPreferences preferences, PlaybackController playback)
{
    private string? _lastPath;
    private double _lastPosition;
    private bool _lastEnded;
    private DateTime _lastActivity;
    private bool _suppressCurrent;

    public void Migrate()
    {
        if (preferences.HistoryMigrated) return;
        preferences.RecentFiles = preferences.Bookmarks
            .Select(item => new RecentPlaybackEntry(item.Key, item.Value.Position, 0, item.Value.LastPlayedUtc))
            .Concat(preferences.RecentFiles).OrderByDescending(item => item.LastPlayedUtc)
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Take(PlayerPreferences.MaxRecentFiles).ToList();
        preferences.HistoryMigrated = true;
    }

    public PlaybackBookmark Bookmark(string path)
    {
        if (!preferences.Bookmarks.TryGetValue(path, out var bookmark))
            preferences.Bookmarks[path] = bookmark = new PlaybackBookmark();
        return bookmark;
    }

    public void Clear(string? path)
    {
        preferences.ClearHistory(path);
        if (path is null || Matches(path, playback.Path)) _suppressCurrent = true;
    }

    public void Started()
    {
        if (playback.Path is not { } path) return;
        _suppressCurrent = false;
        Bookmark(path).SessionStartedUtc = DateTime.UtcNow;
        Record(newSession: true);
    }

    public void Record(bool newSession = false)
    {
        if (!playback.IsLoaded || playback.Path is not { } path || _suppressCurrent ||
            !preferences.CanRecordProgress(path)) return;
        var bookmark = Bookmark(path);
        var sample = playback.Snapshot;
        var ended = playback.Phase == PlaybackPhase.Ended;
        var raw = sample?.Position ?? bookmark.Position;
        raw = double.IsFinite(raw) ? Math.Max(0, raw) : 0;
        var duration = sample?.Duration ?? 0;
        duration = double.IsFinite(duration) ? Math.Max(0, duration) : 0;
        var position = PlaybackProgress.NormalizeResumePosition(raw, duration, ended);
        var recent = preferences.RecentFiles;
        var same = Matches(path, _lastPath);
        var old = recent.FirstOrDefault(item => Matches(item.Path, path));
        if (newSession || !same || raw != _lastPosition || ended != _lastEnded)
        {
            // A paused timer tick must not make an idle video the most recent item.
            _lastActivity = !newSession && !same && old?.Position == position ? old.LastPlayedUtc
                : !newSession && !same && bookmark.Position == position ? bookmark.LastPlayedUtc
                : DateTime.UtcNow;
            _lastPath = path;
            _lastPosition = raw;
            _lastEnded = ended;
        }
        if (sample is not null || ended)
        {
            bookmark.Position = position;
            bookmark.LastPlayedUtc = _lastActivity;
        }
        var row = new RecentPlaybackEntry(path, position, duration, _lastActivity);
        if (old == row) return;
        if (old is not null) recent.Remove(old);
        var index = recent.FindIndex(item => item.LastPlayedUtc <= row.LastPlayedUtc);
        recent.Insert(index < 0 ? recent.Count : index, row);
        if (recent.Count > PlayerPreferences.MaxRecentFiles)
            recent.RemoveRange(PlayerPreferences.MaxRecentFiles, recent.Count - PlayerPreferences.MaxRecentFiles);
    }

    private static bool Matches(string path, string? other) =>
        string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
}
