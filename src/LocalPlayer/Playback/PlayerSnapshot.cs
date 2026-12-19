namespace LocalPlayer.Playback;

public sealed record EnhancementStatus(string RequestedMode, bool Active, string Description)
{
    public static readonly EnhancementStatus Off = new("off", false, "画面增强已关闭");
}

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
    internal long SubtitleRevision { get; init; }
    public string? UnsupportedHardwareCodec { get; init; }
    public EnhancementStatus Enhancement { get; init; } = EnhancementStatus.Off;
    public long SelectedSecondarySubtitleId { get; init; } = -1;
}
