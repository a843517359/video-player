using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LocalPlayer.Subtitles;

/// <summary>A local subtitle track. Lower ranks are preferred.</summary>
public sealed record SubtitleCandidate(string Path, string DisplayName, string Language, int Rank);

/// <summary>Finds subtitles belonging to one video without fuzzy filename matching.</summary>
public static class SubtitleMatcher
{
    private static readonly Dictionary<string, int> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".ass"] = 0, [".ssa"] = 1, [".srt"] = 2, [".vtt"] = 3, [".idx"] = 4, [".sup"] = 5,
    };

    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "zh", ["zho"] = "zh", ["chi"] = "zh", ["中文"] = "zh", ["Chinese"] = "zh",
        ["chs"] = "zh-Hans", ["hans"] = "zh-Hans", ["cn"] = "zh-Hans", ["sg"] = "zh-Hans",
        ["zhcn"] = "zh-Hans", ["zhhans"] = "zh-Hans", ["sc"] = "zh-Hans",
        ["简"] = "zh-Hans", ["简体"] = "zh-Hans", ["简中"] = "zh-Hans", ["简体中文"] = "zh-Hans",
        ["cht"] = "zh-Hant", ["hant"] = "zh-Hant", ["tw"] = "zh-Hant", ["hk"] = "zh-Hant",
        ["zhtw"] = "zh-Hant", ["zhhk"] = "zh-Hant", ["zhhant"] = "zh-Hant", ["tc"] = "zh-Hant",
        ["繁"] = "zh-Hant", ["繁体"] = "zh-Hant", ["繁中"] = "zh-Hant", ["繁体中文"] = "zh-Hant",
        ["繁體"] = "zh-Hant", ["繁體中文"] = "zh-Hant",
        ["en"] = "en", ["eng"] = "en", ["English"] = "en", ["英文"] = "en", ["英语"] = "en",
        ["ja"] = "ja", ["jp"] = "ja", ["jpn"] = "ja", ["日文"] = "ja", ["日语"] = "ja",
        ["ko"] = "ko", ["kr"] = "ko", ["kor"] = "ko", ["韩文"] = "ko", ["韩语"] = "ko",
        ["fr"] = "fr", ["fra"] = "fr", ["fre"] = "fr",
        ["de"] = "de", ["deu"] = "de", ["ger"] = "de",
        ["es"] = "es", ["spa"] = "es", ["it"] = "it", ["ita"] = "it",
        ["ru"] = "ru", ["rus"] = "ru", ["pt"] = "pt", ["por"] = "pt",
        ["ar"] = "ar", ["ara"] = "ar", ["th"] = "th", ["tha"] = "th",
        ["vi"] = "vi", ["vie"] = "vi", ["id"] = "id", ["ind"] = "id",
        ["ms"] = "ms", ["msa"] = "ms", ["may"] = "ms", ["tr"] = "tr", ["tur"] = "tr",
        ["nl"] = "nl", ["nld"] = "nl", ["dut"] = "nl", ["pl"] = "pl", ["pol"] = "pl",
        ["uk"] = "uk", ["ukr"] = "uk",
    };

    private static readonly char[] Separators = ['.', '_', '-', '+', ' ', '\t', '[', ']', '(', ')'];

    public static IReadOnlyList<SubtitleCandidate> Find(string videoPath, string preferredLanguage = "zh-Hans")
        => FindCore(videoPath, GetSearchDirectories(videoPath, new()),
            language => LanguageRank(language, NormalizePreferredLanguage(preferredLanguage)));

    public static IReadOnlyList<SubtitleCandidate> Find(string videoPath, SubtitleDiscoverySettings settings)
    {
        settings = (settings ?? new()).Normalize();
        string[] priorities = settings.LanguagePriority;
        return FindCore(videoPath, GetSearchDirectories(videoPath, settings), language =>
        {
            int index = Array.FindIndex(priorities, preferred => preferred.Equals(language, StringComparison.OrdinalIgnoreCase));
            return index >= 0 ? index : priorities.Length;
        });
    }

    /// <summary>Ordered, distinct directories, including missing ones so the watcher can detect their creation.</summary>
    public static IReadOnlyList<string> GetSearchDirectories(string videoPath, SubtitleDiscoverySettings settings)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            return [];
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(videoPath));
            if (string.IsNullOrEmpty(directory))
                return [];
            settings = (settings ?? new()).Normalize();
            List<string> directories = [directory];
            if (settings.SearchSubsDirectory)
                directories.Add(Path.Combine(directory, "Subs"));
            foreach (string configured in settings.AdditionalDirectories)
            {
                try
                {
                    // Reject drive-relative paths such as C:Subs; their location
                    // otherwise depends on the process's per-drive working directory.
                    if (Path.IsPathRooted(configured) && !Path.IsPathFullyQualified(configured))
                        continue;
                    directories.Add(Path.GetFullPath(configured, directory));
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            return directories.Select(Path.TrimEndingDirectorySeparator)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return [];
        }
    }

    private static IReadOnlyList<SubtitleCandidate> FindCore(string videoPath, IReadOnlyList<string> directories,
        Func<string, int> languageRank)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return [];
        try
        {
            string videoStem = Path.GetFileNameWithoutExtension(videoPath);
            if (string.IsNullOrEmpty(videoStem)) return [];
            List<(SubtitleCandidate Candidate, int Directory)> candidates = [];
            for (int index = 0; index < directories.Count; index++)
            {
                try
                {
                    foreach (string path in Directory.EnumerateFiles(directories[index], "*", SearchOption.TopDirectoryOnly))
                        if (TryDescribe(path, videoStem, languageRank, true, out SubtitleCandidate? candidate))
                            candidates.Add((candidate!, index));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            return candidates
                .OrderBy(item => item.Candidate.Rank).ThenBy(item => item.Directory)
                .ThenBy(item => Path.GetFileName(item.Candidate.Path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => Path.GetFileName(item.Candidate.Path), StringComparer.Ordinal)
                .Select(item => item.Candidate)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Missing or inaccessible directories should not stop video playback.
            return [];
        }
    }

    /// <summary>Returns an IDX file's companion SUB path, including the expected path if it has not arrived yet.</summary>
    public static string? GetCompanion(string path) =>
        Path.GetExtension(path).Equals(".idx", StringComparison.OrdinalIgnoreCase) ? Sibling(path, ".sub") : null;

    /// <summary>Canonicalizes manual/drop input; a VobSub pair is loaded through its IDX exactly once.</summary>
    public static string? ResolveLoadPath(string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string extension = Path.GetExtension(fullPath);
            if (extension.Equals(".sub", StringComparison.OrdinalIgnoreCase))
                fullPath = Sibling(fullPath, ".idx");
            if (!Extensions.ContainsKey(Path.GetExtension(fullPath)) || !File.Exists(fullPath)) return null;
            return GetCompanion(fullPath) is { } companion && !File.Exists(companion) ? null : fullPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool IsCandidate(string subtitlePath, string videoPath)
    {
        // A companion arriving, changing, or disappearing must also rescan its
        // IDX, even when the pair is currently incomplete or the file is gone.
        if (Path.GetExtension(subtitlePath).Equals(".sub", StringComparison.OrdinalIgnoreCase))
            subtitlePath = Path.ChangeExtension(subtitlePath, ".idx");
        return TryDescribe(subtitlePath, Path.GetFileNameWithoutExtension(videoPath),
            language => LanguageRank(language, "zh-Hans"), false, out _);
    }

    private static bool TryDescribe(string path, string videoStem, Func<string, int> languageRank,
        bool requireCompanion, out SubtitleCandidate? candidate)
    {
        candidate = null;
        string extension = System.IO.Path.GetExtension(path);
        if (!Extensions.TryGetValue(extension, out int extensionRank))
            return false;
        if (requireCompanion && GetCompanion(path) is { } companion && !File.Exists(companion))
            return false;

        string stem = System.IO.Path.GetFileNameWithoutExtension(path);
        if (!stem.StartsWith(videoStem, StringComparison.OrdinalIgnoreCase))
            return false;

        HashSet<string> languages = new(StringComparer.OrdinalIgnoreCase);
        bool forced = false;
        bool sdh = false;
        bool bilingual = false;
        if (stem.Length != videoStem.Length)
        {
            string suffix = stem[videoStem.Length..];
            if (!Separators.Contains(suffix[0]))
                return false;

            string[] tokens = suffix.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                return false;

            foreach (string token in tokens)
            {
                if (IsKnownRegion(token, languages))
                    continue;
                else if (Languages.TryGetValue(token, out string? language))
                    languages.Add(language);
                else if (token.Equals("forced", StringComparison.OrdinalIgnoreCase) || token == "强制")
                    forced = true;
                else if (token.Equals("sdh", StringComparison.OrdinalIgnoreCase) || token.Equals("cc", StringComparison.OrdinalIgnoreCase))
                    sdh = true;
                else if (token.Equals("bilingual", StringComparison.OrdinalIgnoreCase) || token.Equals("dual", StringComparison.OrdinalIgnoreCase) || token == "双语" || token == "雙語")
                    bilingual = true;
                else if (token == "中英" || token == "中英双语" || token == "中英雙語")
                {
                    languages.Add("zh");
                    languages.Add("en");
                    bilingual = true;
                }
                else
                    return false;
            }
        }

        // A script or region qualifier refines a generic Chinese language token.
        if (languages.Contains("zh-Hans") || languages.Contains("zh-Hant"))
            languages.Remove("zh");

        string selectedLanguage = languages.Count == 0 ? "und" : languages
            .OrderBy(languageRank)
            .ThenBy(language => language, StringComparer.Ordinal)
            .First();
        bilingual |= languages.Count > 1;
        int rank = languageRank(selectedLanguage) * 1000
            + (forced ? 200 : 0) + (sdh ? 100 : 0) + (bilingual ? 10 : 0) + extensionRank;

        candidate = new SubtitleCandidate(path, System.IO.Path.GetFileName(path), selectedLanguage, rank);
        return true;
    }

    private static string Sibling(string path, string extension)
    {
        string expected = Path.ChangeExtension(path, extension);
        if (File.Exists(expected)) return expected;
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                return Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(file => Path.GetFileName(file).Equals(Path.GetFileName(expected), StringComparison.OrdinalIgnoreCase)) ?? expected;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return expected;
    }

    private static int LanguageRank(string language, string preferred)
    {
        if (language.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (language == "zh")
            return 1;
        if (language.StartsWith("zh-", StringComparison.Ordinal))
            return 2;
        if (language == "und")
            return 3;
        return language == "en" ? 4 : 5;
    }

    private static string NormalizePreferredLanguage(string preferred)
    {
        string compact = (preferred ?? "").Replace("-", "").Replace("_", "");
        if (Languages.TryGetValue(compact, out string? normalized))
            return normalized;
        string primary = (preferred ?? "").Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (Languages.TryGetValue(primary, out normalized))
            return normalized;
        return "zh-Hans";
    }

    private static bool IsKnownRegion(string token, HashSet<string> languages)
    {
        string region = token.ToLowerInvariant();
        return (languages.Contains("en") && region is "us" or "gb" or "au" or "ca" or "nz")
            || (languages.Contains("pt") && region is "br")
            || (languages.Contains("fr") && region is "ca")
            || (languages.Contains("es") && region is "mx" or "ar" or "419")
            || (languages.Contains("de") && region is "at" or "ch");
    }
}
