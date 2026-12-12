namespace LocalPlayer.Subtitles;

/// <summary>User preferences for text subtitles. ASS design is preserved by default.</summary>
public sealed record SubtitleStyleSettings
{
    public string FontFamily { get; init; } = "Microsoft YaHei";
    public double FontSize { get; init; } = 40;
    public string TextColor { get; init; } = "#FFFFFF";
    public string OutlineColor { get; init; } = "#000000";
    public double OutlineSize { get; init; } = 2;
    public bool BackgroundEnabled { get; init; }
    public string BackgroundColor { get; init; } = "#80000000";
    public double VerticalPosition { get; init; } = 95;
    public bool Bold { get; init; }
    public bool OverrideAssStyles { get; init; }

    public SubtitleStyleSettings Normalize()
    {
        var family = FontFamily?.Trim();
        if (string.IsNullOrWhiteSpace(family) || family.Length > 128 || family.Any(char.IsControl))
            family = "Microsoft YaHei";

        return this with
        {
            FontFamily = family,
            FontSize = NormalizeNumber(FontSize, 40, 8, 144),
            TextColor = NormalizeColor(TextColor, "#FFFFFF"),
            OutlineColor = NormalizeColor(OutlineColor, "#000000"),
            OutlineSize = NormalizeNumber(OutlineSize, 2, 0, 10),
            BackgroundColor = NormalizeColor(BackgroundColor, "#80000000"),
            VerticalPosition = NormalizeNumber(VerticalPosition, 95, 0, 100)
        };
    }

    private static double NormalizeNumber(double value, double fallback, double minimum, double maximum) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;

    private static string NormalizeColor(string? value, string fallback)
    {
        value = value?.Trim();
        return value is { Length: 7 or 9 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit)
            ? value.ToUpperInvariant() : fallback;
    }
}
