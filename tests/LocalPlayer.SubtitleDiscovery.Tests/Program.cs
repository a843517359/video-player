using System.Text;
using System.Text.Json;
using LocalPlayer.Subtitles;

List<(string Name, Action Run)> tests =
[
    ("Default discovery stays in the video's own directory", () => Folder(folder =>
    {
        Write(folder, "Film.srt"); Write(Path.Combine(folder, "Subs"), "Film.ass");
        Equal("Film.srt", Names(SubtitleMatcher.Find(Video(folder), new SubtitleDiscoverySettings())));
    })),
    ("Subs discovery is opt in, shallow, and keeps strict episode matching", () => Folder(folder =>
    {
        Write(Path.Combine(folder, "Subs"), "Film.zh-CN.ass", "Film2.srt", "Film.E02.srt", "Unrelated.srt");
        Write(Path.Combine(folder, "Subs", "nested"), "Film.en.srt");
        Equal("Film.zh-CN.ass", Names(SubtitleMatcher.Find(Video(folder), new SubtitleDiscoverySettings { SearchSubsDirectory = true })));
    })),
    ("Relative and absolute configured directories are both searched once", () => Folder(folder =>
    {
        string relative = Path.Combine(folder, "Subtitles");
        string absolute = Path.Combine(folder, "Elsewhere");
        Write(relative, "Film.en.srt"); Write(absolute, "Film.chs.ass");
        var settings = new SubtitleDiscoverySettings { AdditionalDirectories = ["Subtitles", relative, absolute, "."] };
        Equal(3, SubtitleMatcher.GetSearchDirectories(Video(folder), settings).Count);
        Equal("Film.chs.ass|Film.en.srt", Names(SubtitleMatcher.Find(Video(folder), settings)));
    })),
    ("Missing configured directories never prevent local subtitles loading", () => Folder(folder =>
    {
        Write(folder, "Film.srt");
        var settings = new SubtitleDiscoverySettings { SearchSubsDirectory = true, AdditionalDirectories = ["not-created"] };
        Equal(3, SubtitleMatcher.GetSearchDirectories(Video(folder), settings).Count);
        Equal("Film.srt", Names(SubtitleMatcher.Find(Video(folder), settings)));
    })),
    ("Explicit language ordering affects all searched directories", () => Folder(folder =>
    {
        Write(folder, "Film.chs.srt", "Film.srt"); Write(Path.Combine(folder, "Subs"), "Film.en.srt");
        var settings = new SubtitleDiscoverySettings { SearchSubsDirectory = true, LanguagePriority = ["en", "und", "zh-Hans"] };
        Equal("Film.en.srt|Film.srt|Film.chs.srt", Names(SubtitleMatcher.Find(Video(folder), settings)));
    })),
    ("The video's directory wins a tie before optional directories", () => Folder(folder =>
    {
        Write(folder, "Film.en.srt"); Write(Path.Combine(folder, "Subs"), "Film.en.srt");
        var result = SubtitleMatcher.Find(Video(folder), new SubtitleDiscoverySettings { SearchSubsDirectory = true });
        Equal(2, result.Count); Equal(Path.Combine(folder, "Film.en.srt"), result[0].Path);
    })),
    ("VobSub pairs produce only their IDX entry and SUP is independently supported", () => Folder(folder =>
    {
        Write(folder, "Film.chs.idx", "Film.chs.sub", "Film.en.sup");
        Equal("Film.chs.idx|Film.en.sup", Names(SubtitleMatcher.Find(Video(folder))));
    })),
    ("An orphan IDX or SUB is not offered as a loadable subtitle", () => Folder(folder =>
    {
        Write(folder, "Film.idx", "Film.en.sub", "Film.srt");
        Equal("Film.srt", Names(SubtitleMatcher.Find(Video(folder))));
        Equal<string?>(null, SubtitleMatcher.ResolveLoadPath(Path.Combine(folder, "Film.idx")));
        Equal<string?>(null, SubtitleMatcher.ResolveLoadPath(Path.Combine(folder, "Film.en.sub")));
    })),
    ("Manual IDX and companion SUB resolve to exactly the same load path", () => Folder(folder =>
    {
        Write(folder, "Film.idx", "Film.sub", "Film.sup");
        string index = Path.Combine(folder, "Film.idx");
        Equal(index, SubtitleMatcher.ResolveLoadPath(index));
        Equal(index, SubtitleMatcher.ResolveLoadPath(Path.Combine(folder, "Film.sub")));
        Equal(Path.Combine(folder, "Film.sup"), SubtitleMatcher.ResolveLoadPath(Path.Combine(folder, "Film.sup")));
    })),
    ("Companion lookup supports uppercase extensions and missing data paths", () => Folder(folder =>
    {
        Write(folder, "Film.IDX", "Film.SUB");
        string companion = SubtitleMatcher.GetCompanion(Path.Combine(folder, "Film.IDX"))!;
        True(File.Exists(companion));
        Equal(1, SubtitleMatcher.Find(Video(folder)).Count);
        Equal(Path.Combine(folder, "Missing.sub"), SubtitleMatcher.GetCompanion(Path.Combine(folder, "Missing.idx")));
        Equal<string?>(null, SubtitleMatcher.GetCompanion(Path.Combine(folder, "Film.sup")));
    })),
    ("A bitmap subtitle uses the same strict suffix whitelist as text subtitles", () => Folder(folder =>
    {
        Write(folder, "Film2.sup", "Film.E02.idx", "Film.E02.sub", "Film.chs.sup", "Film.1080p.sup");
        Equal("Film.chs.sup", Names(SubtitleMatcher.Find(Video(folder))));
    })),
    ("Invalid and duplicate preference values normalize safely", () =>
    {
        var settings = new SubtitleDiscoverySettings
        {
            LanguagePriority = [" ENG ", "en", "zh_CN", "unsupported", "und"],
            AdditionalDirectories = [" Subs ", "subs", "", "\0bad", "\"D:\\Captions\""], TextEncoding = "BAD-CODEPAGE",
        }.Normalize();
        Equal("en|zh-Hans|und", string.Join('|', settings.LanguagePriority));
        Equal("Subs|D:\\Captions", string.Join('|', settings.AdditionalDirectories)); Equal("auto", settings.TextEncoding);
    }),
    ("Null serialized fields fall back to valid defaults", () =>
    {
        var settings = JsonSerializer.Deserialize<SubtitleDiscoverySettings>("{\"LanguagePriority\":null,\"AdditionalDirectories\":null,\"TextEncoding\":null}")!.Normalize();
        Equal("zh-Hans", settings.LanguagePriority[0]); Equal(0, settings.AdditionalDirectories.Length); Equal("auto", settings.TextEncoding);
        JsonSerializer.Serialize(settings);
    }),
    ("Legacy regional language preferences migrate without losing their primary language", () =>
    {
        Equal("en", SubtitleDiscoverySettings.FromPreferredLanguage("en-US").LanguagePriority[0]);
        Equal("zh-Hant", SubtitleDiscoverySettings.FromPreferredLanguage("zh-TW").LanguagePriority[0]);
        Equal("zh-Hans", SubtitleDiscoverySettings.FromPreferredLanguage(null).LanguagePriority[0]);
    }),
    ("Normalized preferences copy arrays and remember the selected text encoding", () =>
    {
        string[] directories = ["Subs2"]; string[] languages = ["en", "zh-Hans"];
        var settings = new SubtitleDiscoverySettings { AdditionalDirectories = directories, LanguagePriority = languages, TextEncoding = " UTF-16 " }.Normalize();
        directories[0] = "changed"; languages[0] = "changed";
        Equal("Subs2", settings.AdditionalDirectories[0]); Equal("en", settings.LanguagePriority[0]); Equal("utf-16", settings.TextEncoding);
        var restored = JsonSerializer.Deserialize<SubtitleDiscoverySettings>(JsonSerializer.Serialize(settings))!.Normalize();
        Equal("utf-16", restored.TextEncoding); Equal("en|zh-Hans", string.Join('|', restored.LanguagePriority));
    }),
];

