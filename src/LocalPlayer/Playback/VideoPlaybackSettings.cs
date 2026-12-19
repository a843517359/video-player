using System.Collections.ObjectModel;

namespace LocalPlayer.Playback;

public sealed record VideoPlaybackSettings
{
    public string DecoderMode { get; init; } = "auto";
    public string QualityPreset { get; init; } = "balanced";
    public string EnhancementMode { get; init; } = "off";

    public VideoPlaybackSettings Normalize()
    {
        var decoder = DecoderMode?.Trim().ToLowerInvariant();
        var quality = QualityPreset?.Trim().ToLowerInvariant();
        var enhancement = EnhancementMode?.Trim().ToLowerInvariant();
        return this with
        {
            DecoderMode = decoder is "auto" or "d3d11va" or "d3d11va-copy" or "no" ? decoder : "auto",
            QualityPreset = quality is "light" or "balanced" or "quality" ? quality : "balanced",
            EnhancementMode = enhancement is "sharpen" or "amd" ? enhancement : "off"
        };
    }
}

public sealed record VideoPlaybackOption(string Id, string Name, string Description);

// mpv's hwdec-codecs list is an eligibility rule, not a list of GPU capabilities.
// A listed codec can still fall back for other reasons, e.g. an unsupported profile.
internal sealed class HardwareCodecList(string? codecs)
{
    private readonly HashSet<string> _allowed = (codecs ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public string? UnsupportedCodec(string requested, string? actual, string? format)
    {
        if (requested == "no" || actual != "no" || _allowed.Count == 0 || _allowed.Contains("all"))
            return null;
        var codec = format?.Trim().ToLowerInvariant();
        if (codec is null or "" or "unknown" or "unavailable" or "none" or "no" || _allowed.Contains(codec))
            return null;
        return codec switch
        {
            "rv10" or "rv20" or "rv30" or "rv40" => $"RealVideo ({codec.ToUpperInvariant()})",
            _ => codec.ToUpperInvariant()
        };
    }
}

public static class VideoPlaybackOptions
{
    public static IReadOnlyList<VideoPlaybackOption> Decoders { get; } = Array.AsReadOnly(new[]
    {
        new VideoPlaybackOption("auto", "自动（推荐）", "优先使用可用的硬件解码，必要时回退到软件解码。"),
        new VideoPlaybackOption("d3d11va", "D3D11VA 硬解", "使用显卡解码，减少 CPU 占用；不支持的格式自动回退。"),
        new VideoPlaybackOption("d3d11va-copy", "D3D11VA 兼容模式", "硬件解码后将画面复制回内存，便于兼容部分显卡和驱动。"),
        new VideoPlaybackOption("no", "软件解码", "由 CPU 解码，适合硬件解码出现异常的影片。")
    });

    public static IReadOnlyList<VideoPlaybackOption> QualityPresets { get; } = Array.AsReadOnly(new[]
    {
        new VideoPlaybackOption("light", "轻量", "使用快速缩放，关闭去色带，优先降低 GPU 负载。"),
        new VideoPlaybackOption("balanced", "均衡（推荐）", "兼顾缩放清晰度和播放性能。"),
        new VideoPlaybackOption("quality", "高画质", "更精细的缩放和适度去色带会增加 GPU 负载，细节可能略柔和。")
    });

    public static IReadOnlyList<VideoPlaybackOption> EnhancementModes { get; } = Array.AsReadOnly(new[]
    {
        new VideoPlaybackOption("off", "关闭（默认）", "仅使用当前画质预设。"),
        new VideoPlaybackOption("sharpen", "轻度锐化（GPU）", "增强 SDR 画面轮廓和纹理，显卡负载较低。"),
        new VideoPlaybackOption("amd", "AMD VideoSR 1.1", "实验性超分，放大时增强细节，显卡负载较高。")
    });

    // Explicit GPU renderer options, supported by the bundled mpv 0.41 build.
    // https://mpv.io/manual/stable/#gpu-renderer-options
    // Decoder selection does not change source quality. These presets only
    // change rendering, and each one writes every key to prevent residual state.
    private static readonly IReadOnlyDictionary<string, string> Light = Create(
        "bilinear", "bilinear", "bilinear", "0", "0", "no", "no", "no", "no", "48", "0");
    private static readonly IReadOnlyDictionary<string, string> Balanced = Create(
        "lanczos", "bilinear", "mitchell", "0", "0", "yes", "no", "yes", "no", "48", "0");
    private static readonly IReadOnlyDictionary<string, string> Quality = Create(
        "ewa_lanczossharp", "spline36", "mitchell", "0.6", "0.5", "yes", "yes", "yes", "yes", "32", "8");

    public static IReadOnlyDictionary<string, string> GetRenderOptions(string preset) =>
        preset?.Trim().ToLowerInvariant() switch
        {
            "light" => Light,
            "quality" => Quality,
            _ => Balanced
        };

    private static IReadOnlyDictionary<string, string> Create(string scale, string chromaScale, string downscale,
        string scaleAntiring, string chromaAntiring, string correctDownscaling, string sigmoidUpscaling, string linearDownscaling,
        string deband, string debandThreshold, string debandGrain) =>
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scale"] = scale,
            ["cscale"] = chromaScale,
            ["dscale"] = downscale,
            ["scale-antiring"] = scaleAntiring,
            ["cscale-antiring"] = chromaAntiring,
            ["dscale-antiring"] = "0",
            ["correct-downscaling"] = correctDownscaling,
            ["sigmoid-upscaling"] = sigmoidUpscaling,
            ["linear-upscaling"] = "no",
            ["linear-downscaling"] = linearDownscaling,
            ["deband"] = deband,
            ["deband-iterations"] = "1",
            ["deband-threshold"] = debandThreshold,
            ["deband-range"] = "16",
            ["deband-grain"] = debandGrain
        });
}
