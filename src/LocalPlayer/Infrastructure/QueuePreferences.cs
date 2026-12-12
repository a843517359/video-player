using System.Text.Json.Serialization;

namespace LocalPlayer.Infrastructure;

public sealed partial class PlayerPreferences
{
    public List<string> QueuePaths { get; set; } = [];
    public bool RestoreQueueOnStartup { get; set; } = true;
    public List<RecentPlaybackEntry> RecentFiles { get; set; } = [];
    public bool HistoryMigrated { get; set; }
    public DateTime HistoryClearedUtc { get; set; }

    public void ClearHistory(string? path)
    {
        DateTime now = DateTime.UtcNow;
        if (path is null)
        {
            HistoryClearedUtc = now;
            RecentFiles.Clear();
            foreach (var bookmark in Bookmarks.Values) bookmark.Position = 0;
        }
        else
        {
            RecentFiles.RemoveAll(entry => string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
            if (!Bookmarks.TryGetValue(path, out var bookmark)) Bookmarks[path] = bookmark = new();
            bookmark.Position = 0;
            bookmark.HistoryClearedUtc = now;
        }
        HistoryMigrated = true;
    }

    public bool CanRecordProgress(string path)
    {
        var bookmark = Bookmarks.GetValueOrDefault(path);
        var cleared = bookmark?.HistoryClearedUtc ?? default;
        if (HistoryClearedUtc > cleared) cleared = HistoryClearedUtc;
        return cleared == default || bookmark?.SessionStartedUtc > cleared;
    }

    public void NormalizeQueuePreferences()
    {
        QueuePaths = (QueuePaths ?? []).Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(10000).ToList();
        RecentFiles = (RecentFiles ?? []).Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Path))
            .Select(item => item with
            {
                Position = double.IsFinite(item.Position) ? Math.Max(0, item.Position) : 0,
                Duration = double.IsFinite(item.Duration) ? Math.Max(0, item.Duration) : 0
            }).OrderByDescending(item => item.LastPlayedUtc).DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Take(300).ToList();
    }
}

public sealed record RecentPlaybackEntry(string Path, double Position, double Duration, DateTime LastPlayedUtc)
{
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    [JsonIgnore] public bool Exists => System.IO.File.Exists(Path);
    [JsonIgnore] public string Details => Exists
        ? $"{LastPlayedUtc.ToLocalTime():MM-dd HH:mm} · {(Position > 0 ? "继续 " + DisplayTime(Position) : "从头播放")}{(Duration > 0 ? " / " + DisplayTime(Duration) : "") }"
        : $"{LastPlayedUtc.ToLocalTime():MM-dd HH:mm} · 文件已移动或不存在";

    private static string DisplayTime(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Clamp(double.IsFinite(seconds) ? seconds : 0, 0, 315360000));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";
    }
}
