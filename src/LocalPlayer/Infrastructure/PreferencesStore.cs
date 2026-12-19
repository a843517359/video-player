using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using LocalPlayer.Subtitles;
using LocalPlayer.Playback;

namespace LocalPlayer.Infrastructure;

public sealed partial class PlayerPreferences
{
    public double Volume { get; set; } = 75;
    public bool AutoNext { get; set; } = true;
    public string PreferredLanguage { get; set; } = "zh-Hans";
    private SubtitleDiscoverySettings? _subtitleDiscovery;
    public SubtitleDiscoverySettings SubtitleDiscovery
    {
        get => _subtitleDiscovery ?? SubtitleDiscoverySettings.FromPreferredLanguage(PreferredLanguage);
        set => _subtitleDiscovery = value;
    }
    public SubtitleStyleSettings SubtitleStyle { get; set; } = new();
    public SubtitleStyleSettings? SecondarySubtitleStyle { get; set; }
    public FullscreenOverlayPlacement FullscreenOverlayPlacement { get; set; } = new();
    public VideoPlaybackSettings VideoSettings { get; set; } = new();
    public Dictionary<string, PlaybackBookmark> Bookmarks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // The UI owns Value. Share immutable settings but detach every mutable
    // collection/record before a worker validates, serializes and writes it.
    internal PlayerPreferences Snapshot()
    {
        var copy = (PlayerPreferences)MemberwiseClone();
        copy.Window = Window?.Copy() ?? new();
        copy.QueuePaths = [.. QueuePaths ?? []];
        copy.RecentFiles = [.. RecentFiles ?? []];
        copy.Shortcuts = new(Shortcuts ?? [], StringComparer.Ordinal);
        copy.SubtitleDiscovery = SubtitleDiscovery.Normalize();
        copy.Bookmarks = new(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Bookmarks ?? [])
            if (pair.Value is not null) copy.Bookmarks[pair.Key] = pair.Value.Copy();
        return copy;
    }
}

public sealed class PlaybackBookmark
{
    public double Position { get; set; }
    public string? SubtitlePath { get; set; }
    public long? EmbeddedSubtitleId { get; set; }
    public bool SubtitlesOff { get; set; }
    public double SubtitleDelay { get; set; }
    public string? SecondarySubtitlePath { get; set; }
    public long? SecondaryEmbeddedSubtitleId { get; set; }
    public double SecondarySubtitleDelay { get; set; }
    public DateTime LastPlayedUtc { get; set; } = DateTime.UtcNow;
    public DateTime SessionStartedUtc { get; set; }
    public DateTime HistoryClearedUtc { get; set; }
    internal PlaybackBookmark Copy() => (PlaybackBookmark)MemberwiseClone();
}

