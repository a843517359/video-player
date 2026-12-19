using LocalPlayer.Playback;

namespace LocalPlayer.Controllers;

internal sealed record VideoSettingsPresentation(string Badge, string Quality, string Description, string Decoder, string Enhancement)
{
    // Both the compact badge and the dialog must reflect the active decoder,
    // even during preview or after hardware decoding has fallen back.
    public static VideoSettingsPresentation Create(VideoPlaybackSettings options, PlaybackController playback)
    {
        var settings = options.Normalize();
        var snapshot = playback.Snapshot;
        var ended = playback.Phase == PlaybackPhase.Ended;
        var quality = VideoPlaybackOptions.QualityPresets.First(option => option.Id == settings.QualityPreset);
        var requested = VideoPlaybackOptions.Decoders.First(option => option.Id == settings.DecoderMode);
        var qualityName = quality.Name.Replace("（推荐）", "");
        var playing = playback.IsLoaded && !ended && snapshot is not null;
        var unsupported = playing && settings.DecoderMode != "no" ? snapshot?.UnsupportedHardwareCodec : null;
        var actual = ended ? "播放已结束" : !playback.IsLoaded || snapshot is null ? "等待播放" : snapshot.HardwareDecoder switch
        {
            "no" when unsupported is not null => "软件解码（格式不支持硬解）",
            "no" or "" => settings.DecoderMode == "no" ? "软件解码" : "软件解码（硬解未生效）",
            "d3d11va" => "D3D11VA 硬解",
            "d3d11va-copy" => "D3D11VA 兼容硬解",
            var other => "硬解 · " + other
        };
        var selected = settings.EnhancementMode;
        var state = snapshot?.Enhancement;
        var confirmed = playing && state?.RequestedMode == selected && state.Active;
        var status = selected == "off" ? EnhancementStatus.Off.Description
            : !playing ? "画面增强将在播放时检测"
            : selected == "amd" && settings.DecoderMode == "no" ? "未增强 · 已选择软件解码，VideoSR 需要 D3D11VA 直接硬解"
            : state?.RequestedMode != selected ? "正在切换画面增强" : state.Description;
        var badge = selected == "off" || !playing ? "" : confirmed
            ? selected == "amd" ? " · VideoSR" : " · 轻度锐化"
            : " · 未增强";
        var label = qualityName + " · " + actual + badge;
        var details = unsupported is null ? actual
            : selected == "amd" && state?.RequestedMode == "amd" ? "软件解码"
            : $"软件解码 · {unsupported} 格式不支持硬解";
        var description = $"画质：{quality.Name}\n解码选择：{requested.Name}\n实际：{details}\n{status}\n{quality.Description}";
        var decoder = playback.IsLoaded ? "实际解码：" + details : "未打开视频，设置将在播放时生效";
        return new(label, qualityName, description, decoder, status);
    }
}
