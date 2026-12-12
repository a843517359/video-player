using LocalPlayer.Subtitles;

List<(string Name, Action Run)> tests =
[
    ("Exact basename matches every supported format", () => WithFolder(folder =>
    {
        Write(folder, "Film.srt", "Film.ass", "Film.ssa", "Film.vtt", "Film.txt", "Other.srt");
        Equal("Film.ass|Film.ssa|Film.srt|Film.vtt", Names(SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv"))));
    })),
    ("Language selection prefers simplified Chinese including bilingual tracks", () => WithFolder(folder =>
    {
        Write(folder, "Film.srt", "Film.en.srt", "Film.cht.srt", "Film.zh.srt", "Film.chs.eng.ass", "Film.zh-CN.srt");
        var matches = SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv"));
        Equal("Film.zh-CN.srt|Film.chs.eng.ass|Film.zh.srt|Film.cht.srt|Film.srt|Film.en.srt", Names(matches));
        Equal("zh-Hans", matches[0].Language);
        Equal("zh-Hans", matches[1].Language);
    })),
    ("Explicit language preference overrides default ranking", () => WithFolder(folder =>
    {
        Write(folder, "Film.chs.srt", "Film.en.srt", "Film.zh-TW.srt");
        string video = Path.Combine(folder, "Film.mkv");
        Equal("Film.en.srt", SubtitleMatcher.Find(video, "eng")[0].DisplayName);
        Equal("Film.zh-TW.srt", SubtitleMatcher.Find(video, "zh-Hant")[0].DisplayName);
    })),
    ("Known language-region tags are accepted without accepting arbitrary regions", () => WithFolder(folder =>
    {
        Write(folder, "Film.en-US.srt", "Film.en-GB.ass", "Film.pt-BR.srt", "Film.en-release.srt", "Film.US.srt");
        var matches = SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv"), "en-US");
        Equal("Film.en-GB.ass|Film.en-US.srt|Film.pt-BR.srt", Names(matches));
        Equal("en", matches[0].Language);
        Write(folder, "Film.es-AR.srt");
        Equal("es", SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv"), "es")[0].Language);
    })),
    ("Unicode paths and Chinese suffixes work", () => WithFolder(folder =>
    {
        string chineseDirectory = Path.Combine(folder, "电影与字幕");
        Directory.CreateDirectory(chineseDirectory);
        Write(chineseDirectory, "测试电影.简体中文.ass", "测试电影[繁體中文].srt", "测试电影.中英双语.srt");
        var matches = SubtitleMatcher.Find(Path.Combine(chineseDirectory, "测试电影.mp4"));
        Equal(3, matches.Count);
        Equal("测试电影.简体中文.ass", matches[0].DisplayName);
        True(matches.All(candidate => Path.IsPathFullyQualified(candidate.Path)), "Paths must be absolute.");
    })),
    ("Episode and sequel names never cross-match", () => WithFolder(folder =>
    {
        Write(folder, "Show.S01E01.srt", "Show.S01E01.chs.ass", "Show.S01E02.srt", "Show.S01E010.srt", "Show.S01E01.E02.srt", "Show.S01E01.extra.srt");
        Equal("Show.S01E01.chs.ass|Show.S01E01.srt", Names(SubtitleMatcher.Find(Path.Combine(folder, "Show.S01E01.mkv"))));
        Write(folder, "Movie.srt", "Movie2.srt", "Movie 2.srt", "Movie.E02.srt", "Movie-extra.srt");
        Equal("Movie.srt", Names(SubtitleMatcher.Find(Path.Combine(folder, "Movie.avi"))));
    })),
    ("Suffixes use a whitelist rather than arbitrary prefix matches", () => WithFolder(folder =>
    {
        Write(folder, "Film.1080p.srt", "Film.zh.CN.release.srt", "Film.enE02.srt", "FilmEnglish.srt", "Film..srt", "Film.zh-CN.SDH.srt", "Film[en](forced).vtt");
        Equal("Film.zh-CN.SDH.srt|Film[en](forced).vtt", Names(SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv"))));
    })),
    ("Full subtitles precede SDH and forced subsets", () => WithFolder(folder =>
    {
        Write(folder, "Film.chs.forced.ass", "Film.chs.sdh.ass", "Film.chs.srt");
        Equal("Film.chs.srt|Film.chs.sdh.ass|Film.chs.forced.ass", Names(SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv"))));
    })),
    ("Basename and extension matching ignore case", () => WithFolder(folder =>
    {
        Write(folder, "MOVIE.ZH-cn.SRT", "mOvIe2.SRT");
        Equal("MOVIE.ZH-cn.SRT", Names(SubtitleMatcher.Find(Path.Combine(folder, "movie.MKV"))));
    })),
    ("Language-like text inside the video basename stays part of its identity", () => WithFolder(folder =>
    {
        Write(folder, "Film.en.srt", "Film.en.chs.srt", "Film.srt", "Film.eng.srt");
        Equal("Film.en.chs.srt|Film.en.srt", Names(SubtitleMatcher.Find(Path.Combine(folder, "Film.en.mkv"))));
    })),
    ("Directory scanning is shallow", () => WithFolder(folder =>
    {
        Directory.CreateDirectory(Path.Combine(folder, "Subs"));
        Write(Path.Combine(folder, "Subs"), "Film.srt");
        Equal(0, SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv")).Count);
    })),
    ("Empty and missing paths are harmless", () => WithFolder(folder =>
    {
        Equal(0, SubtitleMatcher.Find(Path.Combine(folder, "Film.mkv")).Count);
        Equal(0, SubtitleMatcher.Find(Path.Combine(folder, "missing", "Film.mkv")).Count);
        Equal(0, SubtitleMatcher.Find("").Count);
    })),
    ("Results are deterministic regardless of discovery order", () => WithFolder(folder =>
    {
        Write(folder, "Film.zh-Hans.srt", "Film.chs.srt", "Film.cn.srt", "Film.zh-CN.srt");
        string video = Path.Combine(folder, "Film.mkv");
        string expected = "Film.chs.srt|Film.cn.srt|Film.zh-CN.srt|Film.zh-Hans.srt";
        Equal(expected, Names(SubtitleMatcher.Find(video)));
        File.Delete(Path.Combine(folder, "Film.chs.srt"));
        Write(folder, "Film.chs.srt");
        Equal(expected, Names(SubtitleMatcher.Find(video)));
    })),
];

int failures = 0;
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {exception.Message}");
    }
}
Console.WriteLine($"{tests.Count - failures}/{tests.Count} subtitle tests passed.");
if (args.Contains("--watcher", StringComparer.OrdinalIgnoreCase))
    failures += await WatcherChecks.RunAsync();
return failures == 0 ? 0 : 1;

static string Names(IReadOnlyList<SubtitleCandidate> candidates) => string.Join('|', candidates.Select(candidate => candidate.DisplayName));
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}
static void True(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
static void Write(string folder, params string[] filenames)
{
    foreach (string filename in filenames)
        File.WriteAllText(Path.Combine(folder, filename), "1\n00:00:00,000 --> 00:00:01,000\nExample\n");
}
static void WithFolder(Action<string> action)
{
    string folder = TestWorkspace.CreateFolder();
    try
    {
        action(folder);
    }
    finally
    {
        Directory.Delete(folder, recursive: true);
    }
}
