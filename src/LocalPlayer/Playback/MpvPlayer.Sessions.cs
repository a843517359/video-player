using System.Diagnostics;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private readonly PlaybackSessionManager _sessions = new();
    private PlaybackSession? _currentSession => _sessions.Current;

    public event Action<PlaybackSession>? SessionFileLoaded;
    public event Action<PlaybackSession>? SessionPlaybackEnded;
    public event Action<PlaybackFailure>? SessionError;

    /// <summary>Retain the session after EOF/error until the next Open or Stop.</summary>
    public PlaybackSession? CurrentSession
    {
        get { lock (_gate) return _disposed ? null : _sessions.Current; }
    }

    private void ProcessStartFile(long entry)
    {
        lock (_gate)
        {
            _sessions.Started(entry);
            _subtitleTracksDirty = true;
        }
    }

    private void ProcessFileLoaded()
    {
        PlaybackSession? session;
        lock (_gate)
        {
            if (!_initialized || (session = _sessions.Loaded()) is null) return;
            _subtitleTracksDirty = true;
            PrepareAudioTrack(session);
            RefreshAudioChannelFilterCore();
        }
        _events.Notify(SessionFileLoaded, session);
        if (IsCurrentSession(session)) _events.Notify(FileLoaded);
    }

    private void ProcessEndFile(MpvEndFileEvent end)
    {
        PlaybackSession? session;
        lock (_gate)
        {
            if (!_initialized || (session = _sessions.End(end.PlaylistEntryId)) is null) return;
            if (end.Reason == 4)
                _errors.Enqueue(new PlaybackFailure(session,
                    $"无法播放此文件：{_engine.DescribeError(end.Error)}（{end.Error}）。请检查文件是否完整、格式是否受支持。"));
        }
        if (end.Reason == 0)
        {
            _events.Notify(SessionPlaybackEnded, session);
            if (IsCurrentSession(session)) _events.Notify(PlaybackEnded);
        }
    }

    internal void BeginOverflowRecovery(long timestamp)
    {
        lock (_gate)
        {
            _subtitleTracksDirty = true;
            _sessions.BeginRecovery(timestamp);
        }
    }

    internal bool TryRecoverOverflow()
    {
        lock (_gate)
        {
            if (!_initialized || !_sessions.IsRecovering || _currentSession is not { } session) return false;
            var entry = _engine.ReadPlayingEntryId();
            var hasTime = entry == session.PlaylistEntryId && ReadString("time-pos") is not null &&
                _engine.ReadPlayingEntryId() == entry;
            var result = _sessions.Recover(entry, hasTime, Stopwatch.GetTimestamp());
            if (result == RecoveryResult.Pending) return false;
            if (result != RecoveryResult.Recovered)
            {
                var opening = result == RecoveryResult.LostOpening;
                if (opening)
                {
                    _waitingForSubtitles = false;
                    CommandCore("stop");
                    ResetFileEnhancement();
                }
                _errors.Enqueue(new PlaybackFailure(session, "未能重新同步播放状态，请重新打开当前视频。")
                    { IsFatal = opening });
                return false;
            }
            _subtitleTracksDirty = true;
        }
        ProcessFileLoaded();
        return true;
    }

    private bool IsCurrentSession(PlaybackSession session)
    {
        lock (_gate) return !_disposed && _sessions.Current == session;
    }

    private void PublishFailure(PlaybackFailure failure)
    {
        if (failure.Session is { } session && !IsCurrentSession(session)) return;
        _events.Notify(SessionError, failure);
        if (failure.Session is null || IsCurrentSession(failure.Session))
            _events.Notify(Error, failure.Message);
    }

    private PlayerSnapshot? ReadSessionSnapshot()
    {
        if (!_sessions.IsPresent || _currentSession is not { } session ||
            _engine.ReadPlayingEntryId() != session.PlaylistEntryId) return null;

        var snapshot = ReadSnapshot();
        // The core may replace the native entry between two synchronous getters.
        return _engine.ReadPlayingEntryId() == session.PlaylistEntryId ? snapshot with { Session = session } : null;
    }
}
