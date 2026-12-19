using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private const string SuperResolutionLabel = "@localplayer-sr";
    private static readonly string SharpenPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "LocalPlayer-Sharpen.glsl");

    private bool _amdRenderer;
    private EnhancementPlan? _installedEnhancement;
    private string? _originalFilterList;
    private string? _installedFilterList;
    private EnhancementPlan? _resizeTarget;
    private long _resizeSince;
    private long _verificationStarted;
    private bool _enhancementVerified;
    private string? _enhancementFailure;
    private volatile bool _refreshEnhancement;

    // mpv's d3d11-adapter option is empty for automatic device selection. Only
    // subscribe to the two D3D11 modules, never retain general playback logs.
    private void ObserveRenderer()
    {
        if (_native!.SetOptionString(_handle, "msg-level", "all=no,vo/gpu-next/d3d11=v,vo/gpu/d3d11=v") >= 0)
            _native.RequestLogMessages(_handle, "terminal-default");
    }

    private void ProcessRendererLog(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        // mpv_event_log_message begins with prefix, level, text (three UTF-8 pointers).
        var prefix = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data));
        if (prefix is not ("vo/gpu-next/d3d11" or "vo/gpu/d3d11")) return;
        var text = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data, 2 * IntPtr.Size));
        if (text?.StartsWith("Device ID: ", StringComparison.Ordinal) == true)
            _amdRenderer = text.StartsWith("Device ID: 1002:", StringComparison.OrdinalIgnoreCase);
    }

    private void RemoveEnhancement()
    {
        if (_installedEnhancement is not { } plan) return;
        try
        {
            if (plan.Mode == "amd")
                CommandCore("vf", "remove", SuperResolutionLabel);
            else
                CommandCore("change-list", "glsl-shaders", "remove", SharpenPath);
        }
        catch (InvalidOperationException)
        {
            // If the graph disappeared on its own, removal is already complete.
            // Restore the original list only when no other filter has changed.
            var option = plan.Mode == "amd" ? "vf" : "glsl-shaders";
            var current = ReadString(option);
            if (current is null || _originalFilterList is null) throw;
            if (current != _originalFilterList)
            {
                if (current != _installedFilterList) throw;
                SetProperty("file-local-options/" + option, _originalFilterList);
            }
        }
        ForgetInstalledEnhancement();
    }

    private void ForgetInstalledEnhancement()
    {
        _installedEnhancement = null;
        _originalFilterList = _installedFilterList = null;
        _enhancementVerified = false;
    }

    // libmpv restores file-local options on unload. Never let cleanup of an
    // optional effect prevent Stop or replacement of the current media.
    private void ResetFileEnhancement()
    {
        ForgetInstalledEnhancement();
        _resizeTarget = null;
        _enhancementFailure = null;
        _refreshEnhancement = true;
    }

    private void ResetEnhancement()
    {
        try
        {
            RemoveEnhancement();
            ResetFileEnhancement();
        }
        catch (InvalidOperationException)
        {
            _enhancementFailure = "无法撤销增强，请重新打开视频";
            _refreshEnhancement = true;
            _errors.Enqueue(new PlaybackFailure(_currentSession, _enhancementFailure) { IsFatal = false });
        }
    }

    private void InstallEnhancement(EnhancementPlan target)
    {
        var option = target.Mode == "amd" ? "vf" : "glsl-shaders";
        if (_installedEnhancement is null)
        {
            // Back up the native list for this file before editing it in place.
            // The backup survives resizing, toggling and failed remove commands.
            _originalFilterList = ReadString(option) ?? throw new InvalidOperationException("无法读取画面增强设置");
            SetProperty("file-local-options/" + option, _originalFilterList);
        }
        if (target.Mode == "amd")
        {
            // Re-adding a labelled filter replaces it without touching other filters.
            var filter = FormattableString.Invariant(
                $"{SuperResolutionLabel}:lavfi=[sr_amf=w={target.Width}:h={target.Height}:algorithm=sr1-1,hwdownload,format=rgba]");
            CommandCore("vf", "add", filter);
        }
        else
        {
            if (!File.Exists(SharpenPath)) throw new InvalidOperationException("缺少锐化着色器，请检查安装文件");
            CommandCore("change-list", "glsl-shaders", "append", SharpenPath);
        }
        _installedEnhancement = target;
        _installedFilterList = ReadString(option);
        _verificationStarted = Stopwatch.GetTimestamp();
        _enhancementVerified = false;
    }

    private bool EnhancementOutputReady(EnhancementPlan plan)
    {
        if (plan.Mode == "amd")
            return ReadString("video-out-params/pixelformat") == "rgba" &&
                ReadNumber("video-out-params/w") == plan.Width && ReadNumber("video-out-params/h") == plan.Height;

        // Setting glsl-shaders can succeed even if shader compilation fails.
        // The bundled libmpv exposes fresh and redraw only in the complete map.
        return ReadString("vo-passes")?.Contains("LocalPlayer-Sharpen", StringComparison.Ordinal) == true;
    }

    private EnhancementStatus AwaitOutput(string mode)
    {
        if (_enhancementVerified)
        {
            _enhancementVerified = false;
            _verificationStarted = Stopwatch.GetTimestamp();
        }
        if (Stopwatch.GetElapsedTime(_verificationStarted).TotalSeconds >= 2.5)
            throw new InvalidOperationException("未检测到增强输出");
        _refreshEnhancement = true;
        return new(mode, false, "正在验证增强画面");
    }

    // Run under _gate on the existing snapshot worker. Never block on a reconfig
    // or seek: the next snapshot verifies the asynchronous native output.
    private EnhancementStatus UpdateEnhancement(PlayerSnapshot snapshot)
    {
        _refreshEnhancement = false;
        var mode = _videoSettings.EnhancementMode;
        if (_enhancementFailure is not null) return new(mode, false, _enhancementFailure);
        if (mode == "off") return EnhancementStatus.Off;
        if (_loadedGeneration != snapshot.Session?.Generation || _endedGeneration == _loadedGeneration)
            return new(mode, false, "等待视频画面");

        try
        {
            using var source = ReadJson("video-params");
            if (source is null)
                return _installedEnhancement is null ? new(mode, false, "等待视频画面") : AwaitOutput(mode);
            var target = mode == "amd" && snapshot.UnsupportedHardwareCodec is { } codec
                ? EnhancementPlan.Skip($"{codec} 格式不支持硬解，无法启用 VideoSR")
                : EnhancementPlan.Resolve(mode, _amdRenderer, snapshot.HardwareDecoder, source.RootElement,
                    (int)ReadNumber("osd-width"), (int)ReadNumber("osd-height"));

            // Defer resizing while dragging the window. Small fluctuations such
            // as a briefly visible fullscreen dock can use the existing texture.
            if (target.Mode == "amd" && _installedEnhancement is { Mode: "amd" } current &&
                Math.Abs(target.Width - current.Width) <= current.Width * 0.10)
                target = current;
            if (target.Mode == "off")
            {
                _resizeTarget = null;
                RemoveEnhancement();
                return new(mode, false, "未增强 · " + target.Reason);
            }
            if (_installedEnhancement != target)
            {
                if (mode == "amd")
                {
                    if (_resizeTarget != target)
                    {
                        _resizeTarget = target;
                        _resizeSince = Stopwatch.GetTimestamp();
                    }
                    if (Stopwatch.GetElapsedTime(_resizeSince).TotalMilliseconds < 450)
                    {
                        _refreshEnhancement = true;
                        return new(mode, false, "正在确认 VideoSR 输出尺寸");
                    }
                }
                InstallEnhancement(target);
            }
            _resizeTarget = null;
            // Recheck AMF after seeks and mid-stream format changes too. Its
            // output can stop matching even when the labelled vf still exists.
            if (!_enhancementVerified || mode == "amd")
            {
                if (!EnhancementOutputReady(target)) return AwaitOutput(mode);
                _enhancementVerified = true;
            }
            return new(mode, true, mode == "amd"
                ? $"AMD VideoSR 1.1 已启用 · {target.Width} × {target.Height}"
                : "轻度锐化已启用 · GPU");
        }
        catch (InvalidOperationException error)
        {
            // An unsuccessful AMF graph can stall playback even when 'vf add'
            // succeeded. Remove it and do not retry until a mode or file change.
            try
            {
                RemoveEnhancement();
                _enhancementFailure = $"已回退原画质 · {error.Message}";
            }
            catch (InvalidOperationException)
            {
                _enhancementFailure = "无法撤销增强，请重新打开视频";
            }
            return new(mode, false, _enhancementFailure);
        }
    }
}
