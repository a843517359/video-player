namespace LocalPlayer.Infrastructure;

public static class PlaybackProgress
{
    public static double NormalizeResumePosition(double position, double duration, bool ended)
    {
        position = double.IsFinite(position) ? Math.Max(0, position) : 0;
        duration = double.IsFinite(duration) ? Math.Max(0, duration) : 0;
        return ended || duration > 0 && duration - position < 5 ? 0 : position;
    }
}
