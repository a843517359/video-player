using System.Runtime.InteropServices;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private readonly VideoEnhancementController _enhancement;
    internal VideoEnhancementController Enhancement => _enhancement;

    // mpv's d3d11-adapter option is empty for automatic device selection. Only
    // subscribe to the two D3D11 modules, never retain general playback logs.
    private void ObserveRenderer()
    {
        try
        {
            _engine.SetOption("msg-level", "all=no,vo/gpu-next/d3d11=v,vo/gpu/d3d11=v");
            _engine.RequestLogMessages("terminal-default");
        }
        catch (InvalidOperationException)
        {
            // Playback still works without optional adapter detection.
        }
    }

    private void ProcessRendererLog(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        // mpv_event_log_message begins with prefix, level, text (three UTF-8 pointers).
        var prefix = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data));
        if (prefix is not ("vo/gpu-next/d3d11" or "vo/gpu/d3d11")) return;
        var text = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data, 2 * IntPtr.Size));
        _enhancement.ObserveDevice(text);
    }

    private void ResetFileEnhancement() => _enhancement.ResetFile();
    private void ResetEnhancement() => _enhancement.Reset(_currentSession);

    private EnhancementStatus UpdateEnhancement(PlayerSnapshot snapshot) =>
        _enhancement.Update(snapshot, _videoSettings.EnhancementMode, _sessions.IsLoaded && !_sessions.HasEnded);
}
