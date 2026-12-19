using System.Globalization;
using System.Text.Json;

namespace LocalPlayer.Playback;

/// <summary>
/// Device, channel and language choices survive opening another file. Track IDs,
/// output failure detection and channel layout belong to one playback session.
/// </summary>
internal sealed class AudioController(IPlaybackControls engine, Action<PlaybackFailure> report,
    TimeProvider? timeProvider = null)
{
    private const string ChannelLabel = "@localplayer-channel";
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private string _language = "";
    private string _title = "";
    private string _device = "auto";
    private string _channelMode = "auto";
    private double _delay;
    private long _desiredTrack;
    private long? _missingSince;
    private bool _filterInstalled;
    private (long Entry, string Track, int Channels)? _filterSource;

    internal bool OutputFailed { get; private set; }
    internal string CurrentOutput => engine.ReadString("current-ao") ?? "";
    internal string GetDevice(bool initialized) =>
        initialized ? engine.ReadString("audio-device") ?? _device : _device;

    internal void SetPreference(string? language, string? title)
    {
        _language = AudioLanguages.Normalize(language);
        _title = title?.Trim() ?? "";
    }

    internal void ResetFile()
    {
        _desiredTrack = 0;
        _missingSince = null;
        OutputFailed = false;
        // A labelled filter is a global mpv option. Keep track of it until
        // it has been removed or the underlying player has been destroyed.
        _filterSource = null;
    }

    internal void ResetRenderer()
    {
        ResetFile();
        _filterInstalled = false;
    }

    internal void ApplyCachedSettings()
    {
        // A stale device or channel preference must not prevent video startup.
        try { engine.SetProperty("audio-device", _device); }
        catch (InvalidOperationException error) { Warn(null, "设置声音输出设备失败：", error); }
        try { engine.SetProperty("audio-delay", Number(_delay)); }
        catch (InvalidOperationException error) { Warn(null, "设置音频延迟失败：", error); }
        try { ApplyChannelMode(_channelMode); }
        catch (InvalidOperationException error) { Warn(null, "设置声道模式失败：", error); }
    }

    internal IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        var devices = new List<AudioDeviceInfo>();
        using var json = engine.ReadJson("audio-device-list");
        if (json?.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var item in json.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = Text(item, "name");
                if (name.Length > 0) devices.Add(new(name, Text(item, "description")));
            }
        if (devices.All(device => device.Name != "auto")) devices.Insert(0, new("auto", "系统默认设备"));
        return devices.AsReadOnly();
    }

    internal IReadOnlyList<AudioTrackInfo> GetTracks()
    {
        var tracks = new List<AudioTrackInfo>();
        using var json = engine.ReadJson("track-list");
        if (json?.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var item in json.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Text(item, "type") != "audio" ||
                    !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt64(out var number) || number <= 0) continue;
                var title = Text(item, "title");
                tracks.Add(new(number, title.Length > 0 ? title : $"音轨 {number}", Text(item, "lang"),
                    item.TryGetProperty("selected", out var selected) && selected.ValueKind == JsonValueKind.True));
            }
        return tracks.AsReadOnly();
    }

    internal void PrepareTrack(PlaybackSession session)
    {
        if (_desiredTrack != 0 || engine.ReadPlayingEntryId() != session.PlaylistEntryId) return;
        var tracks = GetTracks();
        if (tracks.Count == 0) return;
        var current = tracks.FirstOrDefault(t => t.IsSelected);
        var preferred = AudioLanguages.Match(tracks, _language, _title);
        _desiredTrack = (current ?? tracks[0]).Id;
        if (preferred is null || preferred.IsSelected) return;
        try { SelectTrack(preferred.Id); }
        catch (InvalidOperationException error) { Warn(session, "未能切换到首选音轨。", error); }
    }

    internal void SelectTrack(long id)
    {
        // A global aid setting would override the next film's intended language.
        engine.SetProperty("file-local-options/aid", id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture));
        _desiredTrack = id;
        _missingSince = null;
        OutputFailed = false;
    }

    internal void SetVolume(double volume) =>
        engine.SetProperty("volume", Number(Math.Clamp(volume, 0, 130)));

    internal void SetDelay(double seconds, bool initialized)
    {
        seconds = Math.Clamp(seconds, -600, 600);
        if (initialized) engine.SetProperty("audio-delay", Number(seconds));
        _delay = seconds;
    }

    internal void SetDevice(string device, bool initialized, PlaybackSession? session)
    {
        if (initialized) engine.SetProperty("audio-device", device);
        _device = device;
        // mpv can set aid=no on output failure. Retry the desired track only
        // if the core still exposes the same session's playlist entry.
        if (initialized && session is not null && _desiredTrack > 0 &&
            session.PlaylistEntryId == engine.ReadPlayingEntryId() && (OutputFailed || engine.ReadString("aid") == "no"))
            SelectTrack(_desiredTrack);
    }

    internal void CheckOutput(PlayerSnapshot snapshot)
    {
        if (_desiredTrack <= 0) return;
        if (CurrentOutput.Length > 0)
        {
            _missingSince = null;
            OutputFailed = false;
            return;
        }
        if (OutputFailed) return;
        if (snapshot.Volume < 1 || engine.ReadString("mute") == "yes")
        {
            _missingSince = null;
            return;
        }
        // The device setter returns before audio setup completes. Wait for
        // sustained silence while audible output is actually expected.
        _missingSince ??= _clock.GetTimestamp();
        if (_clock.GetElapsedTime(_missingSince.Value).TotalSeconds < 1.2) return;
        OutputFailed = true;
        report(new PlaybackFailure(snapshot.Session, "声音输出不可用。请在右键菜单中选择“切回系统默认声音”。")
            { IsFatal = false, IsAudioOutputFailure = true });
    }

    internal void SetChannelMode(string? mode, bool initialized)
    {
        mode = mode?.Trim().ToLowerInvariant() ?? "auto";
        if (mode is not ("auto" or "stereo" or "mono" or "left" or "right"))
            throw new ArgumentException("声道模式必须是 auto、stereo、mono、left 或 right。", nameof(mode));
        if (initialized) ApplyChannelMode(mode);
        _channelMode = mode;
    }

    private void ApplyChannelMode(string mode)
    {
        if (_filterInstalled)
        {
            engine.CommandCore("af", "remove", ChannelLabel);
            _filterInstalled = false;
        }
        _filterSource = null;
        engine.SetProperty("audio-channels", mode switch
        {
            "mono" => "mono", "stereo" or "left" or "right" => "stereo", _ => "auto-safe"
        });
        if (mode is not ("left" or "right")) return;

        // Copy one input channel to both speakers. Mono always uses c0.
        var channels = ChannelCount(2);
        var channel = mode == "right" && channels >= 2 ? "c1" : "c0";
        engine.CommandCore("af", "add", $"{ChannelLabel}:lavfi=[pan=stereo|c0={channel}|c1={channel}]");
        _filterInstalled = true;
        _filterSource = (engine.ReadPlayingEntryId(), engine.ReadString("aid") ?? "no", channels);
    }

    internal void RefreshChannelFilter(PlaybackSession? session)
    {
        if (_channelMode is not ("left" or "right") || session is null) return;
        var entry = engine.ReadPlayingEntryId();
        if (entry != session.PlaylistEntryId) return;
        var track = engine.ReadString("aid") ?? "no";
        var channels = ChannelCount(0);
        if (channels < 1 || track == "no" || _filterSource == (entry, track, channels)) return;
        try { ApplyChannelMode(_channelMode); }
        catch (InvalidOperationException error)
        {
            // Retry only after the source changes to avoid flooding warnings.
            _filterSource = (entry, track, channels);
            Warn(session, "更新声道模式失败：", error);
        }
    }

    private int ChannelCount(int fallback) => (int)engine.ReadNumber("current-tracks/audio/audio-channels",
        engine.ReadNumber("audio-params/channel-count", fallback));

    private void Warn(PlaybackSession? session, string message, InvalidOperationException error) =>
        report(new PlaybackFailure(session, message + error.Message) { IsFatal = false });

    private static string Number(double number) => number.ToString("R", CultureInfo.InvariantCulture);

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}

