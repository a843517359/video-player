using LocalPlayer.Playback;
using LocalPlayer.Subtitles;

List<(string Name, Action Run)> tests =
[
    ("External and embedded tracks share one language priority", () =>
    {
        var options = new SubtitleDiscoverySettings { LanguagePriority = ["ja", "en", "zh-Hans"] };
        var en = new SubtitleCandidate(@"C:\Film.en.srt", "Film.en.srt", "en", 1002);
        SubtitleTrack[] tracks = [new(1, "Chinese", "zh-CN", false), External(2, en.Path), new(3, "Japanese", "jpn", false)];
        var auto = SubtitleTrackPolicy.Choose(tracks, [en], options, false, null, null, null, null);
        Equal(3L, auto.Primary);
        var second = SubtitleTrackPolicy.Choose(tracks, [en], options, false, null, null, null, 3);
        Equal(new SubtitleSelection(2, 3, false, false), second);
        var manual = SubtitleTrackPolicy.Choose(tracks, [en], options, false, null, 1, en.Path, null);
        Equal(new SubtitleSelection(1, 2, false, false), manual);
    }),
    ("Same-language sidecar wins and explicit off survives a rescan", () =>
    {
        var options = new SubtitleDiscoverySettings { LanguagePriority = ["en"] };
        var en = new SubtitleCandidate(@"C:\Film.en.srt", "Film.en.srt", "en", 2);
        SubtitleTrack[] tracks = [new(1, "English", "eng", false), External(4, en.Path)];
        var auto = SubtitleTrackPolicy.Choose(tracks, [en], options, false, null, null, null, null);
        Equal(4L, auto.Primary);
        var off = SubtitleTrackPolicy.Choose(tracks, [en], options, true, null, null, en.Path, null);
        Equal(new SubtitleSelection(-1, 4, false, false), off);
        var missing = SubtitleTrackPolicy.Choose(tracks, [en], options, false, @"C:\Missing.srt", null, null, 9);
        Equal(new SubtitleSelection(4, -1, true, true), missing);
    }),
    ("No video has a distinct initial state", () =>
    {
        var view = ActiveSubtitlePresentation.Create(null, null);
        Equal("未打开视频", view.State);
        Inactive(view);
    }),
    ("Loading hides the previous video's active subtitle", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, External(1, @"C:\Old\Film.chs.srt")), @"C:\New\Film.mkv", true);
        Equal("正在加载", view.State);
        Inactive(view);
    }),
    ("A video with no snapshot waits for the player", () =>
    {
        var view = ActiveSubtitlePresentation.Create(null, @"C:\Film.mkv");
        Equal("正在确认字幕…", view.State);
        Inactive(view);
    }),
    ("An empty snapshot reports no discovered subtitle", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(-1), @"C:\Film.mkv");
        Equal("未发现字幕", view.State);
        Inactive(view);
    }),
    ("Disabling a subtitle remains distinct from no tracks", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(-1, External(1, @"C:\Film.en.srt")), @"C:\Film.mkv");
        Equal("字幕已关闭", view.State);
        Inactive(view);
    }),
    ("An id arriving before the track list never reports closed", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(7), @"C:\Film.mkv");
        Equal("正在确认字幕…", view.State);
        Contains("#7", view.Details);
        Inactive(view);
    }),
    ("A switched id never displays the previous track", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(9, External(3, @"C:\Film.zh.srt")), @"C:\Film.mkv");
        Equal("正在确认字幕…", view.State);
        Inactive(view);
    }),
    ("External filename wins over a generic or misleading track title", () =>
    {
        var track = new SubtitleTrack(3, "Chinese", "en", true, @"C:\电影\长片名.zh-CN.ass");
        var view = ActiveSubtitlePresentation.Create(Snapshot(3, track), @"C:\电影\长片名.mkv");
        Equal("长片名.zh-CN.ass", view.Title);
        Equal(track.ExternalPath, view.FullPath);
        True(view.IsActive);
        Contains("外置字幕", view.Details);
        Contains("简体中文", view.Details);
        Contains("#3", view.Details);
    }),
    ("Same filenames in different folders are selected strictly by player id", () =>
    {
        var first = External(2, @"C:\A\Film.en.srt");
        var second = External(5, @"D:\B\Film.en.srt");
        var view = ActiveSubtitlePresentation.Create(Snapshot(5, first, second), @"C:\A\Film.mkv");
        Equal(second.ExternalPath, view.FullPath);
        Contains("#5", view.Details);
    }),
    ("Embedded tracks retain their descriptive title and metadata language", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(4, new SubtitleTrack(4, "Director commentary", "eng", false)), @"C:\Film.mkv");
        Equal("Director commentary", view.Title);
        Equal("", view.FullPath);
        Contains("内嵌字幕", view.Details);
        Contains("英语", view.Details);
    }),
    ("An unnamed embedded track is identified by its id", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(12, new SubtitleTrack(12, " ", "jpn", false)), @"C:\Film.mkv");
        Equal("内嵌字幕 #12", view.Title);
        Contains("日语", view.Details);
    }),
    ("Subtitle suffix takes precedence over conflicting language metadata", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, new SubtitleTrack(1, "English", "eng", true, @"C:\Film.zh-Hant.srt")), @"C:\Film.mkv");
        Contains("繁体中文", view.Details);
        True(!view.Details.Contains("英语"));
    }),
    ("A language-like video basename is not a subtitle language suffix", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, External(1, @"C:\Film.en.srt")), @"C:\Film.en.mkv");
        Contains("语言未标注", view.Details);
    }),
    ("Bilingual suffix preserves both friendly language names", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, External(1, @"C:\Film.chs.eng.ass")), @"C:\Film.mkv");
        Contains("简体中文 / 英语", view.Details);
    }),
    ("Unknown metadata is labelled explicitly instead of shown as a raw code", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, new SubtitleTrack(1, "Main", "xyz", false)), @"C:\Film.mkv");
        Contains("语言未标注", view.Details);
        True(!view.Details.Contains("xyz"));
    }),
    ("Manually loaded unrelated filenames can still declare their language", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, External(1, @"D:\Subs\Alternate.en-US.forced.srt")), @"C:\Film.mkv");
        Contains("英语", view.Details);
        Equal("Alternate.en-US.forced.srt", view.Title);
    }),
    ("File URIs display a decoded filename while preserving provenance", () =>
    {
        const string uri = "file:///C:/Subs/Film%20Title.zh-CN.srt";
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, External(1, uri)), @"C:\Film Title.mkv");
        Equal("Film Title.zh-CN.srt", view.Title);
        Equal(uri, view.FullPath);
        Contains("简体中文", view.Details);
    }),
    ("A missing external path falls back to the track title and language", () =>
    {
        var view = ActiveSubtitlePresentation.Create(Snapshot(1, new SubtitleTrack(1, "External captions", "deu", true)), @"C:\Film.mkv");
        Equal("External captions", view.Title);
        Contains("外置字幕 · 德语", view.Details);
    }),
];

int failed = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {name}: {error.Message}"); }
}
Console.WriteLine($"{tests.Count - failed}/{tests.Count} presentation tests passed.");
return failed == 0 ? 0 : 1;

static PlayerSnapshot Snapshot(long selectedId, params SubtitleTrack[] tracks) =>
    new(false, 0, 10, 100, 1, "no", tracks, selectedId);
static SubtitleTrack External(long id, string path) => new(id, "Subtitles", "und", true, path);
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected '{expected}', got '{actual}'.");
}
static void Contains(string expected, string actual)
{
    if (!actual.Contains(expected, StringComparison.Ordinal))
        throw new Exception($"Expected '{actual}' to contain '{expected}'.");
}
static void True(bool value) { if (!value) throw new Exception("Condition was false."); }
static void Inactive(ActiveSubtitlePresentation view)
{
    True(!view.IsActive);
    Equal("", view.FullPath);
}
