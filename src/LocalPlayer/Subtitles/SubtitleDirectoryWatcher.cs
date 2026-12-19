using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LocalPlayer.Subtitles;

public readonly record struct SubtitleFileStamp(long Length, long LastWriteTicks, long CompanionLength = 0, long CompanionWriteTicks = 0);
public sealed record ScannedSubtitle(SubtitleCandidate Candidate, SubtitleFileStamp? ReadyStamp);
public sealed record SubtitleScan(string VideoPath, IReadOnlyList<ScannedSubtitle> Entries);

/// <summary>
/// Watches the active video's configured directories and raises a debounced notification after
/// matching subtitle files stop changing. Changed runs on a worker thread; callers
/// must dispatch UI work themselves.
/// </summary>
public sealed class SubtitleDirectoryWatcher : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan StabilityDelay = TimeSpan.FromMilliseconds(200);
    private readonly object gate = new();
    private readonly Func<string, bool> directoryExists;
    private readonly Func<string, SubtitleFileStamp?> sample;
    private List<FileSystemWatcher> watchers = [];
    private CancellationTokenSource? pending;
    private string? activeVideoPath;
    private string[] searchDirectories = [];
    private SubtitleDiscoverySettings settings = new();
    private long generation;
    private long revision;
    private bool scanning;
    private bool refreshWatchers;
    private TaskCompletionSource? wakeRetry;
    private SubtitleScan? latest;
    private bool disposed;

    public SubtitleDirectoryWatcher() : this(Directory.Exists, ReadStamp) { }

    internal SubtitleDirectoryWatcher(Func<string, bool> directoryExists, Func<string, SubtitleFileStamp?> sample)
    {
        this.directoryExists = directoryExists;
        this.sample = sample;
    }

    public event Action? Changed;
    public event Action<SubtitleScan>? ScanUpdated;
    public SubtitleScan? LatestScan { get { lock (gate) return latest; } }

    public void Watch(string videoPath) => Watch(videoPath, new SubtitleDiscoverySettings());

    public void Watch(string videoPath, SubtitleDiscoverySettings discoverySettings, bool immediate = false,
        bool initialPlayback = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        string fullPath = Path.GetFullPath(videoPath);

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            StopWatching();
            activeVideoPath = fullPath;
            settings = (discoverySettings ?? new()).Normalize();
            searchDirectories = SubtitleMatcher.GetSearchDirectories(fullPath, settings).ToArray();
            refreshWatchers = true;
            ScheduleChanged(generation, immediate, initialPlayback && searchDirectories.Length > 1);
        }
    }

    /// <summary>Stops current work while keeping Changed subscriptions for the next Watch call.</summary>
    public void Stop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            StopWatching();
            activeVideoPath = null;
            searchDirectories = [];
            settings = new();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            StopWatching();
            activeVideoPath = null;
            Changed = null;
            ScanUpdated = null;
        }
    }

    private void StopWatching()
    {
        generation++;
        revision = 0;
        pending?.Cancel();
        pending?.Dispose();
        pending = null;
        scanning = false;
        wakeRetry = null;
        latest = null;
        var retired = watchers;
        watchers = [];
        if (retired.Count > 0) _ = Task.Run(() => DisposeWatchers(retired));
    }

    private static void DisposeWatchers(List<FileSystemWatcher> retired)
    {
        foreach (var watcher in retired) watcher.Dispose();
    }

    // The directory may live on an offline drive. Neither probe nor register
    // a native watch while holding the UI-facing state lock.
    private void ConfigureWatchers(string[] directories, long currentGeneration, CancellationToken token)
    {
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string desired in directories)
        {
            if (ClosestExistingDirectory(desired, token) is { } existing) paths.Add(existing);
            // Observe creation/deletion of configured directories too. Missing
            // nested paths are watched one level at a time, never recursively.
            if (Path.GetDirectoryName(desired) is { } parent && ClosestExistingDirectory(parent, token) is { } ancestor)
                paths.Add(ancestor);
        }
        var nextWatchers = new List<FileSystemWatcher>();
        try
        {
            foreach (string directory in paths)
            {
                token.ThrowIfCancellationRequested();
                FileSystemWatcher? next = null;
                try
                {
                    next = new(directory)
                    {
                        Filter = "*", IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                            | NotifyFilters.Size | NotifyFilters.CreationTime,
                    };
                    next.Created += (_, args) => OnFileChanged(args.FullPath, null, currentGeneration);
                    next.Changed += (_, args) => OnFileChanged(args.FullPath, null, currentGeneration);
                    next.Deleted += (_, args) => OnFileChanged(args.FullPath, null, currentGeneration);
                    next.Renamed += (_, args) => OnFileChanged(args.FullPath, args.OldFullPath, currentGeneration);
                    next.Error += (_, _) => OnWatcherError(currentGeneration);
                    next.EnableRaisingEvents = true;
                    nextWatchers.Add(next);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    next?.Dispose();
                    Trace.TraceWarning("Cannot watch subtitles: {0}", exception.Message);
                }
            }
            lock (gate)
            {
                if (currentGeneration != generation) return;
                (watchers, nextWatchers) = (nextWatchers, watchers);
            }
        }
        finally { DisposeWatchers(nextWatchers); }
    }

    private string? ClosestExistingDirectory(string directory, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (directoryExists(directory)) return directory;
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory));
            if (string.IsNullOrEmpty(parent) || parent == directory) return null;
            directory = parent;
        }
    }

    private void OnWatcherError(long expectedGeneration)
    {
        lock (gate)
        {
            if (disposed || generation != expectedGeneration || activeVideoPath is null) return;
            refreshWatchers = true;
        }
        ScheduleChanged(expectedGeneration);
    }

    private void OnFileChanged(string path, string? oldPath, long expectedGeneration)
    {
        lock (gate)
        {
            if (disposed || generation != expectedGeneration || activeVideoPath is null)
                return;
            bool directoryChange = searchDirectories.Any(directory => IsSameOrAncestor(path, directory)
                || (oldPath is not null && IsSameOrAncestor(oldPath, directory)));
            if (directoryChange)
                refreshWatchers = true;
            else if (!IsRelevantFile(path) && (oldPath is null || !IsRelevantFile(oldPath)))
                return;
        }
        ScheduleChanged(expectedGeneration);
    }

    private bool IsRelevantFile(string path) => activeVideoPath is not null
        && searchDirectories.Contains(Path.GetDirectoryName(path) ?? "", StringComparer.OrdinalIgnoreCase)
        && SubtitleMatcher.IsCandidate(path, activeVideoPath);

    private static bool IsSameOrAncestor(string candidate, string directory) =>
        candidate.Equals(directory, StringComparison.OrdinalIgnoreCase)
        || directory.StartsWith(Path.TrimEndingDirectorySeparator(candidate) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void ScheduleChanged(long expectedGeneration, bool immediate = false, bool localFirst = false)
    {
        lock (gate)
        {
            if (disposed || generation != expectedGeneration || activeVideoPath is null)
                return;

            revision++;
            if (scanning)
            {
                wakeRetry?.TrySetResult();
                return;
            }
            scanning = true;
            pending ??= new CancellationTokenSource();
            CancellationToken token = pending.Token;
            string videoPath = activeVideoPath;
            SubtitleDiscoverySettings currentSettings = settings;
            _ = Task.Run(() => ScanUntilStableAsync(videoPath, currentSettings, expectedGeneration, token, immediate, localFirst));
        }
    }

    // Only on a fresh playback session. Let the UI load same-folder subtitles
    // and probe saved manual tracks before waiting for optional network shares.
    // The full scan still runs after native watches are attached.
    private void PublishLocalScan(string videoPath, SubtitleDiscoverySettings currentSettings,
        long expectedGeneration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var local = currentSettings with { SearchSubsDirectory = false, AdditionalDirectories = [] };
        var files = SubtitleMatcher.Find(videoPath, local);
        var entries = new List<ScannedSubtitle>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            entries.Add(new(file, sample(file.Path)));
        }
        var scan = new SubtitleScan(videoPath, entries.AsReadOnly());
        lock (gate)
        {
            if (generation != expectedGeneration || token.IsCancellationRequested) return;
            latest = scan;
        }
        ScanUpdated?.Invoke(scan);
        if (entries.Any(entry => entry.ReadyStamp.HasValue)) Changed?.Invoke();
    }

    private async Task ScanUntilStableAsync(string videoPath, SubtitleDiscoverySettings currentSettings,
        long expectedGeneration, CancellationToken token, bool immediate, bool localFirst)
    {
        try
        {
            if (localFirst) PublishLocalScan(videoPath, currentSettings, expectedGeneration, token);
            if (!immediate) await Task.Delay(DebounceDelay, token).ConfigureAwait(false);
            var previous = new Dictionary<string, SubtitleFileStamp?>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<SubtitleCandidate> candidates = [];
            long lastEnumeration = -1;
            int retries = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                long observed;
                SubtitleScan? prior;
                string[]? directories;
                lock (gate)
                {
                    if (generation != expectedGeneration) return;
                    observed = revision;
                    prior = latest;
                    directories = refreshWatchers ? searchDirectories : null;
                    refreshWatchers = false;
                    wakeRetry = null;
                }
                // Always enumerate after attaching the watches. This also
                // captures writes made immediately after Watch returned.
                if (directories is not null) ConfigureWatchers(directories, expectedGeneration, token);
                token.ThrowIfCancellationRequested();
                var known = prior?.Entries.ToDictionary(x => x.Candidate.Path, x => x.ReadyStamp, StringComparer.OrdinalIgnoreCase);
                // Existing files readable without writers can be used before playback.
                // A filesystem notification or retry invalidates this shortcut.
                var opening = immediate && lastEnumeration < 0 && observed == 1;
                var rescan = observed != lastEnumeration;
                if (rescan)
                {
                    candidates = SubtitleMatcher.Find(videoPath, currentSettings);
                    lastEnumeration = observed;
                }
                var entries = new List<ScannedSubtitle>();
                var samples = new Dictionary<string, SubtitleFileStamp?>(StringComparer.OrdinalIgnoreCase);
                var needsRetry = false;
                var awaitingConfirmation = false;
                var readyChanged = false;
                foreach (var candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    var path = candidate.Path;
                    var lastReady = known?.GetValueOrDefault(path);
                    var stamp = !rescan && lastReady.HasValue ? lastReady : sample(path);
                    samples[path] = stamp;
                    var stable = stamp.HasValue && (opening || stamp == lastReady || stamp == previous.GetValueOrDefault(path));
                    entries.Add(new(candidate, stable ? stamp : null));
                    needsRetry |= !stable;
                    awaitingConfirmation |= stamp.HasValue && !stable;
                    readyChanged |= stable && stamp != lastReady;
                }
                previous = samples;
                readyChanged |= known?.Keys.Any(path => !samples.ContainsKey(path)) == true;
                var changed = prior is null || !entries.SequenceEqual(prior.Entries);
                var scan = new SubtitleScan(videoPath, entries.AsReadOnly());
                lock (gate)
                {
                    if (generation != expectedGeneration || token.IsCancellationRequested) return;
                    if (changed) latest = scan;
                }
                if (changed) ScanUpdated?.Invoke(scan);
                if (readyChanged) Changed?.Invoke();
                Task? wake = null;
                lock (gate)
                {
                    if (generation != expectedGeneration) return;
                    if (!needsRetry && revision == observed)
                    {
                        scanning = false;
                        return;
                    }
                    // Empty and locked files may stay unavailable indefinitely.
                    // Keep checking for unlocks without filesystem events, but
                    // wake immediately on a new edit during a longer interval.
                    if (rescan || changed || awaitingConfirmation || revision != observed) retries = 0;
                    if (retries > 0)
                    {
                        wakeRetry = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        wake = wakeRetry.Task;
                    }
                }
                var delay = Task.Delay(StabilityDelay * (1 << retries), token);
                if (wake is null) await delay.ConfigureAwait(false);
                else await Task.WhenAny(wake, delay).ConfigureAwait(false);
                retries = Math.Min(4, retries + 1);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            lock (gate) if (generation == expectedGeneration) scanning = false;
            Trace.TraceWarning("Subtitle directory notification failed: {0}", exception.Message);
        }
    }

    internal static SubtitleFileStamp? ReadStamp(string path)
    {
        try
        {
            // Hold both sides of a VobSub pair while sampling. A writer on either
            // file delays just this candidate; unrelated subtitles can become ready.
            using var primary = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var companion = SubtitleMatcher.GetCompanion(path);
            using var pair = companion is null ? null : File.Open(companion, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (primary.Length == 0 || pair?.Length == 0) return null;
            return new(primary.Length, File.GetLastWriteTimeUtc(path).Ticks,
                pair?.Length ?? 0, companion is null ? 0 : File.GetLastWriteTimeUtc(companion).Ticks);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
