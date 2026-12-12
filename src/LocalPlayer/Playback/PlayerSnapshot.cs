namespace LocalPlayer.Playback;

public sealed record SubtitleTrack(long Id, string Title, string Language, bool IsExternal, string ExternalPath = "")
{
    public string Codec { get; init; } = "";
}

public sealed record PlayerSnapshot(
    bool IsPaused,
    double Position,
    double Duration,
    double Volume,
    double Speed,
    string HardwareDecoder,
    IReadOnlyList<SubtitleTrack> SubtitleTracks,
    long SelectedSubtitleId)
{
    public PlaybackSession? Session { get; init; }
    public long SelectedSecondarySubtitleId { get; init; } = -1;
}
