using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private const ulong DroppedFilesObserver = 1000;
    private string _audioDevice = "auto";
    private string _audioChannelMode = "auto";
    private double _audioDelay;
    private bool _channelFilterInstalled;
    private (long Entry, string Track, int Channels)? _channelFilterSource;
    private bool _loopFile;
    private long _lastDropTime = -1;
    private (string Key, string Action)[]? _customShortcuts;

    public event Action<string[]>? FilesDropped;

    /// <summary>Requested device ID; 'auto' means the system default device.</summary>
    public string CurrentAudioDevice
    {
        get { lock (_gate) return _initialized && !_disposed ? ReadString("audio-device") ?? _audioDevice : _audioDevice; }
    }

    /// <summary>Actual audio output driver, such as wasapi; not a physical device ID.</summary>
    public string CurrentAudioOutput
    {
        get { lock (_gate) return _initialized && !_disposed ? ReadString("current-ao") ?? "" : ""; }
    }

    public IReadOnlyList<AudioDeviceInfo> GetAudioDevices()
    {
        lock (_gate)
        {
            EnsureInitialized();
            var devices = new List<AudioDeviceInfo>();
            using var json = ReadJson("audio-device-list");
            if (json?.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in json.RootElement.EnumerateArray())
                {
                    var name = GetJsonString(item, "name");
                    if (name.Length > 0) devices.Add(new(name, GetJsonString(item, "description")));
                }
            if (devices.All(device => device.Name != "auto")) devices.Insert(0, new("auto", "系统默认设备"));
            return devices.AsReadOnly();
        }
    }

    public IReadOnlyList<AudioTrackInfo> GetAudioTracks()
    {
        lock (_gate)
        {
            EnsureInitialized();
            var tracks = new List<AudioTrackInfo>();
            using var json = ReadJson("track-list");
            if (json?.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in json.RootElement.EnumerateArray())
                {
                    if (GetJsonString(item, "type") != "audio" || !item.TryGetProperty("id", out var id) || !id.TryGetInt64(out var number)) continue;
                    var title = GetJsonString(item, "title");
                    tracks.Add(new(number, title.Length > 0 ? title : $"音轨 {number}", GetJsonString(item, "lang"),
                        item.TryGetProperty("selected", out var selected) && selected.ValueKind == JsonValueKind.True));
                }
            return tracks.AsReadOnly();
        }
    }

    public void SelectAudioTrack(long id)
    {
        if (id < -1 || id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        lock (_gate)
        {
            EnsureInitialized();
            // Track IDs are local to one file. A global aid setting silently
            // overrides the next movie's default when the preferred language is absent.
            SetProperty("file-local-options/aid", id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture));
            _desiredAudioTrack = id;
            _audioMissingSince = 0;
            _audioOutputFailed = false;
        }
    }

    public void SetAudioDevice(string device)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(device);
        if (device.Contains('\0')) throw new ArgumentException("音频设备名称无效。", nameof(device));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized) SetProperty("audio-device", device);
            _audioDevice = device;
            // A failed output makes mpv set aid=no. Merely changing the device
            // will not restart the audio chain when no track is selected.
            if (_initialized && _currentSession is { } session && _desiredAudioTrack > 0 &&
                session.PlaylistEntryId == ReadPlayingEntryId() && (_audioOutputFailed || ReadString("aid") == "no"))
                SelectAudioTrack(_desiredAudioTrack);
        }
    }

    public void SetAudioChannelMode(string mode)
    {
        mode = mode?.Trim().ToLowerInvariant() ?? "auto";
        if (mode is not ("auto" or "stereo" or "mono" or "left" or "right"))
            throw new ArgumentException("声道模式必须是 auto、stereo、mono、left 或 right。", nameof(mode));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized) ApplyAudioChannelMode(mode);
            _audioChannelMode = mode;
        }
    }

    public void SetAudioDelay(double seconds)
    {
        EnsureFinite(seconds, nameof(seconds));
        seconds = Math.Clamp(seconds, -600, 600);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized) SetProperty("audio-delay", Number(seconds));
            _audioDelay = seconds;
        }
    }

    private void ApplyAudioChannelMode(string mode)
    {
        if (_channelFilterInstalled)
        {
            CommandCore("af", "remove", "@localplayer-channel");
            _channelFilterInstalled = false;
        }
        _channelFilterSource = null;
        SetProperty("audio-channels", mode switch { "mono" => "mono", "stereo" or "left" or "right" => "stereo", _ => "auto-safe" });
        if (mode is "left" or "right")
        {
            // Copy the chosen input channel to both output speakers. For a mono
            // source both choices use its sole channel. This filter owns a label
            // so switching modes never clears unrelated user audio filters.
            var count = ReadNumber("current-tracks/audio/audio-channels", ReadNumber("audio-params/channel-count", 2));
            var channel = mode == "right" && count >= 2 ? "c1" : "c0";
            CommandCore("af", "add", $"@localplayer-channel:lavfi=[pan=stereo|c0={channel}|c1={channel}]");
            _channelFilterInstalled = true;
            _channelFilterSource = (ReadPlayingEntryId(), ReadString("aid") ?? "no", (int)count);
        }
    }

    private void RefreshAudioChannelFilter()
    {
        lock (_gate) if (_initialized && !_disposed) RefreshAudioChannelFilterCore();
    }

    private void RefreshAudioChannelFilterCore()
    {
        if (_audioChannelMode is not ("left" or "right") || _currentSession is null) return;
        var entry = ReadPlayingEntryId();
        if (entry != _currentSession.PlaylistEntryId) return;
        var track = ReadString("aid") ?? "no";
        var channels = (int)ReadNumber("current-tracks/audio/audio-channels", ReadNumber("audio-params/channel-count"));
        if (channels < 1 || track == "no" || _channelFilterSource == (entry, track, channels)) return;
        try { ApplyAudioChannelMode(_audioChannelMode); }
        catch (InvalidOperationException exception)
        {
            // An audio reconfiguration failure should not destroy otherwise
            // working video playback or repeatedly flood the error event.
            _channelFilterSource = (entry, track, channels);
            _errors.Enqueue(new PlaybackFailure(_currentSession, "更新声道模式失败：" + exception.Message) { IsFatal = false });
        }
    }

    private void ApplyCachedAudioSettings()
    {
        SetProperty("audio-device", _audioDevice);
        SetProperty("audio-delay", Number(_audioDelay));
        ApplyAudioChannelMode(_audioChannelMode);
        SetProperty("loop-file", _loopFile ? "inf" : "no");
    }

    public void SeekRelative(double seconds)
    {
        EnsureFinite(seconds, nameof(seconds));
        RunCommand("seek", Number(seconds), "relative+exact");
    }

    public void Stop()
    {
        lock (_gate)
        {
            EnsureInitialized();
            ClearSecondaryOverlay();
            CommandCore("stop");
            _currentSession = null;
            ResetFileEnhancement();
        }
    }

    public void SetLoopFile(bool enabled)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized) SetProperty("loop-file", enabled ? "inf" : "no");
            _loopFile = enabled;
        }
    }

    public void SetABLoop(double? startSeconds, double? endSeconds)
    {
        if (startSeconds is { } start) { EnsureFinite(start, nameof(startSeconds)); if (start < 0) throw new ArgumentOutOfRangeException(nameof(startSeconds)); }
        if (endSeconds is { } end) { EnsureFinite(end, nameof(endSeconds)); if (end < 0) throw new ArgumentOutOfRangeException(nameof(endSeconds)); }
        if (startSeconds.HasValue && endSeconds.HasValue && endSeconds <= startSeconds)
            throw new ArgumentException("B 点必须晚于 A 点。");
        lock (_gate)
        {
            EnsureInitialized();
            SetProperty("ab-loop-b", "no");
            SetProperty("ab-loop-a", startSeconds is { } a ? Number(a) : "no");
            SetProperty("ab-loop-b", endSeconds is { } b ? Number(b) : "no");
        }
    }

    public void SelectSecondarySubtitle(long id)
    {
        if (id < -1 || id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        ChangeProperty("secondary-sid", id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture));
    }

    public IReadOnlyList<MediaChapter> GetChapters()
    {
        lock (_gate)
        {
            EnsureInitialized();
            var chapters = new List<MediaChapter>();
            using var json = ReadJson("chapter-list");
            if (json?.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in json.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("time", out var time) || !time.TryGetDouble(out var seconds) || !double.IsFinite(seconds)) continue;
                    var title = GetJsonString(item, "title");
                    chapters.Add(new(chapters.Count, title.Length > 0 ? title : $"章节 {chapters.Count + 1}", seconds));
                }
            return chapters.AsReadOnly();
        }
    }

    public void SeekChapter(int index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        ChangeProperty("chapter", index.ToString(CultureInfo.InvariantCulture));
    }

    public IReadOnlyList<(string Label, string Value)> GetMediaInfo()
    {
        lock (_gate)
        {
            EnsureInitialized();
            string Value(string property) => ReadString(property) is { Length: > 0 } value ? value : "—";
            var transfer = ReadString("video-params/gamma") ?? "";
            var data = new List<(string, string)>
            {
                ("文件", Value("path")), ("容器", Value("file-format")), ("时长（秒）", Value("duration")),
                ("文件大小（字节）", Value("file-size")), ("分辨率", Value("width") + " × " + Value("height")),
                ("帧率", Value("container-fps")), ("视频编码", Value("video-codec")), ("音频编码", Value("audio-codec")),
                ("视频码率（bps）", Value("video-bitrate")), ("音频码率（bps）", Value("audio-bitrate")),
                ("声道布局", Value("audio-params/channels")), ("采样率（Hz）", Value("audio-params/samplerate")),
                ("视频像素格式", Value("video-params/pixelformat")), ("硬解像素格式", Value("video-params/hw-pixelformat")),
                ("色彩原色", Value("video-params/primaries")), ("传递函数", transfer.Length > 0 ? transfer : "—"),
                ("HDR", transfer is "pq" or "hlg" ? "HDR（" + transfer.ToUpperInvariant() + "）" : "未检测到 PQ / HLG 标签"),
                ("实际解码", Value("hwdec-current")), ("视频输出", Value("current-vo")), ("音频输出", Value("current-ao")),
                ("渲染丢帧", Value("frame-drop-count")), ("解码丢帧", Value("decoder-frame-drop-count"))
            };
            return data.AsReadOnly();
        }
    }

    public void ConfigureShortcuts(IReadOnlyList<(string Key, string Action)> shortcuts)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);
        var copy = shortcuts.ToArray();
        foreach (var binding in copy)
        {
            if (string.IsNullOrWhiteSpace(binding.Key) || binding.Key.Any(character => !char.IsAsciiLetterOrDigit(character) && "+_.,[]-".IndexOf(character) < 0))
                throw new ArgumentException("快捷键名称无效。", nameof(shortcuts));
            if (!AllowedUserActions.Contains(binding.Action)) throw new ArgumentException("不支持的快捷键操作：" + binding.Action, nameof(shortcuts));
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _customShortcuts = copy;
            if (_initialized) ConfigureApplicationInput();
        }
    }

    private JsonDocument? ReadJson(string property)
    {
        var value = ReadString(property);
        if (string.IsNullOrEmpty(value)) return null;
        try { return JsonDocument.Parse(value); } catch (JsonException) { return null; }
    }

    private void ProcessDroppedFiles(string? json)
    {
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            using var value = JsonDocument.Parse(json);
            var root = value.RootElement;
            if (!root.TryGetProperty("time", out var time) || !time.TryGetInt64(out var stamp) || stamp <= _lastDropTime ||
                !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return;
            _lastDropTime = stamp;
            var paths = files.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()).Where(item => !string.IsNullOrWhiteSpace(item)).Cast<string>().ToArray();
            if (paths.Length > 0) InvokeSubscriber(() => FilesDropped?.Invoke(paths));
        }
        catch (JsonException) { }
    }

    private void ProcessDropProperty(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var property = Marshal.PtrToStructure<MpvPropertyEvent>(data);
        if (property.Format == 1 && property.Data != IntPtr.Zero)
            ProcessDroppedFiles(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(property.Data)));
    }
}
