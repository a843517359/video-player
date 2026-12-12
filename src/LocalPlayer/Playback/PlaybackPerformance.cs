using System.Diagnostics;

namespace LocalPlayer.Playback;

internal sealed record PlaybackPerformance(
    PlaybackSession Session, string Decoder, string Preset, double SourceFps, double EstimatedFps,
    long RenderDrops, long DecoderDrops, double Position, double Speed, bool Interrupted, double SampleSeconds);

public sealed partial class MpvPlayer
{
    internal PlaybackPerformance? ReadPerformance()
    {
        lock (_gate)
        {
            if (!_initialized || _disposed || _currentSession is not { } session ||
                session.Generation != _loadedGeneration || session.PlaylistEntryId != _eventEntryId ||
                ReadPlayingEntryId() != session.PlaylistEntryId) return null;
            var sample = new PlaybackPerformance(session, ReadString("hwdec-current") ?? "no", _videoSettings.QualityPreset,
                ReadNumber("container-fps"), ReadNumber("estimated-vf-fps"),
                (long)ReadNumber("frame-drop-count", -1), (long)ReadNumber("decoder-frame-drop-count", -1),
                ReadNumber("time-pos", -1), ReadNumber("speed", 1),
                ReadString("pause") == "yes" || ReadString("seeking") == "yes" || ReadString("paused-for-cache") == "yes",
                Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            return ReadPlayingEntryId() == session.PlaylistEntryId ? sample : null;
        }
    }
}

// Suggestions are opt-in actions, never automatic changes to the user's video
// settings. Require consecutive bad intervals, not a high lifetime drop count.
internal sealed class QualityAdvisor
{
    private PlaybackPerformance? _previous;
    private int _streak;
    private int _stable;
    private bool _announced;
    public string? Suggestion { get; private set; }

    public void Reset()
    {
        _previous = null;
        _streak = _stable = 0;
        _announced = false;
        Suggestion = null;
    }

    public bool Observe(PlaybackPerformance sample)
    {
        var last = _previous;
        if (last is null || last.Session.Generation != sample.Session.Generation ||
            last.Preset != sample.Preset || last.Decoder != sample.Decoder)
        {
            Reset();
            _previous = sample;
            return false;
        }
        _previous = sample;
        var elapsed = sample.SampleSeconds - last.SampleSeconds;
        var moved = sample.Position - last.Position;
        var expected = elapsed * sample.Speed;
        if (sample.Interrupted || last.Interrupted || sample.Speed != last.Speed ||
            elapsed is < 0.5 or > 2.5 || last.Position < 0 || moved <= 0 || Math.Abs(moved - expected) > 0.65 ||
            sample.RenderDrops < last.RenderDrops || sample.DecoderDrops < last.DecoderDrops)
        {
            _streak = _stable = 0;
            return false;
        }
        static long Delta(long previous, long current) => previous < 0 ? 0 : current - previous;
        long lost = Delta(last.RenderDrops, sample.RenderDrops) + Delta(last.DecoderDrops, sample.DecoderDrops);
        if (lost < Math.Max(2, sample.SourceFps * expected * 0.05))
        {
            _streak = 0;
            if (++_stable >= 5) Suggestion = null;
            return false;
        }
        _stable = 0;
        if (++_streak < 3) return false;
        Suggestion = sample.Preset switch { "quality" => "balanced", "balanced" => "light", _ => null };
        if (Suggestion is null || _announced) return false;
        _announced = true;
        return true;
    }
}
