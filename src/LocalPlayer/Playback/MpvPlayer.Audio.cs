using System.Diagnostics;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private string _audioLanguage = "";
    private string _audioTitle = "";
    private long _desiredAudioTrack;
    private long _audioMissingSince;
    private bool _audioOutputFailed;

    public bool AudioOutputFailed
    {
        get { lock (_gate) return _audioOutputFailed && _currentSession is not null; }
    }

    public void SetAudioPreference(string? language, string? title)
    {
        lock (_gate)
        {
            _audioLanguage = AudioLanguages.Normalize(language);
            _audioTitle = title?.Trim() ?? "";
        }
    }

    private void ResetAudioOutputState()
    {
        _desiredAudioTrack = 0;
        _audioMissingSince = 0;
        _audioOutputFailed = false;
    }

    private void PrepareAudioTrack(PlaybackSession session)
    {
        if (_desiredAudioTrack != 0 || ReadPlayingEntryId() != session.PlaylistEntryId) return;
        var tracks = GetAudioTracks();
        if (tracks.Count == 0) return;
        var current = tracks.FirstOrDefault(t => t.IsSelected);
        var preferred = AudioLanguages.Match(tracks, _audioLanguage, _audioTitle);
        _desiredAudioTrack = (current ?? tracks[0]).Id;
        if (preferred is null || preferred.IsSelected) return;
        try { SelectAudioTrack(preferred.Id); }
        catch (InvalidOperationException e)
        {
            _errors.Enqueue(new PlaybackFailure(session, "未能切换到首选音轨。" + e.Message) { IsFatal = false });
        }
    }

    // The audio-device setter only confirms that the configuration was accepted.
    // AO setup is asynchronous, and its failure can leave video playing with no
    // END_FILE_ERROR. Check the actual output after reconfiguration settles.
    private void CheckAudioOutput(PlayerSnapshot snapshot)
    {
        if (_desiredAudioTrack <= 0) return; // Silent movie or explicitly disabled.
        if (ReadString("current-ao") is { Length: > 0 })
        {
            _audioMissingSince = 0;
            _audioOutputFailed = false;
            return;
        }
        if (_audioOutputFailed || snapshot.Volume < 1 || ReadString("mute") == "yes") return;
        if (_audioMissingSince == 0) _audioMissingSince = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_audioMissingSince).TotalSeconds < 1.2) return;
        _audioOutputFailed = true;
        _errors.Enqueue(new PlaybackFailure(snapshot.Session, "声音输出不可用。请在右键菜单中选择“切回系统默认声音”。")
            { IsFatal = false, IsAudioOutputFailure = true });
    }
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