public sealed class PreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly string _mutexName;
    private readonly object _gate = new();
    private readonly object _pendingGate = new();
    private PlayerPreferences? _pending;
    private TaskCompletionSource<bool>? _pendingResult;
    private bool _draining;
    private PlayerPreferences? _observedHistoryClear;
    private JsonObject _baseline = new();
    private bool _hasDocument;
    private bool _needsRepair;
    private DateTime _lastWriteUtc = DateTime.UtcNow;
    public PlayerPreferences Value { get; private set; } = new();
    public string DataDirectory { get; }

    internal static string ResolveDataDirectory() => Path.GetFullPath(Environment.GetEnvironmentVariable("LOCALPLAYER_DATA_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPlayer"));

    public PreferencesStore()
    {
        DataDirectory = ResolveDataDirectory();
        _path = Path.Combine(DataDirectory, "preferences.json");
        _mutexName = "Local\\LocalPlayer.Preferences." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        try
        {
            JsonObject? raw = ReadDocument();
            _hasDocument = raw is not null;
            bool damaged = false;
            Value = raw is null ? PreferencesValidation.Normalize(new()) : PreferencesValidation.Read(raw, JsonOptions, out damaged);
            _baseline = Capture(Value);
            _needsRepair = damaged || raw is null || !JsonNode.DeepEquals(raw, NormalizeDocument(raw, Value));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Value = PreferencesValidation.Normalize(new());
            _baseline = Capture(Value);
            _needsRepair = true;
        }
    }

    public bool Save()
    {
        // Explicit saves (including shutdown) supersede any queued snapshot
        // and wait for an in-flight write without needing the UI dispatcher.
        lock (_gate)
        {
            TaskCompletionSource<bool>? pending;
            lock (_pendingGate)
            {
                pending = _pendingResult;
                _pending = null;
                _pendingResult = null;
            }
            bool saved = SaveCore(Value);
            ApplyRemoteHistoryClears();
            pending?.TrySetResult(saved);
            return saved;
        }
    }

    // Only reset notices cross back to the UI. Pulling a different window's
    // ordinary edits into our live values would make unchanged UI controls
    // overwrite them on the next timer tick.
    internal void ApplyRemoteHistoryClears()
    {
        var observed = Interlocked.Exchange(ref _observedHistoryClear, null);
        if (observed is null) return;
        if (observed.HistoryClearedUtc > Value.HistoryClearedUtc)
            Value.HistoryClearedUtc = observed.HistoryClearedUtc;
        foreach (var (path, bookmark) in Value.Bookmarks)
        {
            DateTime cleared = observed.Bookmarks.GetValueOrDefault(path)?.HistoryClearedUtc ?? default;
            if (cleared > bookmark.HistoryClearedUtc) bookmark.HistoryClearedUtc = cleared;
            if (!Value.CanRecordProgress(path)) bookmark.Position = 0;
        }
        Value.RecentFiles.RemoveAll(item => !Value.CanRecordProgress(item.Path));
    }

    public Task<bool> SaveInBackground()
    {
        var snapshot = Value.Snapshot();
        lock (_pendingGate)
        {
            _pending = snapshot;
            _pendingResult ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_draining)
            {
                _draining = true;
                _ = Task.Run(DrainPending);
            }
            return _pendingResult.Task;
        }
    }

    private void DrainPending()
    {
        while (true)
        {
            lock (_gate)
            {
                PlayerPreferences snapshot;
                TaskCompletionSource<bool> result;
                lock (_pendingGate)
                {
                    if (_pending is null) { _draining = false; return; }
                    snapshot = _pending;
                    result = _pendingResult!;
                    _pending = null;
                    _pendingResult = null;
                }
                result.TrySetResult(SaveCore(snapshot));
            }
        }
    }

    private bool SaveCore(PlayerPreferences preferences)
    {
        string? temporary = null;
        bool acquired = false;
        Mutex? mutex = null;
        try
        {
            PreferencesValidation.Normalize(preferences);
            JsonObject local = Capture(preferences);
            if (_hasDocument && !_needsRepair && (JsonNode.DeepEquals(local, _baseline)
                || DateTime.UtcNow - _lastWriteUtc < TimeSpan.FromSeconds(30) && PreferencesMerge.TimestampOnlyChange(_baseline, local)))
                return true;

            mutex = new Mutex(false, _mutexName);
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return false;
            Directory.CreateDirectory(DataDirectory);
            JsonObject latest;
            PlayerPreferences? disk = null;
            bool damaged = false;
            try
            {
                JsonObject? raw = ReadDocument();
                if (raw is null) latest = (JsonObject)_baseline.DeepClone();
                else
                {
                    disk = PreferencesValidation.Read(raw, JsonOptions, out damaged);
                    latest = NormalizeDocument(raw, disk);
                }
            }
            catch (Exception error) when (error is JsonException or ArgumentException)
            {
                damaged = true;
                latest = (JsonObject)_baseline.DeepClone();
            }
            JsonObject merged = PreferencesMerge.Apply(_baseline, local, latest);
            PlayerPreferences value = PreferencesValidation.Normalize(merged.Deserialize<PlayerPreferences>(JsonOptions) ?? new());
            if (disk is not null)
            {
                PreferencesMerge.ApplyHistoryClears(value, preferences, disk);
                if (disk.HistoryClearedUtc > preferences.HistoryClearedUtc
                    || preferences.Bookmarks.Any(pair => disk.Bookmarks.GetValueOrDefault(pair.Key)?.HistoryClearedUtc > pair.Value.HistoryClearedUtc))
                    Interlocked.Exchange(ref _observedHistoryClear, disk);
            }
            merged = NormalizeDocument(merged, value);

            // Writers serialize via the named mutex; a unique sibling file and
            // atomic rename keep readers on a complete old/new JSON document.
            if (damaged || !File.Exists(_path) || _needsRepair || !JsonNode.DeepEquals(merged, latest))
            {
                temporary = Path.Combine(DataDirectory, $".preferences.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                byte[] bytes = Encoding.UTF8.GetBytes(merged.ToJsonString(JsonOptions));
                using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }
                ReplaceAtomically(temporary, damaged);
                temporary = null;
                _lastWriteUtc = DateTime.UtcNow;
            }
            // Keep the caller's view and its baseline together. Pulling remote
            // fields into Value here would make stale UI controls look like new
            // edits on the next timer save (and could revive deleted entries).
            _baseline = local;
            _hasDocument = true;
            _needsRepair = false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return false; }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (acquired) mutex?.ReleaseMutex();
            mutex?.Dispose();
        }
    }

    private JsonObject? ReadDocument()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonNode.Parse(stream) as JsonObject ?? throw new JsonException("Preferences must be a JSON object.");
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception e) when (attempt < 20 && IsTransientFileAccess(e)) { Thread.Sleep(10); }
        }
    }

    private void ReplaceAtomically(string temporary, bool damaged)
    {
        string? backup = damaged ? Path.Combine(DataDirectory,
            $"preferences.invalid-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json") : null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                // Back up the *exact* replaced file as part of the repair. If
                // Windows refuses the backup, the original stays untouched.
                if (backup is not null) File.Replace(temporary, _path, backup);
                else File.Move(temporary, _path, overwrite: true);
                return;
            }
            // Windows readers, antivirus and directory notifications can briefly
            // hold a destination handle. Never fall back to truncating live JSON.
            catch (Exception e) when (attempt < 50 && IsTransientFileAccess(e)) { Thread.Sleep(10); }
        }
    }

    private static bool IsTransientFileAccess(Exception error) => error is IOException or UnauthorizedAccessException
        && (error.HResult & 0xFFFF) is 5 or 32 or 33;

    private static JsonObject Capture(PlayerPreferences value) => (JsonObject)JsonSerializer.SerializeToNode(value, JsonOptions)!;

    private static JsonObject NormalizeDocument(JsonObject original, PlayerPreferences value)
    {
        JsonObject result = (JsonObject)original.DeepClone();
        foreach (var pair in Capture(value)) result[pair.Key] = pair.Value?.DeepClone();
        return result;
    }
}
