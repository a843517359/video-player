using LocalPlayer.Subtitles;

namespace LocalPlayer.Playback;

/// <summary>
/// The subtitle controller only needs track operations. The playback engine owns
/// the native handles and changes either member of a pair under its own lock.
/// </summary>
internal interface ISubtitlePlayback
{
    bool IsInitialized { get; }
    IReadOnlyList<SubtitleTrack> GetSubtitleTracks();
    void AddSubtitleTrack(string path);
    void ReloadSubtitle(long id);
    void RemoveSubtitle(long id);
    bool ChangeSubtitleTrack(long id, bool secondary, out bool promoted);
    void SelectSubtitlePair(long primary, long secondary);
    void FinishSubtitleStartup(PlaybackSession session);
    void SetSubtitleEncoding(string codepage);
    void SetDelay(bool secondary, double seconds);
    void ApplyStyle(bool secondary, SubtitleStyleSettings? style);
}
