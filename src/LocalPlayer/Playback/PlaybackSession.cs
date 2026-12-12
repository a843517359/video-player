namespace LocalPlayer.Playback;

/// <summary>A single explicit Open request, including reopening the same path.</summary>
public sealed record PlaybackSession(long Generation, long PlaylistEntryId, string Path);

/// <summary>Session is null for an error of the player itself rather than a media file.</summary>
public sealed record PlaybackFailure(PlaybackSession? Session, string Message)
{
    /// <summary>False for a recoverable settings/output warning.</summary>
    public bool IsFatal { get; init; } = true;
    public bool IsAudioOutputFailure { get; init; }
}
