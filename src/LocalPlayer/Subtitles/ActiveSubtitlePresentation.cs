using LocalPlayer.Playback;

namespace LocalPlayer.Subtitles;

/// <summary>Describes the subtitle mpv currently selects, independently of discovery or UI selection.</summary>
public sealed record ActiveSubtitlePresentation(
    string State,
    string Title,
    string Details,
    string FullPath,
    bool IsActive)
{
    private static readonly char[] Separators = ['.', '_', '-', '+', ' ', '\t', '[', ']', '(', ')'];

    private static readonly Dictionary<string, string> LanguageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "zh", ["zho"] = "zh", ["chi"] = "zh", ["chinese"] = "zh", ["中文"] = "zh",
        ["chs"] = "zh-Hans", ["hans"] = "zh-Hans", ["cn"] = "zh-Hans", ["sg"] = "zh-Hans",
        ["zhcn"] = "zh-Hans", ["zhhans"] = "zh-Hans", ["sc"] = "zh-Hans",
        ["简"] = "zh-Hans", ["简体"] = "zh-Hans", ["简中"] = "zh-Hans", ["简体中文"] = "zh-Hans",
        ["cht"] = "zh-Hant", ["hant"] = "zh-Hant", ["tw"] = "zh-Hant", ["hk"] = "zh-Hant",
        ["zhtw"] = "zh-Hant", ["zhhk"] = "zh-Hant", ["zhhant"] = "zh-Hant", ["tc"] = "zh-Hant",
        ["繁"] = "zh-Hant", ["繁体"] = "zh-Hant", ["繁中"] = "zh-Hant", ["繁体中文"] = "zh-Hant",
        ["繁體"] = "zh-Hant", ["繁體中文"] = "zh-Hant",
        ["en"] = "en", ["eng"] = "en", ["english"] = "en", ["英文"] = "en", ["英语"] = "en",
        ["ja"] = "ja", ["jp"] = "ja", ["jpn"] = "ja", ["日文"] = "ja", ["日语"] = "ja",
        ["ko"] = "ko", ["kr"] = "ko", ["kor"] = "ko", ["韩文"] = "ko", ["韩语"] = "ko",
        ["fr"] = "fr", ["fra"] = "fr", ["fre"] = "fr", ["de"] = "de", ["deu"] = "de", ["ger"] = "de",
        ["es"] = "es", ["spa"] = "es", ["it"] = "it", ["ita"] = "it", ["ru"] = "ru", ["rus"] = "ru",
        ["pt"] = "pt", ["por"] = "pt", ["ar"] = "ar", ["ara"] = "ar", ["th"] = "th", ["tha"] = "th",
        ["vi"] = "vi", ["vie"] = "vi", ["id"] = "id", ["ind"] = "id", ["ms"] = "ms", ["msa"] = "ms",
        ["may"] = "ms", ["tr"] = "tr", ["tur"] = "tr", ["nl"] = "nl", ["nld"] = "nl", ["dut"] = "nl",
        ["pl"] = "pl", ["pol"] = "pl", ["uk"] = "uk", ["ukr"] = "uk",
    };

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "中文", ["zh-Hans"] = "简体中文", ["zh-Hant"] = "繁体中文",
        ["en"] = "英语", ["ja"] = "日语", ["ko"] = "韩语", ["fr"] = "法语", ["de"] = "德语",
        ["es"] = "西班牙语", ["it"] = "意大利语", ["ru"] = "俄语", ["pt"] = "葡萄牙语",
        ["ar"] = "阿拉伯语", ["th"] = "泰语", ["vi"] = "越南语", ["id"] = "印度尼西亚语",
        ["ms"] = "马来语", ["tr"] = "土耳其语", ["nl"] = "荷兰语", ["pl"] = "波兰语", ["uk"] = "乌克兰语",
    };

    public static ActiveSubtitlePresentation Create(PlayerSnapshot? snapshot, string? videoPath, bool isLoading = false)
    {
        if (isLoading)
            return Inactive("正在加载", "正在加载视频与字幕…");

        if (snapshot is null)
        {
            return string.IsNullOrWhiteSpace(videoPath)
                ? Inactive("未打开视频", "打开视频后会显示当前字幕和来源。")
                : Inactive("正在确认字幕…", "等待播放器返回当前字幕轨道。");
        }

        if (snapshot.SelectedSubtitleId > 0)
        {
            SubtitleTrack? selected = snapshot.SubtitleTracks.FirstOrDefault(track => track.Id == snapshot.SelectedSubtitleId);
            if (selected is null)
                return Inactive("正在确认字幕…", $"正在同步字幕轨道 · 轨道 #{snapshot.SelectedSubtitleId}");

            string language = ResolveLanguage(selected, videoPath);
            return new("正在显示", TrackTitle(selected),
                $"{(selected.IsExternal ? "外置字幕" : "内嵌字幕")} · {language} · 轨道 #{selected.Id}",
                selected.IsExternal ? selected.ExternalPath ?? "" : "", true);
        }

        return snapshot.SubtitleTracks.Count > 0
            ? Inactive("字幕已关闭", "可从字幕列表选择一条字幕。")
            : Inactive("未发现字幕", "当前视频尚无可用字幕轨道。");
    }

    internal static string TrackTitle(SubtitleTrack track)
    {
        string fileName = FileName(track.ExternalPath);
        string title = track.IsExternal && fileName.Length > 0 ? fileName : track.Title?.Trim() ?? "";
        return title.Length > 0 ? title : $"{(track.IsExternal ? "外置字幕" : "内嵌字幕")} #{track.Id}";
    }

    private static ActiveSubtitlePresentation Inactive(string state, string details) =>
        new(state, state, details, "", false);

    private static string ResolveLanguage(SubtitleTrack track, string? videoPath)
    {
        List<string> languages = [];
        if (track.IsExternal)
        {
            string subtitleStem = Stem(FileName(track.ExternalPath));
            string videoStem = Stem(FileName(videoPath));
            if (videoStem.Length > 0 && subtitleStem.StartsWith(videoStem, StringComparison.OrdinalIgnoreCase)
                && (subtitleStem.Length == videoStem.Length || Separators.Contains(subtitleStem[videoStem.Length])))
            {
                // Only the suffix describes language. A video named Film.en.mkv
                // must not make its exact-name Film.en.srt appear to be English.
                AddLanguages(subtitleStem[videoStem.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries), languages);
            }
            else
            {
                // Manually loaded subtitles may have a different basename;
                // inspect their trailing language/qualifier tokens only.
                string[] tokens = subtitleStem.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                List<string> suffix = [];
                for (int index = tokens.Length - 1; index >= 0; index--)
                {
                    string token = tokens[index];
                    if (!LanguageAliases.ContainsKey(token) && !IsQualifier(token))
                        break;
                    suffix.Insert(0, token);
                }
                AddLanguages(suffix, languages);
            }
        }

        if (languages.Count == 0)
        {
            string language = track.Language?.Trim() ?? "";
            string compact = language.Replace("-", "").Replace("_", "");
            if (LanguageAliases.TryGetValue(compact, out string? exact))
                languages.Add(exact);
            else
            {
                string primary = language.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (LanguageAliases.TryGetValue(primary, out string? normalized))
                    languages.Add(normalized);
            }
        }

        return languages.Count == 0 ? "语言未标注" : string.Join(" / ", languages.Select(language => LanguageNames[language]));
    }

    private static void AddLanguages(IEnumerable<string> tokens, List<string> languages)
    {
        foreach (string token in tokens)
        {
            if (token is "中英" or "中英双语" or "中英雙語")
            {
                AddLanguage("zh", languages);
                AddLanguage("en", languages);
            }
            else if (LanguageAliases.TryGetValue(token, out string? language))
                AddLanguage(language, languages);
        }
    }

    private static void AddLanguage(string language, List<string> languages)
    {
        if (language == "zh" && languages.Any(value => value.StartsWith("zh-", StringComparison.Ordinal)))
            return;
        if (language.StartsWith("zh-", StringComparison.Ordinal))
            languages.Remove("zh");
        if (!languages.Contains(language))
            languages.Add(language);
    }

    private static bool IsQualifier(string token) => token.ToLowerInvariant() is
        "forced" or "sdh" or "cc" or "bilingual" or "dual" or "default" or
        "us" or "gb" or "au" or "ca" or "nz" or "br" or "419" or "mx" or "at" or "ch" or
        "强制" or "双语" or "雙語" or "中英" or "中英双语" or "中英雙語";

    private static string FileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        if (Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            path = uri.LocalPath;
        path = path.Replace('\\', '/');
        return path[(path.LastIndexOf('/') + 1)..];
    }

    private static string Stem(string name)
    {
        int extension = name.LastIndexOf('.');
        return extension > 0 ? name[..extension] : name;
    }
}
