using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private const ulong DroppedFilesObserver = 1000;
    private bool _loopFile;
    private long _lastDropTime = -1;
    private (string Key, string Action)[]? _customShortcuts;

    public event Action<string[]>? FilesDropped;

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
            _sessions.Reset();
            _waitingForSubtitles = false;
            ResetFileEnhancement();
            ResetAudioOutputState();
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

    private JsonDocument? ReadJson(string property) => _engine.ReadJson(property);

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
            if (paths.Length > 0) _events.Notify(FilesDropped, paths);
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