internal static class AudioLanguages
{
    internal static string Normalize(string? language)
    {
        var id = language?.Trim().ToLowerInvariant().Split('-', '_')[0] ?? "";
        return id switch
        {
            "zh" or "zho" or "chi" or "cmn" or "chs" or "cht" => "zh",
            "jpn" => "ja", "eng" => "en", "kor" => "ko", "ger" or "deu" => "de",
            "fre" or "fra" => "fr", "ita" => "it", "spa" => "es", "rus" => "ru",
            "por" => "pt", "tha" => "th", "ara" => "ar", "hin" => "hi",
            "und" or "zxx" or "mul" => "",
            _ => id.Length is 2 or 3 && id.All(char.IsAsciiLetter) ? id : ""
        };
    }

    internal static AudioTrackInfo? Match(IReadOnlyList<AudioTrackInfo> tracks, string language, string title)
    {
        var id = Normalize(language);
        if (id.Length == 0) return null;
        return tracks.Where(t => Normalize(t.Language) == id)
            .OrderByDescending(t => string.Equals(t.Title, title, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => t.IsSelected).FirstOrDefault();
    }

    internal static string Label(string id) => Normalize(id) switch
    {
        "zh" => "中文", "yue" => "粤语", "ja" => "日语", "en" => "英语",
        "ko" => "韩语", "de" => "德语", "fr" => "法语", "es" => "西班牙语",
        "ru" => "俄语", "it" => "意大利语", "th" => "泰语", "pt" => "葡萄牙语",
        "" => "跟随影片", var code => code.ToUpperInvariant()
    };
}
