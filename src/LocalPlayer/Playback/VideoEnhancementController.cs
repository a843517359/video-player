using System.IO;

namespace LocalPlayer.Playback;

/// <summary>
/// Manages the optional filter graph for one renderer. The renderer's device
/// survives file changes. Native effects and pending verification do not.
/// </summary>
internal sealed class VideoEnhancementController(IPlaybackControls engine, Action<PlaybackFailure> report,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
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

    internal bool NeedsRefresh => _refreshEnhancement;
    internal void ClearRefresh() => _refreshEnhancement = false;

    internal void ObserveDevice(string? text)
    {
        if (text?.StartsWith("Device ID: ", StringComparison.Ordinal) == true)
            _amdRenderer = text.StartsWith("Device ID: 1002:", StringComparison.OrdinalIgnoreCase);
    }

    internal void ResetRenderer()
    {
        _amdRenderer = false;
        ResetFile();
        ClearRefresh();
    }

    private void RemoveEnhancement()
    {
        if (_installedEnhancement is not { } plan) return;
        try
        {
            if (plan.Mode == "amd")
                engine.CommandCore("vf", "remove", SuperResolutionLabel);
            else
                engine.CommandCore("change-list", "glsl-shaders", "remove", SharpenPath);
        }
        catch (InvalidOperationException)
        {
            // If the graph disappeared on its own, removal is already complete.
            // Restore the original list only when no other filter has changed.
            var option = plan.Mode == "amd" ? "vf" : "glsl-shaders";
            var current = engine.ReadString(option);
            if (current is null || _originalFilterList is null) throw;
            if (current != _originalFilterList)
            {
                if (current != _installedFilterList) throw;
                engine.SetProperty("file-local-options/" + option, _originalFilterList);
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
    internal void ResetFile()
    {
        ForgetInstalledEnhancement();
        _resizeTarget = null;
        _enhancementFailure = null;
        _refreshEnhancement = true;
    }

    internal void Reset(PlaybackSession? session)
    {
        try
        {
            RemoveEnhancement();
            ResetFile();
        }
        catch (InvalidOperationException)
        {
            _enhancementFailure = "无法撤销增强，请重新打开视频";
            _refreshEnhancement = true;
            report(new PlaybackFailure(session, _enhancementFailure) { IsFatal = false });
        }
    }

    internal void Install(EnhancementPlan target)
    {
        var option = target.Mode == "amd" ? "vf" : "glsl-shaders";
        if (_installedEnhancement is null)
        {
            // Back up the native list for this file before editing it in place.
            // The backup survives resizing, toggling and failed remove commands.
            _originalFilterList = engine.ReadString(option) ?? throw new InvalidOperationException("无法读取画面增强设置");
            engine.SetProperty("file-local-options/" + option, _originalFilterList);
        }
        if (target.Mode == "amd")
        {
            // Re-adding a labelled filter replaces it without touching other filters.
            var filter = FormattableString.Invariant(
                $"{SuperResolutionLabel}:lavfi=[sr_amf=w={target.Width}:h={target.Height}:algorithm=sr1-1,hwdownload,format=rgba]");
            engine.CommandCore("vf", "add", filter);
        }
        else
        {
            if (!File.Exists(SharpenPath)) throw new InvalidOperationException("缺少锐化着色器，请检查安装文件");
            engine.CommandCore("change-list", "glsl-shaders", "append", SharpenPath);
        }
        _installedEnhancement = target;
        _installedFilterList = engine.ReadString(option);
        _verificationStarted = _clock.GetTimestamp();
        _enhancementVerified = false;
    }

    private bool EnhancementOutputReady(EnhancementPlan plan)
    {
        if (plan.Mode == "amd")
            return engine.ReadString("video-out-params/pixelformat") == "rgba" &&
                engine.ReadNumber("video-out-params/w") == plan.Width && engine.ReadNumber("video-out-params/h") == plan.Height;

        // Setting glsl-shaders can succeed even if shader compilation fails.
        // The bundled libmpv exposes fresh and redraw only in the complete map.
        return engine.ReadString("vo-passes")?.Contains("LocalPlayer-Sharpen", StringComparison.Ordinal) == true;
    }

    private EnhancementStatus AwaitOutput(string mode)
    {
        if (_enhancementVerified)
        {
            _enhancementVerified = false;
            _verificationStarted = _clock.GetTimestamp();
        }
        if (_clock.GetElapsedTime(_verificationStarted).TotalSeconds >= 2.5)
            throw new InvalidOperationException("未检测到增强输出");
        _refreshEnhancement = true;
        return new(mode, false, "正在验证增强画面");
    }

    // Called under the player gate on the snapshot worker. Never block on a reconfig
    // or seek: the next snapshot verifies the asynchronous native output.
    internal EnhancementStatus Update(PlayerSnapshot snapshot, string mode, bool fileReady)
    {
        _refreshEnhancement = false;
        if (_enhancementFailure is not null) return new(mode, false, _enhancementFailure);
        if (mode == "off") return EnhancementStatus.Off;
        if (!fileReady)
            return new(mode, false, "等待视频画面");

        try
        {
            using var source = engine.ReadJson("video-params");
            if (source is null)
                return _installedEnhancement is null ? new(mode, false, "等待视频画面") : AwaitOutput(mode);
            var target = mode == "amd" && snapshot.UnsupportedHardwareCodec is { } codec
                ? EnhancementPlan.Skip($"{codec} 格式不支持硬解，无法启用 VideoSR")
                : EnhancementPlan.Resolve(mode, _amdRenderer, snapshot.HardwareDecoder, source.RootElement,
                    (int)engine.ReadNumber("osd-width"), (int)engine.ReadNumber("osd-height"));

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
                        _resizeSince = _clock.GetTimestamp();
                    }
                    if (_clock.GetElapsedTime(_resizeSince).TotalMilliseconds < 450)
                    {
                        _refreshEnhancement = true;
                        return new(mode, false, "正在确认 VideoSR 输出尺寸");
                    }
                }
                Install(target);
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
