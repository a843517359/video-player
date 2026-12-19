using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LocalPlayer.Playback;

/// <summary>
/// Single consumer of mpv events. Copy event payloads before the next wait.
/// Lifecycle events are immediate, while frequent property events share a sample.
/// </summary>
internal sealed class PlaybackEventDispatcher(MpvEngine engine)
{
    internal required Action<long> StartFile { get; init; }
    internal required Action FileLoaded { get; init; }
    internal required Action<MpvEndFileEvent> EndFile { get; init; }
    internal required Action<IntPtr> RendererLog { get; init; }
    internal required Action<IntPtr> ClientMessage { get; init; }
    internal required Action<ulong, IntPtr> PropertyChanged { get; init; }
    internal required Action AudioChanged { get; init; }
    internal required Action<long> Overflow { get; init; }
    internal required Func<bool> Recover { get; init; }
    internal required Func<bool> NeedsRefresh { get; init; }
    internal required Action Sample { get; init; }
    internal required Action DrainErrors { get; init; }
    internal required Action<PlaybackFailure> FatalError { get; init; }

    internal event Action<string>? Diagnostic;

    internal void Run()
    {
        var dirty = true;
        var last = Stopwatch.GetTimestamp();
        try
        {
            while (!engine.Stopping)
            {
                var current = engine.WaitEvent();
                if (engine.Stopping || current.EventId == 1) break; // MPV_EVENT_SHUTDOWN
                dirty |= Dispatch(current);
                if (engine.Stopping) break;
                dirty |= Recover();
                var elapsed = Stopwatch.GetElapsedTime(last);
                if (elapsed.TotalSeconds >= 1 || elapsed.TotalMilliseconds >= 200 && (dirty || NeedsRefresh()))
                {
                    Sample();
                    dirty = false;
                    last = Stopwatch.GetTimestamp();
                }
                DrainErrors();
            }
        }
        catch (Exception error)
        {
            if (!engine.Stopping) FatalError(new(null, $"播放状态监听失败：{error.Message}"));
        }
    }

    private bool Dispatch(MpvEvent current)
    {
        switch (current.EventId)
        {
            case 2: // LOG_MESSAGE
                RendererLog(current.Data);
                return false;
            case 6: // START_FILE
                if (current.Data != IntPtr.Zero)
                    StartFile(Marshal.PtrToStructure<MpvStartFileEvent>(current.Data).PlaylistEntryId);
                break;
            case 7: // END_FILE
                if (current.Data != IntPtr.Zero)
                    EndFile(Marshal.PtrToStructure<MpvEndFileEvent>(current.Data));
                break;
            case 8: // FILE_LOADED
                FileLoaded();
                break;
            case 16: // CLIENT_MESSAGE
                ClientMessage(current.Data);
                return false;
            case 17: // VIDEO_RECONFIG
            case 21: // PLAYBACK_RESTART
                break;
            case 18: // AUDIO_RECONFIG
                AudioChanged();
                break;
            case 22: // PROPERTY_CHANGE
                PropertyChanged(current.ReplyUserdata, current.Data);
                break;
            case 24: // QUEUE_OVERFLOW
                Overflow(Stopwatch.GetTimestamp());
                break;
            default:
                return false;
        }
        return true;
    }

    // A failing subscriber must not suppress its siblings, or terminate playback.
    internal void Notify(Action? handlers)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            try { handler(); }
            catch (Exception error) { Report(error); }
    }

    internal void Notify<T>(Action<T>? handlers, T value)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            try { handler(value); }
            catch (Exception error) { Report(error); }
    }

    private void Report(Exception error)
    {
        var message = $"播放器事件订阅者异常：{error}";
        Debug.WriteLine(message);
        foreach (var handler in Delegate.EnumerateInvocationList(Diagnostic))
            try { handler(message); }
            catch (Exception logError) { Debug.WriteLine(logError); }
    }
}
