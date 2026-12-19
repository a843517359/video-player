using System.IO;
using LocalPlayer.Infrastructure;

namespace LocalPlayer.Controllers;

internal readonly record struct QueueStep(string? Path, bool Resume, int Skipped, PlaybackOrder Order);

/// <summary>
/// Owns queue edits, navigation history and pending reads. Only the owner thread
/// may modify rows, preferences or request slots. Workers use immutable paths.
/// </summary>
internal sealed class QueueController(QueueCollection rows, PlayerPreferences preferences, PlaybackController playback,
    MediaOpenService mediaOpen, Func<Action, Task> dispatch)
{
    private const int ProbeBatchSize = 64;
    private readonly QueueNavigator _navigator = new();
    private readonly MediaOpenService _scan = new();
    private readonly MediaOpenService _navigation = new();
    private readonly MediaOpenService _availability = new();
    private QueueTarget? _pendingTarget;

    internal Func<string, CancellationToken, Task<IReadOnlyList<string>>> ReadFolderAsync { get; set; } =
        (folder, token) => Task.Run(() => MediaFiles.InFolder(folder, token), token);

    public event Action<bool>? Changed;
    public event Action<int>? AvailabilityChecked;
    public event Action<Exception>? ProbeFailed;
    public bool IsScanning => _scan.IsPending;
    public bool IsChecking => _availability.IsPending;
    public bool RestoreOnStartup
    {
        get => preferences.RestoreQueueOnStartup;
        set => preferences.RestoreQueueOnStartup = value;
    }
    public bool RestoreLimitExceeded => RestoreOnStartup && rows.Count > PlayerPreferences.MaxRestoredQueueEntries;

    public int Restore()
    {
        preferences.NormalizeQueuePreferences();
        if (!RestoreOnStartup) return 0;
        SetQueue(preferences.QueuePaths, persist: false);
        return rows.Count;
    }

    public void SetQueue(IEnumerable<string> paths, bool persist = true)
    {
        var unique = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool background = NeedsBackgroundProbe(unique);
        var entries = unique.Select(path => new QueueEntry(path, background ? true : null)).ToList();
        Replace(entries, resetNavigation: true, background, persist);
    }

    public void Replace(List<QueueEntry> entries, bool resetNavigation, bool background, bool persist = true)
    {
        CancelAvailability();
        rows.ReplaceAll(entries);
        if (resetNavigation) _navigator.Reset(rows.FindPath(playback.Path)?.Path);
        Edited(persist);
        if (background && entries.Count != 0) _ = ProbeAsync(entries);
    }

    public void Clear()
    {
        rows.Clear();
        Edited();
    }

    public int Append(IEnumerable<string> verifiedPaths)
    {
        // The picker has already verified these files. Never probe them on the UI thread again.
        var added = verifiedPaths.Where(MediaFiles.IsVideo).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(path => rows.FindPath(path) is null)
            .Select(path => new QueueEntry(path, true)).ToList();
        if (added.Count == 0) return 0;
        rows.AddRange(added);
        Edited();
        return added.Count;
    }

    public void Remove(QueueEntry row)
    {
        if (rows.Remove(row)) Edited();
    }

    // A drag targets a gap before/after the row. Keyboard movement targets
    // the adjacent visible row, even when the list has an active filter.
    public bool Move(QueueEntry row, QueueEntry target, bool? after = null)
    {
        var from = rows.IndexOf(row);
        var destination = rows.IndexOf(target);
        if (from < 0 || destination < 0 || from == destination) return false;
        if (after.HasValue)
        {
            if (after.Value) destination++;
            if (from < destination) destination--;
        }
        if (from == destination) return false;
        rows.Move(from, destination);
        Edited();
        return true;
    }

    private void Edited(bool persist = true)
    {
        CancelPending();
        if (rows.Count == 0)
        {
            _navigator.Reset(null);
            CancelAvailability();
        }
        preferences.QueuePaths = rows.Take(PlayerPreferences.MaxRestoredQueueEntries).Select(row => row.Path).ToList();
        MarkPlaying();
        Changed?.Invoke(persist);
    }

    public void MarkPlaying() => rows.MarkPlaying(
        playback.Phase is PlaybackPhase.Playing or PlaybackPhase.Paused or PlaybackPhase.Opening ? playback.Path : null);

    public void Loaded()
    {
        if (playback.Path is { } path && preferences.PlaybackOrder == PlaybackOrder.Shuffle)
            _navigator.Loaded(path, _pendingTarget);
        _pendingTarget = null;
        MarkPlaying();
    }

    public void ResetNavigation(string? current)
    {
        CancelNavigation();
        _navigator.Reset(current);
    }

    private void CancelNavigation()
    {
        _navigation.CancelPending();
        _pendingTarget = null;
    }

    public void CancelPending()
    {
        mediaOpen.CancelPending();
        _scan.CancelPending();
        CancelNavigation();
    }

    public void CancelAvailability() => _availability.CancelPending();

    public Task ScanAsync(string folder, string expectedPath, Action applied, Action<Exception> failed)
    {
        CancelPending();
        var session = playback.Session;
        return ReadLatestAsync(_scan, async token =>
        {
            var paths = await ReadFolderAsync(folder, token).ConfigureAwait(false);
            return await Task.Run(() => QueueCollection.PrepareScannedRows(paths, expectedPath, token), token).ConfigureAwait(false);
        }, entries =>
        {
            if (!playback.IsCurrent(session) || !string.Equals(expectedPath, playback.Path, StringComparison.OrdinalIgnoreCase)
                || !(playback.IsLoaded || playback.Phase == PlaybackPhase.Opening)) return;
            Replace(entries, resetNavigation: false, background: false);
            applied();
        }, failed);
    }

    public Task<int> ExportAsync(string destination)
    {
        var snapshot = rows.Paths;
        return Task.Run(() => QueueFile.Write(destination, snapshot));
    }

    public Task ImportAsync(string source, Action<int> completed, Action<Exception> failed)
    {
        CancelPending();
        return ReadLatestAsync(mediaOpen, token => Task.Run(() =>
            QueueFile.Read(source, token).Select(path => new QueueEntry(path, true)).ToList(), token), entries =>
        {
            if (entries.Count != 0) Replace(entries, resetNavigation: true, background: true);
            completed(entries.Count);
        }, failed);
    }

    // Avoid synchronous probes for large selections and drives other than the OS drive.
    private static bool NeedsBackgroundProbe(IReadOnlyList<string> paths) =>
        paths.Count > ProbeBatchSize || paths.Any(path => !string.Equals(Path.GetPathRoot(path),
            Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));

    private Task ProbeAsync(List<QueueEntry> entries) => ReadLatestAsync(_availability, async token =>
    {
        foreach (var batch in entries.Chunk(ProbeBatchSize))
        {
            var states = await Task.Run(() => batch.Select(entry =>
            {
                token.ThrowIfCancellationRequested();
                return File.Exists(entry.Path);
            }).ToArray(), token).ConfigureAwait(false);
            await dispatch(() =>
            {
                if (token.IsCancellationRequested) return;
                for (int i = 0; i < batch.Length; i++)
                    if (!batch[i].HasBeenRechecked) batch[i].UpdateAvailability(states[i]);
            }).ConfigureAwait(false);
        }
        return entries.Count;
    }, _ => AvailabilityChecked?.Invoke(rows.Count(row => !row.IsAvailable)), error => ProbeFailed?.Invoke(error));

    public Task NavigateAsync(int direction, bool automatic, Func<QueueStep, bool> apply, Action<Exception> failed)
    {
        // A late EOF cannot take over a user-initiated open, playlist import or
        // manual navigation while the worker is checking the destination.
        if (automatic && (mediaOpen.IsPending || IsScanning || _navigation.IsPending)) return Task.CompletedTask;
        if (!automatic) mediaOpen.CancelPending();
        CancelNavigation();
        var session = playback.Session;
        var paths = rows.Paths;
        var order = preferences.PlaybackOrder;
        var plan = _navigator.Plan(paths, rows.IndexOfPath(playback.Path), direction, order, automatic, preferences.AutoNext);
        if (plan.Count == 0)
        {
            apply(new(null, false, 0, order));
            return Task.CompletedTask;
        }

        return ReadLatestAsync(_navigation, token => Task.Run(() =>
        {
            int skipped = 0;
            foreach (var candidate in plan)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(paths[candidate.Index])) break;
                skipped++;
            }
            return skipped;
        }, token), skipped =>
        {
            if (session != playback.Session) return;
            for (int i = 0; i < skipped; i++) rows[plan[i].Index].UpdateAvailability(false);
            if (skipped == plan.Count)
            {
                apply(new(null, false, skipped, order));
                return;
            }
            var target = plan[skipped];
            rows[target.Index].UpdateAvailability(true);
            var resume = !automatic || order != PlaybackOrder.RepeatOne;
            if (apply(new(paths[target.Index], resume, skipped, order)) && order == PlaybackOrder.Shuffle)
                _pendingTarget = target;
        }, failed);
    }

    // Even an uninterruptible I/O operation may publish only while it owns its slot.
    // Complete ownership before invoking callbacks that can synchronously open new media.
    private async Task ReadLatestAsync<T>(MediaOpenService slot, Func<CancellationToken, Task<T>> read,
        Action<T> apply, Action<Exception> failed)
    {
        using var request = slot.Begin();
        T result = default!;
        Exception? error = null;
        try { result = await read(request.Token).ConfigureAwait(false); }
        catch (Exception ex) { error = ex; }
        try
        {
            await dispatch(() =>
            {
                if (!slot.Complete(request) || error is OperationCanceledException) return;
                if (error is not null) { failed(error); return; }
                try { apply(result); }
                catch (Exception ex) { failed(ex); }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { } // Dispatcher shutdown.
    }
}
