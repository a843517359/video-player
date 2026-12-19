using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalPlayer.Subtitles;

namespace LocalPlayer.Playback;

/// <summary>
/// Owns an embedded libmpv instance. Events are raised on its worker thread;
/// UI subscribers must dispatch to their own UI thread without blocking this thread.
/// </summary>
public sealed partial class MpvPlayer : IDisposable, IAsyncDisposable
{
    internal const int KeyboardRepeatDelayMs = 350;
    internal const int KeyboardRepeatRate = 8;

    internal static bool IsRepeatableAction(string action) =>
        action is "seek-back" or "seek-forward" or "volume-up" or "volume-down";

    private static readonly HashSet<string> AllowedUserActions = new(StringComparer.Ordinal)
    {
        "toggle-fullscreen", "exit-fullscreen", "toggle-controls", "toggle-pause", "seek-back", "seek-forward", "toggle-mute",
        "open", "open-folder", "stop", "close", "previous", "next", "jump", "volume-up", "volume-down",
        "speed-down", "speed-normal", "speed-up", "next-subtitle", "add-subtitle", "screenshot", "queue", "info", "video-menu", "video-click"
    };
    private readonly object _gate = new();
    private readonly ConcurrentQueue<PlaybackFailure> _errors = new();
    private MpvNative? _native;
    private IntPtr _handle;
    private Thread? _eventThread;
    private volatile bool _stopRequested;
    private bool _initialized;
    private bool _disposed;
    private string? _trackJson;
    private bool _subtitleTracksDirty = true;
    private ulong _trackListObserver;
    private IReadOnlyList<SubtitleTrack> _subtitleTracks = Array.Empty<SubtitleTrack>();
    private SubtitleStyleSettings _subtitleStyle = new();
    private VideoPlaybackSettings _videoSettings = new();
    private HardwareCodecList _hardwareCodecs = new(null);

    public event Action<PlayerSnapshot>? SnapshotChanged;
    public event Action? FileLoaded;
    public event Action? PlaybackEnded;
    public event Action<string>? Error;
    public event Action<string>? UserActionRequested;

    public bool IsInitialized
    {
        get { lock (_gate) return _initialized && !_disposed; }
    }

    /// <summary>The file libmpv currently has open, or null while idle.</summary>
    public string? CurrentPath
    {
        get
        {
            lock (_gate)
                return _initialized && !_disposed ? ReadString("path") : null;
        }
    }

    public void Initialize(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
            throw new ArgumentException("需要有效的视频窗口句柄。", nameof(windowHandle));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized)
                return;

