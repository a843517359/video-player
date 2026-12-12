namespace LocalPlayer.Subtitles;

public sealed record SubtitleDiscoverySettings
{
    public bool SearchSubsDirectory { get; init; }
    public string[] AdditionalDirectories { get; init; } = [];
    public string[] LanguagePriority { get; init; } = ["zh-Hans", "zh", "zh-Hant", "und", "en"];
    public string TextEncoding { get; init; } = "auto";

    public SubtitleDiscoverySettings Normalize()
    {
        string[] languages = (LanguagePriority ?? [])
            .Select(SubtitleDiscoveryOptions.NormalizeLanguage).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToArray();
        if (languages.Length == 0)
            languages = ["zh-Hans", "zh", "zh-Hant", "und", "en"];
        string[] directories = (AdditionalDirectories ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim().Trim('"'))
            .Where(path => path.Length is > 0 and <= 32767 && !path.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        string encoding = TextEncoding?.Trim().ToLowerInvariant() ?? "auto";
        if (!SubtitleDiscoveryOptions.Encodings.Any(option => option.Id == encoding))
            encoding = "auto";
        return this with { LanguagePriority = languages, AdditionalDirectories = directories, TextEncoding = encoding };
    }

    public static SubtitleDiscoverySettings FromPreferredLanguage(string? language)
    {
        string preferred = SubtitleDiscoveryOptions.NormalizeLanguage(language) ?? "zh-Hans";
        return new SubtitleDiscoverySettings
        {
            LanguagePriority = new[] { preferred, "zh", "zh-Hans", "zh-Hant", "und", "en" }
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }
}

public sealed record SubtitlePreferenceOption(string Id, string Name);

public static class SubtitleDiscoveryOptions
{
    public static IReadOnlyList<SubtitlePreferenceOption> Languages { get; } = Array.AsReadOnly(new[]
    {
        new SubtitlePreferenceOption("zh-Hans", "简体中文"), new("zh", "中文（未区分简繁）"),
        new("zh-Hant", "繁体中文"), new("und", "语言未标注"), new("en", "英语"),
        new("ja", "日语"), new("ko", "韩语"), new("fr", "法语"), new("de", "德语"),
        new("es", "西班牙语"), new("it", "意大利语"), new("ru", "俄语"), new("pt", "葡萄牙语"),
        new("ar", "阿拉伯语"), new("th", "泰语"), new("vi", "越南语"), new("id", "印度尼西亚语"),
        new("ms", "马来语"), new("tr", "土耳其语"), new("nl", "荷兰语"), new("pl", "波兰语"), new("uk", "乌克兰语"),
    });

    public static IReadOnlyList<SubtitlePreferenceOption> Encodings { get; } = Array.AsReadOnly(new[]
    {
        new SubtitlePreferenceOption("auto", "自动检测"), new("utf-8", "UTF-8"),
        new("gb18030", "GB18030 / GBK"), new("utf-16", "UTF-16"), new("big5", "Big5（繁体中文）"),
        new("shift_jis", "Shift-JIS（日文）"), new("windows-1252", "Windows-1252（西欧）"),
    });

    public static string? NormalizeLanguage(string? language)
    {
        string value = language?.Trim().Replace('_', '-').ToLowerInvariant() ?? "";
        string canonical = value switch
        {
            "chs" or "zh-cn" or "zh-sg" or "zh-hans" or "简体中文" or "简体" => "zh-Hans",
            "cht" or "zh-tw" or "zh-hk" or "zh-hant" or "繁体中文" or "繁體中文" or "繁体" => "zh-Hant",
            "zho" or "chi" or "中文" => "zh", "eng" or "english" => "en", "jpn" or "jp" => "ja",
            "kor" or "kr" => "ko", "fra" or "fre" => "fr", "deu" or "ger" => "de", "spa" => "es",
            "ita" => "it", "rus" => "ru", "por" => "pt", "ara" => "ar", "tha" => "th", "vie" => "vi",
            "ind" => "id", "msa" or "may" => "ms", "tur" => "tr", "nld" or "dut" => "nl",
            "pol" => "pl", "ukr" => "uk", _ => value,
        };
        string? recognized = Languages.FirstOrDefault(option => option.Id.Equals(canonical, StringComparison.OrdinalIgnoreCase))?.Id;
        if (recognized is not null) return recognized;
        string primary = value.Split('-')[0];
        return value.Contains('-') ? Languages.FirstOrDefault(option => option.Id == primary)?.Id : null;
    }
}