int failed = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {name}: {error.Message}"); }
}
Console.WriteLine($"{tests.Count - failed}/{tests.Count} subtitle discovery tests passed.");
if (args.Contains("--watcher"))
{
    try { await WatcherLatencyChecks.RunAsync(); Console.WriteLine("PASS Slow directory isolation, initial writes and idle retry backoff."); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL Watcher latency: {error.Message}"); }
    try { await WatcherIntegration(); Console.WriteLine("PASS Optional directories, companion stability, Stop/reuse, and future folder creation."); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL Expanded watcher: {error.Message}"); }
}
return failed == 0 ? 0 : 1;

static async Task WatcherIntegration()
{
    string folder = TestWorkspace.CreateFolder();
    try
    {
        string configured = Path.Combine(folder, "captions");
        Directory.CreateDirectory(configured);
        using SubtitleDirectoryWatcher watcher = new();
        using SemaphoreSlim changes = new(0);
        watcher.Changed += () => changes.Release();
        watcher.Watch(Video(folder), new SubtitleDiscoverySettings { SearchSubsDirectory = true, AdditionalDirectories = [configured] });
        Write(configured, "Film.idx", "Film.sub");
        await Changed(changes, "A configured directory was not watched.");
        Drain(changes);
        string companion = Path.Combine(configured, "Film.sub");
        await using (FileStream writer = new(companion, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            await writer.WriteAsync(Encoding.UTF8.GetBytes("changing companion")); await writer.FlushAsync();
            True(!await changes.WaitAsync(TimeSpan.FromMilliseconds(1100)));
        }
        await Changed(changes, "Companion-only update was not announced after the writer released it.");
        Drain(changes);
        watcher.Stop();
        Write(configured, "Film.en.srt");
        True(!await changes.WaitAsync(TimeSpan.FromMilliseconds(900)));
        watcher.Watch(Video(folder), new SubtitleDiscoverySettings { SearchSubsDirectory = true });
        Write(Path.Combine(folder, "Subs"), "Film.sup");
        await Changed(changes, "A Subs directory created after Watch was missed.");
        True(SubtitleMatcher.Find(Video(folder), new SubtitleDiscoverySettings { SearchSubsDirectory = true }).Any(item => item.DisplayName == "Film.sup"));
        Drain(changes);
        await File.AppendAllTextAsync(Path.Combine(folder, "Subs", "Film.sup"), "next");
        await Changed(changes, "The newly created Subs directory was not attached for later edits.");
        Drain(changes);
        watcher.Stop();
        watcher.Watch(Video(folder));
        await File.AppendAllTextAsync(Path.Combine(folder, "Subs", "Film.sup"), "disabled");
        True(!await changes.WaitAsync(TimeSpan.FromMilliseconds(900)));
        Write(folder, "Film.srt");
        await Changed(changes, "Stop did not permit reuse of the Changed subscription.");
    }
    finally { Directory.Delete(folder, true); }
}

static void Drain(SemaphoreSlim signal) { while (signal.Wait(0)) { } }
static async Task Changed(SemaphoreSlim signal, string message)
{
    if (!await signal.WaitAsync(TimeSpan.FromSeconds(6))) throw new Exception(message);
}
static string Video(string folder) => Path.Combine(folder, "Film.mkv");
static string Names(IReadOnlyList<SubtitleCandidate> items) => string.Join('|', items.Select(item => item.DisplayName));
static void Folder(Action<string> action)
{
    string folder = TestWorkspace.CreateFolder();
    try { action(folder); } finally { Directory.Delete(folder, true); }
}
static void Write(string folder, params string[] names)
{
    Directory.CreateDirectory(folder);
    foreach (string name in names) File.WriteAllText(Path.Combine(folder, name), "sample");
}
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected '{expected}', got '{actual}'.");
}
static void True(bool condition) { if (!condition) throw new Exception("Condition was false."); }