            _native = MpvNative.Load();
            try
            {
                _handle = _native.Create();
                if (_handle == IntPtr.Zero)
                    throw new InvalidOperationException("创建 libmpv 播放实例失败。");

                SetOption("config", "no");
                SetOption("load-scripts", "no");
                SetOptionalOption("ytdl", "no");
                SetOption("terminal", "no");
                ObserveRenderer();
                SetOption("idle", "yes");
                SetOptionalOption("osc", "no");
                SetOptionalOption("osd-font", "Microsoft YaHei UI");
                SetOptionalOption("osd-font-size", "28");
                SetOptionalOption("osd-margin-x", "22");
                SetOptionalOption("osd-margin-y", "22");
                SetOption("input-default-bindings", "no");
                SetOption("input-builtin-bindings", "no");
                SetOption("input-vo-keyboard", "yes");
                // Limit held keys at their source so exact seeks do not queue behind a slow decoder.
                SetOption("input-ar-delay", KeyboardRepeatDelayMs.ToString(CultureInfo.InvariantCulture));
                SetOption("input-ar-rate", KeyboardRepeatRate.ToString(CultureInfo.InvariantCulture));
                SetOption("input-media-keys", "no");
                SetOption("input-builtin-drag-and-drop", "no");
                SetOption("drag-and-drop", "auto");
                SetOption("wid", windowHandle.ToInt64().ToString(CultureInfo.InvariantCulture));
                SetOption("vo", "gpu-next,gpu");
                SetOption("gpu-api", "d3d11");
                SetOption("hwdec", _videoSettings.DecoderMode);
                SetOption("hwdec-software-fallback", "yes");
                SetOption("sub-auto", "no");
                SetOption("resume-playback", "no");
                SetOption("sub-codepage", "auto");
                SetOption("volume-max", "130");
                SetOption("screenshot-format", "png");
                Check(_native.Initialize(_handle), "初始化播放内核");
                _hardwareCodecs = new(ReadString("options/hwdec-codecs"));
                ApplySubtitleStyleCore(_subtitleStyle);
                ApplyVideoRenderOptions(_videoSettings.QualityPreset);
                ApplyCachedAudioSettings();
                ConfigureApplicationInput();

                // MPV_FORMAT_NONE (0): notifications only. Read a coherent snapshot
                // after draining/coalescing notifications, at most five times/second.
                ulong observer = 1;
                foreach (var property in new[]
                {
                    "pause", "time-pos", "duration", "volume", "speed",
                    "hwdec-current", "video-format", "track-list", "sid", "secondary-sid", "idle-active",
                    "aid", "current-tracks/audio/audio-channels"
                })
                {
                    if (property == "track-list") _trackListObserver = observer;
                    Check(_native.ObserveProperty(_handle, observer++, property, 0), "监听播放状态");
                }
                ObserveSecondaryText(ref observer);
                Check(_native.ObserveProperty(_handle, DroppedFilesObserver, "dropped-files", 1), "监听文件拖放");

                _stopRequested = false;
                _initialized = true;
                _eventThread = new Thread(EventLoop)
                {
                    IsBackground = true,
                    Name = "LocalPlayer libmpv events"
                };
                _eventThread.Start();
            }
            catch
            {
                _initialized = false;
                _eventThread = null;
                ReleaseNative();
                throw;
            }
        }
    }

    public PlaybackSession Open(string path, double startSeconds = 0, bool waitForSubtitles = false)
    {
        path = ExistingFile(path, "视频");
        return OpenExisting(path, startSeconds, waitForSubtitles);
    }

    // UI callers already resolved and checked the file on a background thread.
    internal PlaybackSession OpenExisting(string path, double startSeconds, bool waitForSubtitles)
    {
        EnsureFinite(startSeconds, nameof(startSeconds));
        lock (_gate)
        {
            EnsureInitialized();
            // Set start before loadfile. This avoids the version-dependent
            // positional options/index arguments added to loadfile in mpv 0.38.
            SetProperty("start", Number(Math.Max(0, startSeconds)));
            SetProperty("pause", waitForSubtitles ? "yes" : "no");
            _waitingForSubtitles = waitForSubtitles;
            ClearSecondaryOverlay();
            SetProperty("sub-delay", "0");
            SetProperty("secondary-sub-delay", "0");
            _trackJson = null;
            _subtitleTracksDirty = true;
            _subtitleTracks = Array.Empty<SubtitleTrack>();
            var entryId = LoadFileWithEntryId(path);
            ResetFileEnhancement();
            _currentSession = new PlaybackSession(checked(++_generation), entryId, path);
            ResetAudioOutputState();
            return _currentSession;
        }
    }

    public void TogglePause()
    {
        lock (_gate)
        {
            if (_waitingForSubtitles) SetPause(true);
            else RunCommand("cycle", "pause");
        }
    }

    public void SetPause(bool paused)
    {
        lock (_gate)
        {
            ChangeProperty("pause", paused ? "yes" : "no");
            _waitingForSubtitles = false;
        }
    }

    /// <summary>Seeks to an absolute position in seconds.</summary>
    public void Seek(double seconds)
    {
        EnsureFinite(seconds, nameof(seconds));
        RunCommand("seek", Number(Math.Max(0, seconds)), "absolute+exact");
    }

    public void SetVolume(double volume)
    {
        EnsureFinite(volume, nameof(volume));
        ChangeProperty("volume", Number(Math.Clamp(volume, 0, 130)));
    }

    public void SetSpeed(double speed)
    {
        EnsureFinite(speed, nameof(speed));
        ChangeProperty("speed", Number(Math.Clamp(speed, 0.01, 100)));
    }

    /// <summary>
    /// Applies independent decoding and rendering preferences. mpv's writable
    /// hwdec property reinitializes decoding and refreshes the current position;
    /// playback, audio and subtitle state stay owned by the existing player.
    /// </summary>
    public void ApplyVideoSettings(VideoPlaybackSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings = settings.Normalize();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized)
            {
                if (_videoSettings.EnhancementMode != settings.EnhancementMode ||
                    _videoSettings.DecoderMode != settings.DecoderMode)
                    ResetEnhancement();
                ApplyVideoRenderOptions(settings.QualityPreset);
                if (!string.Equals(_videoSettings.DecoderMode, settings.DecoderMode, StringComparison.Ordinal))
                    SetProperty("hwdec", settings.DecoderMode);
            }
            _videoSettings = settings;
        }
    }

    private void ApplyVideoRenderOptions(string preset)
    {
        foreach (var option in VideoPlaybackOptions.GetRenderOptions(preset))
            SetProperty(option.Key, option.Value);
    }

    public void AddSubtitle(string path, bool select = true)
    {
        path = ExistingFile(path, "字幕");
        AddExistingSubtitle(path, select);
    }

    internal void AddExistingSubtitle(string path, bool select = true)
    {
        lock (_gate)
        {
            EnsureInitialized();
            var previousSelection = select ? null : ReadString("sid") ?? "no";
            CommandCore("sub-add", path, select ? "cached" : "auto", Path.GetFileName(path));
            _subtitleTracksDirty = true;
            // 'auto' normally leaves selection alone, but mpv documents special
            // cases that invoke default stream selection. Preserve it explicitly.
            if (!select)
                SetProperty("sid", previousSelection!);
        }
    }

    public void SelectSubtitle(long id)
    {
        if (id < -1 || id == 0)
            throw new ArgumentOutOfRangeException(nameof(id));
        ChangeProperty("sid", id == -1 ? "no" : id.ToString(CultureInfo.InvariantCulture));
    }

    public void SetSubtitleDelay(double seconds)
    {
        EnsureFinite(seconds, nameof(seconds));
        ChangeProperty("sub-delay", Number(seconds));
    }

    /// <summary>
    /// Applies text subtitle appearance immediately, or stores it until initialization.
    /// ASS override uses mpv's selective 'force' mode and preserves script effects;
    /// explicitly positioned ASS signs can keep their authored positions.
    /// </summary>
    public void ApplySubtitleStyle(SubtitleStyleSettings style)
    {
        ArgumentNullException.ThrowIfNull(style);
        style = style.Normalize();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized)
            {
                var overrideChanged = _subtitleStyle.OverrideAssStyles != style.OverrideAssStyles;
                ApplySubtitleStyleCore(style);
                if (overrideChanged)
                    RefreshSubtitleAfterOverrideChange();
            }
            _subtitleStyle = style;
        }
    }

    private void RefreshSubtitleAfterOverrideChange()
    {
        // Changing ASS conversion/override mode recreates subtitle decoding.
        // On a paused frame, refill the decoder so text does not disappear until
        // the next packet. External subtitles can be reloaded independently;
        // embedded tracks need an in-place seek to read their packets again.
        var selection = ReadString("sid");
        if (!long.TryParse(selection, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id < 1)
            return;
        var track = ReadSubtitleTracks().FirstOrDefault(item => item.Id == id);
        if (track?.IsExternal == true)
            CommandCore("sub-reload", selection!);
        else
        {
            var position = ReadNumber("time-pos", double.NaN);
            if (double.IsFinite(position))
                CommandCore("seek", Number(Math.Max(0, position)), "absolute+exact");
        }
    }

    private void ApplySubtitleStyleCore(SubtitleStyleSettings style)
    {
        // Official stable options: https://mpv.io/manual/stable/#subtitles
        // 'force' selectively overrides styling; 'strip' would remove ASS tags,
        // positioned graphics and effects and is intentionally never used here.
        SetProperty("sub-ass-override", style.OverrideAssStyles ? "force" : "no");
        SetProperty("sub-font", style.FontFamily);
        SetProperty("sub-font-size", Number(style.FontSize));
        SetProperty("sub-color", style.TextColor);
        SetProperty("sub-outline-color", style.OutlineColor);
        SetProperty("sub-outline-size", Number(style.OutlineSize));
        SetProperty("sub-border-style", style.BackgroundEnabled ? "background-box" : "outline-and-shadow");
        SetProperty("sub-back-color", style.BackgroundEnabled ? style.BackgroundColor : "#00000000");
        SetProperty("sub-shadow-offset", style.BackgroundEnabled ? "2" : "0");
        SetProperty("sub-pos", Number(style.VerticalPosition));
        SetProperty("sub-bold", style.Bold ? "yes" : "no");
        SetProperty("sub-scale-signs", style.OverrideAssStyles ? "yes" : "no");
    }

    /// <summary>Changes text subtitle decoding; reload the desired track afterwards.</summary>
    public void SetSubtitleEncoding(string codepage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codepage);
        codepage = codepage.Trim();
        // A manual choice must override heuristics. mpv's '+' prefix forces
        // recoding; plain codepage names still accept anything resembling UTF-8.
        ChangeProperty("sub-codepage", string.Equals(codepage, "auto", StringComparison.OrdinalIgnoreCase)
            ? "auto" : codepage.StartsWith('+') ? codepage : "+" + codepage);
    }

    public void ReloadSubtitle(long id)
    {
        if (id < 1)
            throw new ArgumentOutOfRangeException(nameof(id));
        RunCommand("sub-reload", id.ToString(CultureInfo.InvariantCulture));
        lock (_gate) _subtitleTracksDirty = true;
    }

    public void RemoveSubtitle(long id)
    {
        if (id < 1)
            throw new ArgumentOutOfRangeException(nameof(id));
        RunCommand("sub-remove", id.ToString(CultureInfo.InvariantCulture));
        lock (_gate) _subtitleTracksDirty = true;
    }

    public void Screenshot(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        outputPath = Path.GetFullPath(outputPath);
        if (outputPath.Contains('\0'))
            throw new ArgumentException("截图路径不能包含空字符。", nameof(outputPath));
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        lock (_gate)
        {
            // Native-resolution screenshots omit libass OSD overlays.
            if (_usingSecondaryOverlay) RunCommand("show-text", "", "0");
            RunCommand("screenshot-to-file", outputPath, _usingSecondaryOverlay ? "window" : "subtitles");
        }
    }

    private void ChangeProperty(string name, string value)
    {
        lock (_gate)
        {
            EnsureInitialized();
            SetProperty(name, value);
        }
    }

    private void RunCommand(params string[] arguments)
    {
        lock (_gate)
        {
            EnsureInitialized();
            CommandCore(arguments);
        }
    }

    private void CommandCore(params string[] arguments)
    {
        using var args = new MpvCommandArguments(arguments);
        Check(_native!.Command(_handle, args.Pointer), $"执行 {arguments[0]}");
    }

    private void SetOption(string name, string value) =>
        Check(_native!.SetOptionString(_handle, name, value), $"设置 {name}");

    private void ConfigureApplicationInput()
    {
        // The application owns the parent HWND and fullscreen state. Native
        // input only requests managed actions; no mpv fullscreen command runs.
        // https://mpv.io/manual/stable/#input-sections
        var client = Marshal.PtrToStringUTF8(_native!.ClientName(_handle));
        if (string.IsNullOrWhiteSpace(client) || client.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new InvalidOperationException("无法识别 libmpv 输入客户端。");

        var bindings = new (string Key, string Action)[]
        {
            ("f", "toggle-fullscreen"), ("F", "toggle-fullscreen"), ("Shift+f", "toggle-fullscreen"),
            ("F11", "toggle-fullscreen"), ("Alt+ENTER", "toggle-fullscreen"),
            ("ESC", "exit-fullscreen"), ("MBTN_LEFT_DBL", "toggle-fullscreen"),
            ("h", "toggle-controls"), ("H", "toggle-controls"), ("Shift+h", "toggle-controls"),
            ("SPACE", "toggle-pause"), ("LEFT", "seek-back"), ("RIGHT", "seek-forward"),
            ("UP", "volume-up"), ("DOWN", "volume-down"),
            ("m", "toggle-mute"), ("M", "toggle-mute")
        };
        var fixedMouse = new (string Key, string Action)[]
        {
            ("MBTN_LEFT", "video-click"), ("MBTN_LEFT_DBL", "toggle-fullscreen"),
            ("MBTN_RIGHT", "video-menu"), ("WHEEL_UP", "volume-up"), ("WHEEL_DOWN", "volume-down")
        };
        var configured = (_customShortcuts ?? bindings).Concat(fixedMouse).GroupBy(binding => binding.Key, StringComparer.Ordinal).Select(group => group.Last());
        var contents = string.Join('\n', configured.Select(binding =>
            $"{binding.Key} {(IsRepeatableAction(binding.Action) ? "repeatable " : "")}script-message-to {client} localplayer-action {binding.Action}"));
        // Force bindings remain enabled with input-default-bindings=no. An
        // exclusive section prevents other native bindings from taking over.
        CommandCore("define-section", "localplayer_app", contents, "force");
        CommandCore("enable-section", "localplayer_app", "exclusive");
    }

    private void ProcessClientMessage(IntPtr data)
    {
        if (data == IntPtr.Zero)
            return;
        var message = Marshal.PtrToStructure<MpvClientMessageEvent>(data);
        if (message.ArgumentCount != 2 || message.Arguments == IntPtr.Zero)
            return;

        // mpv owns these pointers until the next mpv_wait_event. Copy the UTF-8
        // strings now, and dispatch only the application's exact allowlist.
        var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(message.Arguments));
        if (!string.Equals(name, "localplayer-action", StringComparison.Ordinal))
            return;
        var action = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(message.Arguments, IntPtr.Size));
        if (action is not null && AllowedUserActions.Contains(action))
            InvokeSubscriber(() => UserActionRequested?.Invoke(action));
    }

    private void SetOptionalOption(string name, string value)
    {
        var result = _native!.SetOptionString(_handle, name, value);
        // Builds without Lua omit these script options entirely.
        if (result != -5) // MPV_ERROR_OPTION_NOT_FOUND
            Check(result, $"设置 {name}");
    }

    private void SetProperty(string name, string value) =>
        Check(_native!.SetPropertyString(_handle, name, value), $"设置 {name}");

    private void Check(int result, string operation)
    {
        if (result < 0)
            throw new InvalidOperationException($"{operation}失败：{_native!.DescribeError(result)}（{result}）");
    }

    private string? ReadString(string property)
    {
        var pointer = _native!.GetPropertyString(_handle, property);
        if (pointer == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { _native.Free(pointer); }
    }

    private double ReadNumber(string property, double fallback = 0) =>
        double.TryParse(ReadString(property), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) ? value : fallback;

    private PlayerSnapshot ReadSnapshot()
    {
        ReadSubtitleTracks();

        var sid = ReadString("sid");
        var selected = long.TryParse(sid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : -1;
        var decoder = ReadString("hwdec-current");
        return new PlayerSnapshot(
            ReadString("pause") == "yes",
            Math.Max(0, ReadNumber("time-pos")),
            Math.Max(0, ReadNumber("duration")),
            ReadNumber("volume", 100),
            ReadNumber("speed", 1),
            decoder ?? "no",
            _subtitleTracks,
            selected)
        {
            SubtitleRevision = _subtitleRevision,
            UnsupportedHardwareCodec = decoder == "no"
                ? _hardwareCodecs.UnsupportedCodec(_videoSettings.DecoderMode, decoder, ReadString("video-format"))
                : null,
            SelectedSecondarySubtitleId = long.TryParse(ReadString("secondary-sid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var secondary) ? secondary : -1
        };
    }

    private IReadOnlyList<SubtitleTrack> ReadSubtitleTracks()
    {
        if (_subtitleTracksDirty)
        {
            var tracks = ReadString("track-list");
            if (!string.Equals(tracks, _trackJson, StringComparison.Ordinal))
            {
                _trackJson = tracks;
                _subtitleTracks = ParseSubtitleTracks(tracks);
            }
            _subtitleTracksDirty = false;
        }
        return _subtitleTracks;
    }

    private static IReadOnlyList<SubtitleTrack> ParseSubtitleTracks(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return Array.Empty<SubtitleTrack>();

        try
        {
            // Complex properties serialize as JSON in mpv's m_option_type_node.
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return Array.Empty<SubtitleTrack>();

            var tracks = new List<SubtitleTrack>();
            foreach (var track in document.RootElement.EnumerateArray())
            {
                if (!track.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                    type.GetString() != "sub" || !track.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var trackId))
                    continue;

                var title = GetJsonString(track, "title");
                if (string.IsNullOrWhiteSpace(title))
                {
                    var externalName = GetJsonString(track, "external-filename");
                    title = string.IsNullOrWhiteSpace(externalName) ? $"字幕 {trackId}" : Path.GetFileName(externalName);
                }

                tracks.Add(new SubtitleTrack(trackId, title, GetJsonString(track, "lang"),
                    track.TryGetProperty("external", out var external) && external.ValueKind == JsonValueKind.True,
                    GetJsonString(track, "external-filename")) { Codec = GetJsonString(track, "codec") });
            }
            return tracks.AsReadOnly();
        }
        catch (JsonException)
        {
            return Array.Empty<SubtitleTrack>();
        }
    }

    private static string GetJsonString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private void EventLoop()
    {
        var dirty = true;
        var lastSnapshot = Stopwatch.GetTimestamp();
        try
        {
            while (!_stopRequested)
            {
                // The handle remains alive until this loop's finally block.
                var pointer = _native!.WaitEvent(_handle, 0.1);
                var current = Marshal.PtrToStructure<MpvEvent>(pointer);
                if (_stopRequested)
                    break;

                switch (current.EventId)
                {
                    case 1: // MPV_EVENT_SHUTDOWN
                        return;
                    case 2: // MPV_EVENT_LOG_MESSAGE
                        ProcessRendererLog(current.Data);
                        break;
                    case 6: // MPV_EVENT_START_FILE
                        ProcessStartFile(current.Data);
                        dirty = true;
                        break;
                    case 7: // MPV_EVENT_END_FILE
                        ProcessEndFile(current.Data);
                        dirty = true;
                        break;
                    case 8: // MPV_EVENT_FILE_LOADED
                        dirty = true;
                        ProcessFileLoaded();
                        break;
                    case 16: // MPV_EVENT_CLIENT_MESSAGE
                        ProcessClientMessage(current.Data);
                        break;
                    case 17: // MPV_EVENT_VIDEO_RECONFIG
                        dirty = true;
                        break;
                    case 18: // MPV_EVENT_AUDIO_RECONFIG
                        RefreshAudioChannelFilter();
                        dirty = true;
                        break;
                    case 21: // MPV_EVENT_PLAYBACK_RESTART
                    case 22: // MPV_EVENT_PROPERTY_CHANGE
                        if (current.ReplyUserdata == DroppedFilesObserver) ProcessDropProperty(current.Data);
                        if (current.ReplyUserdata == _trackListObserver)
                            lock (_gate) _subtitleTracksDirty = true;
                        if (current.ReplyUserdata == _secondaryTextObserver || current.ReplyUserdata == _overlaySizeObserver)
                            lock (_gate) RefreshSecondaryOverlay();
                        dirty = true;
                        break;
                    case 24: // MPV_EVENT_QUEUE_OVERFLOW: START/LOADED may have been dropped.
                        BeginOverflowRecovery();
                        dirty = true;
                        break;
                }

                if (_recoverySession is not null && TryRecoverOverflow()) dirty = true;
                var elapsed = Stopwatch.GetElapsedTime(lastSnapshot);
                if (((dirty || _refreshEnhancement) && elapsed.TotalMilliseconds >= 200) || elapsed.TotalSeconds >= 1)
                {
                    PlayerSnapshot? snapshot = null;
                    lock (_gate)
                    {
                        if (!_disposed && _initialized)
                        {
                            RefreshAudioChannelFilterCore();
                            snapshot = ReadSessionSnapshot();
                            if (snapshot is not null)
                            {
                                snapshot = snapshot with { Enhancement = UpdateEnhancement(snapshot) };
                                CheckAudioOutput(snapshot);
                            }
                            else _refreshEnhancement = false;
                        }
                    }
                    if (snapshot is not null)
                        InvokeSubscriber(() => SnapshotChanged?.Invoke(snapshot));
                    dirty = false;
                    lastSnapshot = Stopwatch.GetTimestamp();
                }

                while (_errors.TryDequeue(out var failure))
                    PublishFailure(failure);
            }
        }
        catch (Exception ex)
        {
            if (!_stopRequested)
                PublishFailure(new PlaybackFailure(null, $"播放状态监听失败：{ex.Message}"));
        }
        finally
        {
            lock (_gate)
            {
                _initialized = false;
                ReleaseNative();
                _eventThread = null;
            }
        }
    }

    private static void InvokeSubscriber(Action? action)
    {
        try { action?.Invoke(); }
        catch (Exception ex) { Debug.WriteLine($"播放器事件订阅者异常：{ex}"); }
    }

    private void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized || _handle == IntPtr.Zero)
            throw new InvalidOperationException("播放内核尚未初始化。");
    }

    private static string ExistingFile(string path, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"找不到{kind}文件：{path}", path);
        return path;
    }

    private static void EnsureFinite(double value, string name)
    {
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(name, "数值必须是有限数。");
    }

    private static string Number(double number) => number.ToString("R", CultureInfo.InvariantCulture);

    // Taking _gate can itself block behind a native command, even before Join.
    // Keep the whole wait off the Dispatcher. Native teardown stays on the
    // event worker, and every caller waits for that same worker to finish.
    public ValueTask DisposeAsync() => new(Task.Run(Dispose));

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            thread = _eventThread;
            if (!_disposed)
            {
                _disposed = true;
                _initialized = false;
                _currentSession = null;
                _stopRequested = true;
                if (_handle != IntPtr.Zero)
                    _native!.Wakeup(_handle);
                if (thread is null)
                    ReleaseNative();
            }
        }

        // The worker owns native teardown. Never destroy a handle concurrently
        // with mpv_wait_event(), and never unload the DLL while it is executing.
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join();
        GC.SuppressFinalize(this);
    }

    private void ReleaseNative()
    {
        _currentSession = null;
        _recoverySession = null;
        _amdRenderer = false;
        ResetFileEnhancement();
        _eventEntryId = -1;
        _channelFilterInstalled = false;
        _channelFilterSource = null;
        _subtitleTracksDirty = true;
        _trackJson = null;
        _subtitleTracks = Array.Empty<SubtitleTrack>();
        if (_handle != IntPtr.Zero)
        {
            _native!.TerminateDestroy(_handle);
            _handle = IntPtr.Zero;
        }
        _native?.Dispose();
        _native = null;
    }
}
