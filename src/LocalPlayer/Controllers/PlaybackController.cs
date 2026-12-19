using LocalPlayer.Playback;

namespace LocalPlayer.Controllers;

internal enum PlaybackPhase { Idle, Opening, Playing, Paused, Ended, Stopped, Failed }

/// <summary>
/// Owns the window's playback state on the dispatcher. Native events may already be
/// queued when the user stops playback or opens another copy of the same file.
/// </summary>
internal sealed class PlaybackController
{
    public PlaybackPhase Phase { get; private set; }
    public PlaybackSession? Session { get; private set; }
    public PlayerSnapshot? Snapshot { get; private set; }
    public string? Path { get; private set; }
    public bool IsLoaded => Phase is PlaybackPhase.Playing or PlaybackPhase.Paused or PlaybackPhase.Ended;
    public bool CanRestart => Phase is PlaybackPhase.Ended or PlaybackPhase.Stopped or PlaybackPhase.Failed;

    public bool IsCurrent(PlaybackSession? session) => session is not null && Session == session;

    public void Begin(PlaybackSession session)
    {
        Session = session;
        Path = session.Path;
        Snapshot = null;
        Phase = PlaybackPhase.Opening;
    }

    public bool Loaded(PlaybackSession session)
    {
        if (Phase != PlaybackPhase.Opening || !IsCurrent(session)) return false;
        Phase = PlaybackPhase.Playing;
        return true;
    }

    public bool AcceptsSnapshot(PlayerSnapshot snapshot) =>
        Phase is PlaybackPhase.Playing or PlaybackPhase.Paused && IsCurrent(snapshot.Session);

    public bool Apply(PlayerSnapshot snapshot)
    {
        if (!AcceptsSnapshot(snapshot)) return false;
        Snapshot = snapshot;
        Phase = snapshot.IsPaused ? PlaybackPhase.Paused : PlaybackPhase.Playing;
        return true;
    }

    public bool End(PlaybackSession session)
    {
        if (!IsLoaded || Phase == PlaybackPhase.Ended || !IsCurrent(session)) return false;
        Phase = PlaybackPhase.Ended;
        return true;
    }

    public void Stop(bool closeFile, bool failed = false)
    {
        Session = null;
        Snapshot = null;
        if (closeFile) Path = null;
        Phase = Path is null ? PlaybackPhase.Idle : failed ? PlaybackPhase.Failed : PlaybackPhase.Stopped;
    }
}
