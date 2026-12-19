using System.Text.Json;
using LocalPlayer.Infrastructure;
using LocalPlayer.Subtitles;
using LocalPlayer.Playback;

if (args.FirstOrDefault() == "--merge-worker") return PreferencesConcurrencyChecks.Worker(args);

var root = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "tests", "preferences-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
var previousDirectory = Environment.GetEnvironmentVariable("LOCALPLAYER_DATA_DIR");
Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", root);
var path = Path.Combine(root, "preferences.json");
var passed = 0;
try
{
    Check("first launch provides a usable subtitle style", () =>
    {
        var preferences = new PreferencesStore().Value;
        Require(preferences.SubtitleStyle.FontSize == 40 && !preferences.SubtitleStyle.OverrideAssStyles, "Unexpected first-run defaults.");
    });
    Check("old preferences keep history and gain default style", () =>
    {
        File.WriteAllText(path, """{"Volume":32,"Bookmarks":{"C:\\Movies\\Film.mkv":{"Position":72,"SubtitlePath":"C:\\Movies\\Film.chs.srt"}}}""");
        var value = new PreferencesStore().Value;
        Require(value.Volume == 32 && value.Bookmarks["c:\\movies\\film.mkv"].Position == 72, "Migration lost existing playback data.");
        Require(value.SubtitleStyle.TextColor == "#FFFFFF", "Old preferences did not receive default style.");
    });
    Check("all style controls persist across app restart", () =>
    {
        var store = new PreferencesStore();
        var style = new SubtitleStyleSettings
        {
            FontFamily = "SimHei", FontSize = 62, TextColor = "#FFFF33", Bold = true,
            OutlineColor = "#001122", OutlineSize = 4, BackgroundEnabled = true,
            BackgroundColor = "#B0123456", VerticalPosition = 77, OverrideAssStyles = true
        };
        store.Value.SubtitleStyle = style;
        Require(store.Save(), "Saving preferences failed.");
        var reloaded = new PreferencesStore();
        Require(reloaded.Value.SubtitleStyle == style, "Restart did not restore every style field.");
        Require(reloaded.Value.Bookmarks.Count == 1, "Style save lost playback history.");
        Require(!File.Exists(path + ".tmp"), "Atomic save left a temporary preferences file.");
    });
    Check("invalid stored style values recover without losing history", () =>
    {
        File.WriteAllText(path, """{"Volume":41,"SubtitleStyle":{"FontFamily":"","FontSize":-20,"TextColor":"invisible","OutlineSize":999,"VerticalPosition":900}}""");
        var value = new PreferencesStore().Value;
        Require(value.Volume == 41, "Invalid style reset unrelated preferences.");
        Require(value.SubtitleStyle.FontFamily == "Microsoft YaHei" && value.SubtitleStyle.FontSize == 8, "Font validation failed.");
        Require(value.SubtitleStyle.TextColor == "#FFFFFF" && value.SubtitleStyle.OutlineSize == 10 && value.SubtitleStyle.VerticalPosition == 100, "Style range validation failed.");
    });
    Check("null style in existing JSON falls back safely", () =>
    {
        File.WriteAllText(path, """{"Volume":56,"SubtitleStyle":null}""");
        var value = new PreferencesStore().Value;
        Require(value.Volume == 56 && value.SubtitleStyle == new SubtitleStyleSettings(), "Null style broke preference loading.");
    });
    Check("corrupt JSON does not prevent first usable launch", () =>
    {
        File.WriteAllText(path, "{bad json");
        Require(new PreferencesStore().Value.SubtitleStyle.FontSize > 0, "No fallback style after corrupt JSON.");
    });
    Check("style reset survives another restart", () =>
    {
        var store = new PreferencesStore();
        store.Value.SubtitleStyle = new();
        Require(store.Save() && new PreferencesStore().Value.SubtitleStyle == new SubtitleStyleSettings(), "Reset defaults did not persist.");
    });
    Check("dragged overlay position persists without changing subtitle preferences", () =>
    {
        var store = new PreferencesStore();
        var placement = new FullscreenOverlayPlacement { HasCustomPosition = true, X = .15, Y = .32 };
        store.Value.FullscreenOverlayPlacement = placement;
        Require(store.Save(), "Overlay position could not be saved.");
        var restored = new PreferencesStore();
        Require(restored.Value.FullscreenOverlayPlacement == placement, "Overlay position was not restored.");
        Require(restored.Value.SubtitleStyle == store.Value.SubtitleStyle, "Saving overlay position changed subtitle appearance.");
    });
    Check("old or malformed overlay placement falls back to reachable coordinates", () =>
    {
        File.WriteAllText(path, """{"Volume":43,"FullscreenOverlayPlacement":{"HasCustomPosition":true,"X":-40,"Y":200}}""");
        var store = new PreferencesStore();
        Require(store.Value.Volume == 43, "Invalid overlay position discarded unrelated preferences.");
        Require(store.Value.FullscreenOverlayPlacement.X == 0 && store.Value.FullscreenOverlayPlacement.Y == 1, "Out-of-range placement was not clamped.");
        File.WriteAllText(path, """{"Volume":44,"FullscreenOverlayPlacement":null}""");
        Require(new PreferencesStore().Value.FullscreenOverlayPlacement == new FullscreenOverlayPlacement(), "Null placement did not fall back.");
    });
    Check("reset overlay position remains the default after restart", () =>
    {
        var store = new PreferencesStore();
        store.Value.FullscreenOverlayPlacement = new();
        Require(store.Save() && !new PreferencesStore().Value.FullscreenOverlayPlacement.HasCustomPosition, "Reset position did not persist.");
    });
    Check("old preferences receive automatic decoding and balanced rendering", () =>
    {
        File.WriteAllText(path, """{"Volume":29,"AutoNext":false}""");
        var value = new PreferencesStore().Value;
        Require(value.VideoSettings == new VideoPlaybackSettings() && value.Volume == 29 && !value.AutoNext,
            "Default video settings migration changed existing preferences.");
    });
    Check("legacy and malformed enhancement settings default to off without resetting decoder or quality", () =>
    {
        foreach (var field in new[] { "", ",\"EnhancementMode\":null", ",\"EnhancementMode\":\"obsolete\"", ",\"EnhancementMode\":true" })
        {
            File.WriteAllText(path, """{"Volume":48,"VideoSettings":{"DecoderMode":"d3d11va","QualityPreset":"quality" """ + field + "}}");
            var store = new PreferencesStore();
            Require(store.Value.VideoSettings is { DecoderMode: "d3d11va", QualityPreset: "quality", EnhancementMode: "off" }
                && store.Value.Volume == 48, "Enhancement migration changed unrelated preferences.");
            Require(store.Save() && new PreferencesStore().Value.VideoSettings == store.Value.VideoSettings, "Migration failed to persist.");
        }
    });
    Check("every decoder, quality and enhancement combination survives a restart", () =>
    {
        var store = new PreferencesStore();
        foreach (var decoder in VideoPlaybackOptions.Decoders)
        foreach (var quality in VideoPlaybackOptions.QualityPresets)
        foreach (var enhancement in VideoPlaybackOptions.EnhancementModes)
        {
            var selected = new VideoPlaybackSettings { DecoderMode = decoder.Id, QualityPreset = quality.Id, EnhancementMode = enhancement.Id };
            store.Value.VideoSettings = selected;
            Require(store.Save(), "Video settings could not be saved.");
            Require(new PreferencesStore().Value.VideoSettings == selected, "Video preset combination did not survive reload.");
        }
    });
    Check("invalid or null video settings recover without losing volume", () =>
    {
        File.WriteAllText(path, """{"Volume":48,"VideoSettings":{"DecoderMode":"unsupported-device","QualityPreset":"unknown"}}""");
        var store = new PreferencesStore();
        Require(store.Value.Volume == 48 && store.Value.VideoSettings == new VideoPlaybackSettings(), "Invalid video settings did not normalize independently.");
        File.WriteAllText(path, """{"Volume":49,"VideoSettings":null}""");
        Require(new PreferencesStore().Value.Volume == 49 && new PreferencesStore().Value.VideoSettings == new VideoPlaybackSettings(), "Null video settings reset unrelated preferences.");
    });
    Check("video settings preserve subtitle appearance, selection and overlay position", () =>
    {
        var store = new PreferencesStore();
        store.Value.SubtitleStyle = new SubtitleStyleSettings { FontSize = 58, TextColor = "#FFF080" };
        store.Value.FullscreenOverlayPlacement = new FullscreenOverlayPlacement { HasCustomPosition = true, X = .25, Y = .6 };
        store.Value.Bookmarks["C:\\Movies\\Film.mkv"] = new PlaybackBookmark { Position = 47, SubtitlePath = "C:\\Movies\\Film.chs.srt", SubtitleDelay = .4 };
        store.Value.VideoSettings = new VideoPlaybackSettings { DecoderMode = "d3d11va-copy", QualityPreset = "quality", EnhancementMode = "sharpen" };
        Require(store.Save(), "Combined preferences could not be saved.");
        var value = new PreferencesStore().Value;
        Require(value.SubtitleStyle == store.Value.SubtitleStyle && value.FullscreenOverlayPlacement == store.Value.FullscreenOverlayPlacement,
            "Saving a video preset changed subtitle or fullscreen settings.");
        Require(value.Bookmarks["c:\\movies\\film.mkv"].SubtitleDelay == .4 && value.Bookmarks["C:\\Movies\\Film.mkv"].Position == 47,
            "Video settings changed the playback bookmark.");
    });
    passed += PreferencesConcurrencyChecks.Run(root);
    Console.WriteLine($"{passed} preference tests passed.");
    return 0;
}
finally
{
    Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", previousDirectory);
    // Resolve and check the deletion boundary before removing our unique fixture.
    var testBoundary = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "tests"));
    if (!string.Equals(Directory.GetParent(root)?.FullName, testBoundary, StringComparison.OrdinalIgnoreCase)
        || !Path.GetFileName(root).StartsWith("preferences-", StringComparison.Ordinal))
        throw new InvalidOperationException("Test cleanup escaped its fixture directory.");
    Directory.Delete(root, recursive: true);
}

void Check(string name, Action action) { action(); passed++; Console.WriteLine("PASS " + name); }
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
