using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private long _generation;
    private PlaybackSession? _currentSession;
    private long _eventEntryId = -1;
    private long _loadedGeneration = -1;
    private long _endedGeneration = -1;
    private PlaybackSession? _recoverySession;
    private long _recoveryStarted;

    public event Action<PlaybackSession>? SessionFileLoaded;
    public event Action<PlaybackSession>? SessionPlaybackEnded;
    public event Action<PlaybackFailure>? SessionError;

    /// <summary>
    /// The most recent successful Open request. Each request has a new generation,
    /// including reopening the same path. Stop/Dispose invalidate it. A session
    /// stays identifiable after EOF/error until the next Open or Stop.
    /// </summary>
    public PlaybackSession? CurrentSession
    {
        get { lock (_gate) return _currentSession; }
    }

    private long LoadFileWithEntryId(string path)
    {
        // The command result identifies the playlist entry created by this exact
        // request. Reading path/playlist-pos afterwards cannot identify an event
        // already queued for an older file, especially when reopening one path.
        // https://github.com/mpv-player/mpv/blob/e471496c56/player/command.c#L6506
        MpvNode result = default;
        try
        {
            using var args = new MpvCommandArguments("loadfile", path, "replace");
            Check(_native!.CommandResult(_handle, args.Pointer, out result), "打开视频");
            if (result.Format == 8 && result.Pointer != IntPtr.Zero)
            {
                var map = Marshal.PtrToStructure<MpvNodeList>(result.Pointer);
                for (var index = 0; index < map.Count; index++)
                {
                    if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(map.Keys, index * IntPtr.Size)) != "playlist_entry_id") continue;
                    var value = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(map.Values, index * Marshal.SizeOf<MpvNode>()));
                    if (value.Format == 4 && value.Integer >= 0) return value.Integer;
                }
            }
            throw new InvalidOperationException("播放内核未返回播放会话标识，请使用程序附带的 libmpv。");
        }
        finally { _native!.FreeNode(ref result); }
    }

    private void ProcessStartFile(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var entry = Marshal.PtrToStructure<MpvStartFileEvent>(data).PlaylistEntryId;
        lock (_gate)
        {
            _eventEntryId = entry;
            _subtitleTracksDirty = true;
        }
    }

    private void ProcessFileLoaded()
    {
        PlaybackSession? session;
        lock (_gate)
        {
            session = !_disposed && _initialized && _currentSession?.PlaylistEntryId == _eventEntryId ? _currentSession : null;
            if (session is null || _loadedGeneration == session.Generation || _endedGeneration == session.Generation) return;
            _loadedGeneration = session.Generation;
            _subtitleTracksDirty = true;
            PrepareAudioTrack(session);
            RefreshAudioChannelFilterCore();
        }
        InvokeSubscriber(() => SessionFileLoaded?.Invoke(session));
        // Compatibility callbacks have no identity. New UI consumers must use
        // the session events so a queued Dispatcher callback can reject old work.
        if (IsCurrentSession(session)) InvokeSubscriber(FileLoaded);
    }

    private void ProcessEndFile(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var end = Marshal.PtrToStructure<MpvEndFileEvent>(data);
        PlaybackSession? session;
        lock (_gate)
        {
            session = !_disposed && _initialized && _currentSession?.PlaylistEntryId == end.PlaylistEntryId ? _currentSession : null;
            if (_eventEntryId == end.PlaylistEntryId) _eventEntryId = -1;
            if (session is null || _endedGeneration == session.Generation) return;
            _endedGeneration = session.Generation;
            if (end.Reason == 4)
                _errors.Enqueue(new PlaybackFailure(session,
                    $"无法播放此文件：{_native!.DescribeError(end.Error)}（{end.Error}）。请检查文件是否完整、格式是否受支持。"));
        }
        if (end.Reason == 0)
        {
            InvokeSubscriber(() => SessionPlaybackEnded?.Invoke(session));
            if (IsCurrentSession(session)) InvokeSubscriber(PlaybackEnded);
        }
    }

    // Called only by the event worker. Never infer ownership from a path: a
    // second Open of the same file must still have a different native entry.
    private void BeginOverflowRecovery()
    {
        lock (_gate)
        {
            _subtitleTracksDirty = true;
            _recoverySession = _currentSession;
            _recoveryStarted = Stopwatch.GetTimestamp();
        }
    }

    private bool TryRecoverOverflow()
    {
        lock (_gate)
        {
            if (_recoverySession is not { } session || !IsCurrentSession(session) ||
                _endedGeneration == session.Generation)
            {
                _recoverySession = null;
                return false;
            }
            // A playlist entry can already be marked playing while its demuxer
            // is opening. Wait for usable media time before synthesizing Loaded.
            var entry = ReadPlayingEntryId();
            if (entry != session.PlaylistEntryId || ReadString("time-pos") is null ||
                ReadPlayingEntryId() != session.PlaylistEntryId)
            {
                var opening = _loadedGeneration != session.Generation;
                // A slow demuxer may already own the correct entry. Give it
                // longer to produce a first frame than a lost/idle entry.
                var timeout = opening && entry == session.PlaylistEntryId ? 30 : 5;
                if (Stopwatch.GetElapsedTime(_recoveryStarted).TotalSeconds >= timeout)
                {
                    _recoverySession = null;
                    if (opening)
                    {
                        // No Loaded means the UI cannot finish subtitle startup
                        // or unpause. End this generation like END_FILE_ERROR,
                        // retaining its identity until the error is delivered.
                        _endedGeneration = session.Generation;
                        _eventEntryId = -1;
                        _waitingForSubtitles = false;
                        CommandCore("stop");
                        ResetFileEnhancement();
                    }
                    _errors.Enqueue(new PlaybackFailure(session, "未能重新同步播放状态，请重新打开当前视频。")
                        { IsFatal = opening });
                }
                return false;
            }
            _recoverySession = null;
            _eventEntryId = session.PlaylistEntryId;
            _subtitleTracksDirty = true;
        }
        ProcessFileLoaded(); // Already delivered generations are ignored.
        return true;
    }

    private bool IsCurrentSession(PlaybackSession session)
    {
        lock (_gate) return !_disposed && _currentSession?.Generation == session.Generation;
    }

    private void PublishFailure(PlaybackFailure failure)
    {
        if (failure.Session is { } session && !IsCurrentSession(session)) return;
        InvokeSubscriber(() => SessionError?.Invoke(failure));
        if (failure.Session is null || IsCurrentSession(failure.Session))
            InvokeSubscriber(() => Error?.Invoke(failure.Message));
    }

    private long ReadPlayingEntryId()
    {
        // Read the single node atomically in the core. playlist-pos is the next
        // requested item during replace; only the 'playing' flag identifies the
        // media whose time/tracks are currently exposed by the core.
        using var playlist = ReadJson("playlist");
        if (playlist?.RootElement.ValueKind != JsonValueKind.Array) return -1;
        foreach (var item in playlist.RootElement.EnumerateArray())
            if (item.TryGetProperty("playing", out var playing) && playing.ValueKind == JsonValueKind.True &&
                item.TryGetProperty("id", out var id) && id.TryGetInt64(out var entry)) return entry;
        return -1;
    }

    private PlayerSnapshot? ReadSessionSnapshot()
    {
        var session = _currentSession;
        if (session is null || session.PlaylistEntryId != _eventEntryId || ReadPlayingEntryId() != session.PlaylistEntryId)
            return null;
        var snapshot = ReadSnapshot();
        // Native playback can advance while synchronous getters run. Discard a
        // mixed transition rather than labeling old tracks/time as the new file.
        return ReadPlayingEntryId() == session.PlaylistEntryId ? snapshot with { Session = session } : null;
    }
}
