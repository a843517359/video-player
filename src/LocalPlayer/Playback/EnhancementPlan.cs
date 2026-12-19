using System.Text.Json;

namespace LocalPlayer.Playback;

// Always derive dimensions from the decoder, not the already scaled filter output.
internal readonly record struct EnhancementPlan(string Mode, int Width, int Height, string Reason)
{
    public static EnhancementPlan Skip(string reason) => new("off", 0, 0, reason);

    public static EnhancementPlan Resolve(string mode, bool amd, string decoder, JsonElement source,
        int viewportWidth, int viewportHeight)
    {
        static string? Text(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static int Int(JsonElement obj, string key, int fallback = 0) =>
            obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
                ? n : fallback;

        if (mode is not ("sharpen" or "amd")) return Skip("画面增强已关闭");
        if (source.ValueKind != JsonValueKind.Object || Int(source, "w") <= 0 || Int(source, "h") <= 0)
            return Skip("等待视频画面");
        if (Text(source, "gamma") is not ("bt.1886" or "srgb" or "gamma1.8" or "gamma2.0" or
            "gamma2.2" or "gamma2.4" or "gamma2.6" or "gamma2.8") || Text(source, "primaries") == "bt.2020")
            return Skip("当前色彩格式不适用，保留原画质");
        if (mode == "sharpen") return new("sharpen", 0, 0, "");

        if (!amd) return Skip("未识别到兼容的 AMD 渲染设备");
        if (decoder != "d3d11va" || Text(source, "pixelformat") != "d3d11")
            return Skip("VideoSR 需要 D3D11VA 硬解，当前解码方式不适用");
        if (Text(source, "hw-pixelformat") != "nv12")
            return Skip("VideoSR 仅适用于 8 位 NV12 视频");

        var w = Int(source, "w");
        var h = Int(source, "h");
        if (Int(source, "rotate") != 0 || Int(source, "crop-w", w) != w || Int(source, "crop-h", h) != h ||
            (source.TryGetProperty("par", out var par) && (par.ValueKind != JsonValueKind.Number ||
                !par.TryGetDouble(out var ratio) || Math.Abs(ratio - 1) > 0.001)))
            return Skip("旋转、裁剪或非方形像素视频保留原画质");

        // The RGBA download costs bandwidth. Bound both its size and the upscale ratio.
        int widthLimit = w >= h ? 3840 : 2160;
        int heightLimit = w >= h ? 2160 : 3840;
        double scale = Math.Min(2.0, Math.Min(Math.Min(viewportWidth, widthLimit) / (double)w,
            Math.Min(viewportHeight, heightLimit) / (double)h));
        int width = (int)(w * scale + 1e-6) & ~1;
        int height = (int)(h * scale + 1e-6) & ~1;
        if (width <= w || height <= h) return Skip("当前画面无需放大或已达处理上限");
        return new("amd", width, height, "");
    }
}
