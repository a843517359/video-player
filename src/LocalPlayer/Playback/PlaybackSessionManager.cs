using System.Diagnostics;

namespace LocalPlayer.Playback;

internal enum RecoveryResult { Pending, Recovered, LostOpening, LostPlayback }

/// <summary>
/// Matches mpv's native playlist entry to a single Open request. The same path
/// may be reopened before an older entry's START/LOADED/END events are consumed.
/// All mutation is serialized by the engine gate. No native calls or UI here.
/// </summary>
internal sealed class PlaybackSessionManager
{
    private long _generation;
    private long _eventEntry = -1;
    private long? _recoveryStarted;

    internal PlaybackSession? Current { get; private set; }
    internal bool IsLoaded { get; private set; }
    internal bool HasEnded { get; private set; }
    internal bool IsRecovering => _recoveryStarted.HasValue;
    internal bool IsPresent => Current is not null && Current.PlaylistEntryId == _eventEntry && !HasEnded;

    internal PlaybackSession Begin(long entry, string path)
    {
        Reset();
        return Current = new PlaybackSession(checked(++_generation), entry, path);
    }

    internal void Reset()
    {
        Current = null;
        _eventEntry = -1;
        IsLoaded = HasEnded = false;
        _recoveryStarted = null;
    }

    internal void Started(long entry) => _eventEntry = entry;

    internal PlaybackSession? Loaded()
    {
        if (!IsPresent || IsLoaded) return null;
        IsLoaded = true;
        _recoveryStarted = null;
        return Current;
    }

    internal PlaybackSession? End(long entry)
    {
        if (_eventEntry == entry) _eventEntry = -1;
        if (Current?.PlaylistEntryId != entry || HasEnded) return null;
        HasEnded = true;
        _recoveryStarted = null;
        return Current;
    }

    internal void BeginRecovery(long timestamp)
    {
        // Repeated overflows must not postpone the same deadline indefinitely.
        if (Current is not null && !HasEnded) _recoveryStarted ??= timestamp;
    }

    internal RecoveryResult Recover(long entry, bool hasMediaTime, long timestamp)
    {
        if (_recoveryStarted is not { } start || Current is not { } session)
            return RecoveryResult.Pending;

        if (entry == session.PlaylistEntryId && hasMediaTime)
        {
            _eventEntry = entry;
            _recoveryStarted = null;
            return RecoveryResult.Recovered;
        }

        // Allow a slow demuxer more time only when it owns the exact entry.
        int timeout = !IsLoaded && entry == session.PlaylistEntryId ? 30 : 5;
        if (Stopwatch.GetElapsedTime(start, timestamp).TotalSeconds < timeout) return RecoveryResult.Pending;

        _recoveryStarted = null;
        if (IsLoaded) return RecoveryResult.LostPlayback;
        End(session.PlaylistEntryId);
        return RecoveryResult.LostOpening;
    }
}
