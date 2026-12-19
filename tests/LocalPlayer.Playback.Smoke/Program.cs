using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using LocalPlayer.Playback;
using LocalPlayer.Subtitles;

internal static partial class Program
{
    private static PlayerSnapshot? _latest;
    private static int _fileLoaded;
    private static int _ended;
    private static readonly ConcurrentQueue<string> Errors = new();
    private static readonly ConcurrentQueue<string> UserActions = new();
    private static readonly List<object> Checks = new();
    private static readonly Dictionary<string, string?> Diagnostics = new();
    private static readonly List<object> StyleEvidence = new();
    private static readonly List<object> VideoSettingsEvidence = new();
    private static int _exitCode;

    [STAThread]
    public static int Main(string[] args)
    {
        var root = args.Length > 0 ? Path.GetFullPath(args[0]) : Directory.GetCurrentDirectory();
        var disposeOnDispatcher = args.Contains("--dispose-on-dispatcher", StringComparer.Ordinal);
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        using var host = new HwndSource(new HwndSourceParameters("LocalPlayer playback smoke host")
        {
            Width = 640,
            Height = 360,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, deliberately hidden.
            ExtendedWindowStyle = 0x00000080 // WS_EX_TOOLWINDOW
        });

        dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(root, host.Handle, disposeOnDispatcher); }
            catch (Exception ex) { Console.Error.WriteLine(ex); _exitCode = 1; }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        }));
        Dispatcher.Run();
        return _exitCode;
    }

    private static async Task RunAsync(string root, IntPtr window, bool disposeOnDispatcher)
    {
        var directory = Path.Combine(root, "artifacts", "smoke");
        Directory.CreateDirectory(directory);
        var video = Path.Combine(directory, "同名字幕演示.avi");
        var chinese = Path.Combine(directory, "同名字幕演示.zh-CN.srt");
        var english = Path.Combine(directory, "同名字幕演示.en.srt");
        var screenshot = Path.Combine(directory, "playback-screenshot.png");
        var h264Video = Path.Combine(directory, "h264-yuv420p.mp4");
        var player = new MpvPlayer();
        player.SnapshotChanged += snapshot => Volatile.Write(ref _latest, snapshot);
        player.FileLoaded += () => Interlocked.Increment(ref _fileLoaded);
        player.PlaybackEnded += () => Interlocked.Increment(ref _ended);
        player.Error += error => Errors.Enqueue(error);
        player.UserActionRequested += action => UserActions.Enqueue(action);
        string? failure = null;
        var disposeMilliseconds = 0L;

        try
        {
            await Check("generate H.264 yuv420p fixture from local AVI", async () =>
            {
                await Task.Run(() => EncodeVideoFixture(video, h264Video, "mp4", "libx264", "preset=veryfast,crf=23,bf=0"));
                await File.WriteAllTextAsync(Path.Combine(directory, "h264-fixture-source.json"),
                    JsonSerializer.Serialize(new
                    {
                        generatedLocally = true,
                        source = video,
                        output = h264Video,
                        encoder = "libx264",
                        pixelFormat = "yuv420p",
                        options = "of=mp4; ovc=libx264; ovcopts=preset=veryfast,crf=23,bf=0; vf=format=fmt=yuv420p; sub-auto=no; sid=no",
                        purpose = "Verify a codec with a hardware decoding path using the same libmpv build."
                    }, new JsonSerializerOptions { WriteIndented = true }));
            });

            await Check("initialize and explicit engine options", () =>
            {
                player.ApplyVideoSettings(new VideoPlaybackSettings { DecoderMode = "no", QualityPreset = "light" });
                player.Initialize(window);
                Require(player.IsInitialized, "Initialize did not create a player.");
                Require(ReadProperty(player, "hwdec") == "no", "Cached decoder preference was not applied at initialization.");
                AssertRenderOptions(player, "light");
                Diagnostics["video/initial-cached-decoder"] = ReadProperty(player, "hwdec");
                Diagnostics["video/initial-cached-preset"] = "light";
                player.ApplyVideoSettings(new VideoPlaybackSettings());
                AssertRenderOptions(player, "balanced");
                foreach (var option in new[]
                {
                    "config", "load-scripts", "sub-auto", "hwdec", "hwdec-codecs", "hwdec-software-fallback",
                    "drag-and-drop", "input-builtin-drag-and-drop", "gpu-api"
                })
                    Diagnostics[option] = ReadProperty(player, "options/" + option);
                Diagnostics["mpv-version"] = ReadProperty(player, "mpv-version");
                Require(Diagnostics["config"] == "no", "User config was enabled.");
                Require(Diagnostics["load-scripts"] == "no", "User scripts were enabled.");
                Require(Diagnostics["sub-auto"] == "no", "Engine auto subtitle loading bypasses application matching.");
                Require(Diagnostics["hwdec"] == "auto", "Hardware decoding was not requested.");
                Require(Diagnostics["drag-and-drop"] == "auto" && Diagnostics["input-builtin-drag-and-drop"] == "no",
                    "Drop reporting must be enabled while automatic loading stays disabled.");
                return Task.CompletedTask;
            });

            await Check("open Chinese filename and advance playback", async () =>
            {
                player.Open(video);
                await WaitUntil(() => Volatile.Read(ref _fileLoaded) > 0 && Latest.Duration > 8 && Latest.Position > 0.4,
                    "File never loaded or playback did not advance.");
                Require(Latest.Duration < 12, $"Unexpected duration: {Latest.Duration}.");
                Require(string.Equals(player.CurrentPath, video, StringComparison.OrdinalIgnoreCase), "CurrentPath differs from loaded file.");
                Require(Latest.SubtitleTracks.Count == 0, "Subtitles were loaded outside application policy.");
                Diagnostics["active-hardware-decoder"] = Latest.HardwareDecoder;
                Diagnostics["hardware-test-note"] = "The RGB24 AVI exercises software decoding; the H.264 diagnostics independently check accelerated decoding when available.";
            });

            await Check("pause freezes playback", async () =>
            {
                player.SetPause(true);
                await WaitUntil(() => Latest.IsPaused, "Pause did not take effect.");
                await Task.Delay(250);
                var start = Latest.Position;
                await Task.Delay(650);
                Require(Math.Abs(Latest.Position - start) < 0.12, $"Paused position moved from {start} to {Latest.Position}.");
            });

            await Check("manual hardware modes fall back safely for unsupported RGB24 codec", async () =>
            {
                Require(double.TryParse(ReadProperty(player, "time-pos"), NumberStyles.Float, CultureInfo.InvariantCulture, out var position),
                    "Could not capture fallback test position.");
                foreach (var mode in new[] { "d3d11va", "d3d11va-copy" })
                {
                    player.ApplyVideoSettings(new VideoPlaybackSettings { DecoderMode = mode, EnhancementMode = "amd" });
                    await Task.Delay(250);
                    await WaitUntil(() => ReadProperty(player, "seeking") == "no" && ReadProperty(player, "hwdec-current") == "no",
                        "Unsupported raw codec did not fall back to software decoding.");
                    await WaitUntil(() => Latest.UnsupportedHardwareCodec == "RAWVIDEO" &&
                        Latest.Enhancement is { RequestedMode: "amd", Active: false } &&
                        Latest.Enhancement.Description.Contains("RAWVIDEO 格式不支持硬解"),
                        "VideoSR did not identify the unsupported video format.");
                    Diagnostics["unsupported/" + mode] = Latest.Enhancement.Description;
                    Require(ReadProperty(player, "pause") == "yes" && NearProperty(player, "time-pos", position),
                        "Software fallback changed paused playback state.");
                    VideoSettingsEvidence.Add(new { kind = "unsupported-codec-fallback", codec = ReadProperty(player, "video-format"),
                        requested = mode, actual = ReadProperty(player, "hwdec-current"), position = ReadProperty(player, "time-pos") });
                }
                player.ApplyVideoSettings(new() { DecoderMode = "no", EnhancementMode = "amd" });
                await WaitUntil(() => Latest.UnsupportedHardwareCodec is null &&
                    !Latest.Enhancement.Description.Contains("格式不支持"), "Manual software choice was labeled unsupported.");
                player.ApplyVideoSettings(new VideoPlaybackSettings());
                Require(Errors.IsEmpty, "Unsupported codec fallback emitted a playback error.");
            });

            await Check("native input section requests managed allowlisted actions", async () =>
            {
                Require(ReadProperty(player, "options/input-vo-keyboard") == "yes", "Native video keyboard input was not enabled.");
                Require(ReadProperty(player, "options/input-default-bindings") == "no", "Default input bindings were enabled.");
                Require(ReadProperty(player, "options/input-builtin-bindings") == "no", "Built-in input bindings were enabled.");
                var observed = new List<object>();
                foreach (var binding in new (string Key, string Action)[]
                {
                    ("f", "toggle-fullscreen"), ("F", "toggle-fullscreen"), ("Shift+f", "toggle-fullscreen"),
                    ("F11", "toggle-fullscreen"), ("Alt+ENTER", "toggle-fullscreen"),
                    ("ESC", "exit-fullscreen"), ("MBTN_LEFT_DBL", "toggle-fullscreen"),
                    ("h", "toggle-controls"), ("H", "toggle-controls"), ("Shift+h", "toggle-controls"),
                    ("SPACE", "toggle-pause"), ("LEFT", "seek-back"), ("RIGHT", "seek-forward"),
                    ("UP", "volume-up"), ("DOWN", "volume-down"),
                    ("m", "toggle-mute"), ("M", "toggle-mute")
                })
                {
                    InvokePlayerCommand(player, "keypress", binding.Key);
                    await WaitUntil(() => !UserActions.IsEmpty, "Native key did not request an action: " + binding.Key);
                    Require(UserActions.TryDequeue(out var action) && action == binding.Action, "Incorrect action for " + binding.Key);
                    observed.Add(new { binding.Key, binding.Action });
                }

                // The bridge signals UI intent; it never changes mpv's own
                // fullscreen/pause state or executes arbitrary client messages.
                Require(ReadProperty(player, "fullscreen") == "no" && Latest.IsPaused,
                    "Native input changed playback/fullscreen instead of requesting a managed action.");
                InvokePlayerCommand(player, "script-message", "localplayer-action", "quit");
                InvokePlayerCommand(player, "script-message", "other-client-action", "toggle-fullscreen");
                InvokePlayerCommand(player, "script-message", "localplayer-action", "toggle-fullscreen", "extra");
                InvokePlayerCommand(player, "keypress", "q");
                await Task.Delay(250);
                Require(UserActions.IsEmpty && player.IsInitialized, "Unknown messages/default shortcuts reached application actions.");
                Diagnostics["input/section"] = "localplayer_app (force, exclusive)";
                Diagnostics["input/key-action-roundtrips"] = JsonSerializer.Serialize(observed);
                Diagnostics["input/mpv-fullscreen-after-keypress"] = ReadProperty(player, "fullscreen");
            });

            await Check("native seek and volume keys repeat until release, toggles fire once and separate taps remain independent", async () =>
            {
                var delayText = ReadProperty(player, "options/input-ar-delay");
                var rateText = ReadProperty(player, "options/input-ar-rate");
                Require(int.TryParse(delayText, out var repeatDelay) && repeatDelay == 350, "Expected a 350 ms native repeat delay.");
                Require(int.TryParse(rateText, out var repeatRate) && repeatRate == 8, "Expected eight native repeats per second.");
                var holdMilliseconds = Math.Max(1000, repeatDelay + 800);
                var evidence = new List<object>();
                foreach (var binding in new (string Key, string Action)[]
                {
                    ("F11", "toggle-fullscreen"), ("f", "toggle-fullscreen"), ("h", "toggle-controls"),
                    ("LEFT", "seek-back"), ("RIGHT", "seek-forward"),
                    ("UP", "volume-up"), ("DOWN", "volume-down")
                })
                {
                    Require(UserActions.IsEmpty, "Unexpected action remained before the hold test.");
                    InvokePlayerCommand(player, "keydown", binding.Key);
                    try
                    {
                        await WaitUntil(() => !UserActions.IsEmpty, "Held key produced no initial action: " + binding.Key);
                        await Task.Delay(holdMilliseconds);
                    }
                    finally { InvokePlayerCommand(player, "keyup", binding.Key); }
                    await Task.Delay(150);
                    var actions = new List<string>();
                    while (UserActions.TryDequeue(out var action)) actions.Add(action);
                    bool arrow = binding.Key is "LEFT" or "RIGHT" or "UP" or "DOWN";
                    Require((arrow ? actions.Count >= 3 : actions.Count == 1) && actions.All(item => item == binding.Action),
                        $"Unexpected actions while holding {binding.Key}: {string.Join(", ", actions)}.");
                    if (arrow)
                    {
                        // After draining events already queued at keyup, wait two
                        // more repeat intervals to detect a stuck native key.
                        await Task.Delay(2000 / repeatRate);
                        Require(UserActions.IsEmpty, $"Input continued after releasing {binding.Key}.");
                    }
                    evidence.Add(new { key = binding.Key, action = binding.Action, holdMilliseconds, actionCount = actions.Count });
                }

                var separatePressEvidence = new List<object>();
                foreach (var binding in new (string Key, string Action)[]
                {
                    ("F11", "toggle-fullscreen"), ("LEFT", "seek-back"), ("RIGHT", "seek-forward"),
                    ("UP", "volume-up"), ("DOWN", "volume-down")
                })
                {
                    InvokePlayerCommand(player, "keypress", binding.Key);
                    InvokePlayerCommand(player, "keypress", binding.Key);
                    await WaitUntil(() => UserActions.Count >= 2, "Two independent presses were incorrectly debounced: " + binding.Key);
                    await Task.Delay(150);
                    Require(UserActions.TryDequeue(out var first) && first == binding.Action
                        && UserActions.TryDequeue(out var second) && second == binding.Action
                        && UserActions.IsEmpty, "Independent presses produced an unexpected action sequence: " + binding.Key);
                    separatePressEvidence.Add(new { key = binding.Key, action = binding.Action, actionCount = 2 });
                }
                Diagnostics["input/auto-repeat-delay-ms"] = repeatDelay.ToString(CultureInfo.InvariantCulture);
                Diagnostics["input/auto-repeat-rate"] = repeatRate.ToString(CultureInfo.InvariantCulture);
                Diagnostics["input/key-holds"] = JsonSerializer.Serialize(evidence);
                Diagnostics["input/rapid-independent-fullscreen-actions"] = "2";
                Diagnostics["input/rapid-independent-key-actions"] = JsonSerializer.Serialize(separatePressEvidence);
                Diagnostics["input/default-script-message-repeatable"] = "no";
                Diagnostics["input/repeatability-source"] = "https://github.com/mpv-player/mpv/blob/v0.41.0/player/command.c#L7039 ; https://github.com/mpv-player/mpv/blob/v0.41.0/input/cmd.c#L567";
            });

            await Check("absolute seek, speed and volume", async () =>
            {
                player.Seek(4);
                player.SetSpeed(1.5);
                player.SetVolume(37);
                await WaitUntil(() => Math.Abs(Latest.Position - 4) < 0.3 && Math.Abs(Latest.Speed - 1.5) < 0.01
                    && Math.Abs(Latest.Volume - 37) < 0.1, "Seek/speed/volume did not reach requested state.");
            });

            await Check("subtitle candidates preserve selection and expose full paths", async () =>
            {
                player.AddSubtitle(chinese, false);
                await WaitUntil(() => Latest.SubtitleTracks.Count == 1, "Chinese subtitle was not discovered in track-list.");
                Require(Latest.SelectedSubtitleId == -1, "Adding an unselected candidate selected it.");
                var track = Latest.SubtitleTracks.Single();
                Require(track.Title == Path.GetFileName(chinese), "Subtitle display title was not preserved.");
                Require(track.IsExternal && string.Equals(track.ExternalPath, chinese, StringComparison.OrdinalIgnoreCase), "External subtitle path missing.");
                player.SelectSubtitle(track.Id);
                await WaitUntil(() => Latest.SelectedSubtitleId == track.Id, "Could not select Chinese subtitle.");
                player.AddSubtitle(english, false);
                await WaitUntil(() => Latest.SubtitleTracks.Count == 2, "English candidate missing.");
                Require(Latest.SelectedSubtitleId == track.Id, "Adding English candidate stole selection.");
            });

            await Check("select, disable, reload and manually change subtitle encoding", async () =>
            {
                var englishTrack = Latest.SubtitleTracks.Single(track => track.Title == Path.GetFileName(english));
                player.SelectSubtitle(englishTrack.Id);
                await WaitUntil(() => Latest.SelectedSubtitleId == englishTrack.Id, "English selection failed.");
                player.SelectSubtitle(-1);
                await WaitUntil(() => Latest.SelectedSubtitleId == -1, "Subtitle disable failed.");
                player.AddSubtitle(chinese, true);
                await WaitUntil(() => SelectedTrack?.Title == Path.GetFileName(chinese), "cached add did not select Chinese subtitle.");
                Require(Latest.SubtitleTracks.Count == 2, "cached add duplicated an existing subtitle.");
                player.SetSubtitleEncoding("gb18030");
                Require(ReadProperty(player, "options/sub-codepage") == "+gb18030", "Manual encoding is not forced.");
                player.SetSubtitleEncoding("auto");
                player.ReloadSubtitle(Latest.SelectedSubtitleId);
                await WaitUntil(() => SelectedTrack?.Title == Path.GetFileName(chinese) && Latest.SubtitleTracks.Count == 2,
                    "Reload lost the selected subtitle.");
                player.SetSubtitleDelay(0.25);
                Require(ReadProperty(player, "sub-delay") == "0.250000", "Subtitle delay did not update.");
                player.SetSubtitleDelay(0);
            });

            await Check("PNG screenshot contains a decoded video frame", async () =>
            {
                player.Seek(1.5);
                await WaitUntil(() => Math.Abs(Latest.Position - 1.5) < 0.3, "Screenshot seek failed.");
                player.Screenshot(screenshot);
                await WaitUntil(() => File.Exists(screenshot) && new FileInfo(screenshot).Length > 100, "Screenshot was not saved.");
                using var stream = File.OpenRead(screenshot);
                Span<byte> signature = stackalloc byte[8];
                stream.ReadExactly(signature);
                Require(signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Screenshot is not a PNG.");
                stream.Position = 0;
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Require(frame.PixelWidth > 0 && frame.PixelHeight > 0, "PNG has no pixel data.");
                Diagnostics["screenshot-size"] = $"{frame.PixelWidth}x{frame.PixelHeight}";
            });

            await VerifySubtitleStylesAsync(player, directory);

            await Check("remove external subtitle", async () =>
            {
                var englishTrack = Latest.SubtitleTracks.Single(track => track.Title == Path.GetFileName(english));
                player.RemoveSubtitle(englishTrack.Id);
                await WaitUntil(() => Latest.SubtitleTracks.Count == 1, "sub-remove did not remove external track.");
            });

            await Check("natural EOF raises PlaybackEnded", async () =>
            {
                player.SetSpeed(2);
                player.Seek(9);
                player.SetPause(false);
                await WaitUntil(() => Volatile.Read(ref _ended) > 0, "PlaybackEnded was not raised at EOF.");
            });

            await Check("Open startSeconds works after EOF", async () =>
            {
                var previousLoads = Volatile.Read(ref _fileLoaded);
                player.Open(video, 3);
                await WaitUntil(() => Volatile.Read(ref _fileLoaded) > previousLoads && Latest.Position >= 3 && Latest.Duration > 8,
                    "Opening with a start position failed.");
                player.SetPause(true);
                await WaitUntil(() => Latest.IsPaused, "Could not pause the reopened file.");
                Require(Errors.IsEmpty, "Native playback emitted errors: " + string.Join("; ", Errors));
            });

            await Check("RealVideo identifies its unsupported hardware format and stays playable in software", async () =>
            {
                var realVideo = Path.Combine(directory, "rv20.rmvb");
                // The RM muxer uses the encoder time base to timestamp packets.
                await Task.Run(() => EncodeVideoFixture(h264Video, realVideo, "rm", "rv20", "time_base=1/10"));
                player.ApplyVideoSettings(new() { DecoderMode = "d3d11va", EnhancementMode = "amd" });
                var session = player.Open(realVideo, waitForSubtitles: true);
                await WaitUntil(() => Latest.Session == session && Latest is
                    { IsPaused: true, HardwareDecoder: "no", UnsupportedHardwareCodec: "RealVideo (RV20)" } &&
                    !Latest.Enhancement.Active && Latest.Enhancement.Description.Contains("RealVideo (RV20) 格式不支持硬解"),
                    "Wrong RealVideo decoder or missing unsupported format explanation.");
                Require(ReadProperty(player, "video-format") == "rv20", "Expected an actual RealVideo track.");
                Diagnostics["unsupported/realvideo"] = Latest.Enhancement.Description;
                player.SetPause(false);
                await WaitUntil(() => Latest.Session == session && Latest.Position > 0.1, "RealVideo did not play.");
                player.ApplyVideoSettings(new());
            });

            await Check("play H.264 sample and record actual hardware decoding", async () =>
            {
                var previousLoads = Volatile.Read(ref _fileLoaded);
                player.Open(h264Video);
                await WaitUntil(() => Volatile.Read(ref _fileLoaded) > previousLoads &&
                    double.TryParse(ReadProperty(player, "time-pos"), NumberStyles.Float, CultureInfo.InvariantCulture, out var position)
                    && position > 0.4 && Latest.Duration > 8,
                    "H.264 sample did not advance playback.");
                foreach (var property in new[]
                {
                    "video-codec", "video-format", "video-params/pixelformat", "video-params/hw-pixelformat",
                    "hwdec-current", "hwdec-interop", "current-vo"
                })
                    Diagnostics["h264/" + property] = ReadProperty(player, property);
                var codec = Diagnostics["h264/video-format"] ?? Diagnostics["h264/video-codec"] ?? "";
                Require(codec.Contains("h264", StringComparison.OrdinalIgnoreCase) || codec.Contains("H.264", StringComparison.OrdinalIgnoreCase),
                    "Encoded sample did not decode as H.264: " + codec);
                Require(Errors.IsEmpty, "H.264 playback emitted errors: " + string.Join("; ", Errors));
                var decoder = Diagnostics["h264/hwdec-current"] ?? "no";
                Require(Latest.UnsupportedHardwareCodec is null, "Format warning leaked from RealVideo to H.264.");
                Diagnostics["h264/hardware-accelerated"] = decoder != "no" ? "yes" : "no";
                Diagnostics["h264/result"] = decoder != "no"
                    ? "Hardware decoding is active for the generated H.264 sample."
                    : "H.264 playback succeeded via software fallback on this machine; hardware acceleration was requested but is not active.";
                Console.WriteLine("H264 decoder: " + decoder);
                player.SetPause(true);
                await WaitUntil(() => Latest.IsPaused, "Could not pause H.264 before disposal.");
            });

            await VerifyVideoSettingsAsync(player, directory, chinese);

            await Check("independent silent thumbnail extraction preserves the active player", async () =>
            {
                var position = ReadProperty(player, "time-pos");
                using var thumbnails = new ThumbnailService();
                var avi = await thumbnails.GetThumbnailAsync(video, 1);
                Require(avi is { Length: > 100 }, "AVI thumbnail extraction returned no image.");
                var h264 = await thumbnails.GetThumbnailAsync(h264Video, 3);
                Require(h264 is { Length: > 100 }, "H.264 thumbnail extraction returned no image.");
                await File.WriteAllBytesAsync(Path.Combine(directory, "thumbnail-avi.png"), avi!);
                await File.WriteAllBytesAsync(Path.Combine(directory, "thumbnail-h264.png"), h264!);
                Require(!avi!.SequenceEqual(h264!), "Distinct positions returned identical thumbnail PNGs.");
                Require(ReadProperty(player, "time-pos") == position && ReadProperty(player, "pause") == "yes",
                    "Thumbnail extraction changed the main player's position or pause state.");
                Diagnostics["thumbnail/avi-bytes"] = avi!.Length.ToString();
                Diagnostics["thumbnail/h264-bytes"] = h264!.Length.ToString();
            });

            await VerifyBasicFeaturesAsync(player, directory, h264Video, chinese, english);
            await VerifySessionOwnershipAsync(directory, video, h264Video);
            await VerifyAudioLayoutChangesAsync(directory, h264Video);
            await VerifyEnhancementsAsync(directory, video, h264Video);
            await VerifyPlayerLifecycleAsync(video);
            await VerifyThumbnailLifetimeAsync(video, h264Video);
        }
        catch (Exception ex)
        {
            failure = ex.ToString();
            _exitCode = 1;
        }
        finally
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                if (disposeOnDispatcher)
                    player.Dispose();
                else
                    await player.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                disposeMilliseconds = stopwatch.ElapsedMilliseconds;
                Require(!player.IsInitialized, "Disposed player remained initialized.");
                Checks.Add(new { name = "dispose without native thread hang", passed = true, milliseconds = disposeMilliseconds });
            }
            catch (Exception ex)
            {
                failure = (failure ?? "") + "\nDispose: " + ex;
                _exitCode = 1;
                Checks.Add(new { name = "dispose without native thread hang", passed = false, error = ex.Message });
            }

            var report = new
            {
                passed = failure is null,
                timestamp = DateTimeOffset.Now,
                video,
                screenshot,
                checks = Checks,
                diagnostics = Diagnostics,
                subtitleStyleEvidence = StyleEvidence,
                videoSettingsEvidence = VideoSettingsEvidence,
                errors = Errors.ToArray(),
                fileLoadedEvents = _fileLoaded,
                playbackEndedEvents = _ended,
                disposeMilliseconds,
                disposeMode = disposeOnDispatcher ? "owning STA dispatcher" : "background while dispatcher pumps",
                failure
            };
            var reportPath = Path.Combine(directory, "playback-report.json");
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"REPORT {reportPath}");
            if (failure is not null)
                Console.Error.WriteLine(failure);
        }
    }

    private static PlayerSnapshot Latest => Volatile.Read(ref _latest)
        ?? new PlayerSnapshot(false, 0, 0, 100, 1, "no", Array.Empty<SubtitleTrack>(), -1);

    private static SubtitleTrack? SelectedTrack => Latest.SubtitleTracks.FirstOrDefault(track => track.Id == Latest.SelectedSubtitleId);

    private static async Task Check(string name, Func<Task> action)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await action();
            Checks.Add(new { name, passed = true, milliseconds = stopwatch.ElapsedMilliseconds });
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            Checks.Add(new { name, passed = false, error = ex.Message, milliseconds = stopwatch.ElapsedMilliseconds });
            Console.WriteLine("FAIL " + name + ": " + ex.Message);
            throw;
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string failure, int milliseconds = 8000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > milliseconds)
                throw new TimeoutException(failure + " Latest: " + JsonSerializer.Serialize(Latest));
            await Task.Delay(50);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task VerifySubtitleStylesAsync(MpvPlayer player, string directory)
    {
        var srt = Path.Combine(directory, "style-test.srt");
        var ass = Path.Combine(directory, "style-test.ass");
        await File.WriteAllTextAsync(srt, "1\n00:00:00,000 --> 00:00:09,000\nSubtitle Style Test\n字幕样式验证\n");
        await File.WriteAllTextAsync(ass, """
            [Script Info]
            ScriptType: v4.00+
            PlayResX: 320
            PlayResY: 180
            ScaledBorderAndShadow: yes
            YCbCr Matrix: None

            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Default,Arial,24,&H00FF80FF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,1,0,2,8,8,15,1
            Style: Artwork,Arial,20,&H0000FF00,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:00.00,0:00:09.00,Default,,0,0,0,,ASS DESIGN
            Dialogue: 0,0:00:00.00,0:00:09.00,Artwork,,0,0,0,,{\an7\pos(12,12)\p1\bord0\shad0\c&H00FF00&}m 0 0 l 20 0 20 20 0 20{\p0}
            """);

        var originalId = Latest.SelectedSubtitleId;
        PixelFrame raw = null!;
        PixelFrame plain = null!;
        var style = new SubtitleStyleSettings
        {
            FontFamily = "Microsoft YaHei", FontSize = 72,
            TextColor = "#FFD54A", OutlineColor = "#142014", OutlineSize = 3,
            BackgroundEnabled = true, BackgroundColor = "#A0000000",
            VerticalPosition = 75, Bold = true
        };

        await Check("SRT font, color, size, outline, bold and position render visibly", async () =>
        {
            player.SelectSubtitle(-1);
            await WaitUntil(() => Latest.SelectedSubtitleId == -1, "Could not hide subtitles for comparison frame.");
            raw = await SaveFrame(player, Path.Combine(directory, "style-video-only.png"));
            player.AddSubtitle(srt, true);
            await WaitUntil(() => SelectedTrack?.ExternalPath == srt, "Style SRT was not selected.");
            player.ApplySubtitleStyle(new SubtitleStyleSettings());
            plain = await SaveFrame(player, Path.Combine(directory, "style-srt-default.png"));
            player.ApplySubtitleStyle(style);
            RecordStyleOptions(player, "style/srt");
            Require(ReadProperty(player, "sub-font") == style.FontFamily, "Font family did not apply.");
            Require(NearProperty(player, "sub-font-size", 72) && NearProperty(player, "sub-outline-size", 3)
                && NearProperty(player, "sub-pos", 75), "Font size, outline size or position did not apply.");
            Require(ReadProperty(player, "sub-color")?.EndsWith("FFD54A", StringComparison.OrdinalIgnoreCase) == true,
                "Subtitle color did not apply.");
            Require(ReadProperty(player, "sub-bold") == "yes", "Bold did not apply.");
            var styled = await SaveFrame(player, Path.Combine(directory, "style-srt-custom.png"));
            var baselineBounds = SubtitleBounds(raw, plain);
            var customBounds = SubtitleBounds(raw, styled);
            var goldenPixels = CountChangedColor(raw, styled, (r, g, b) => r > 190 && g > 130 && b < 130);
            Require(goldenPixels > 60, "Custom golden subtitle text is not visible.");
            Require(customBounds.Height > baselineBounds.Height * 1.2, "Larger font did not enlarge rendered subtitles.");
            Require(customBounds.Top < baselineBounds.Top - 8, "Vertical position did not move subtitles upward.");
            StyleEvidence.Add(new { kind = "SRT", baseline = "style-srt-default.png", custom = "style-srt-custom.png",
                baselineBounds, customBounds, goldenPixels, changedPixels = Difference(plain, styled) });
        });

        await Check("subtitle background toggle changes rendered box", async () =>
        {
            var withBackground = await SaveFrame(player, Path.Combine(directory, "style-srt-background.png"));
            Require(ReadProperty(player, "sub-border-style") == "background-box", "Background box was not enabled.");
            Require(ReadProperty(player, "sub-back-color")?.Equals("#A0000000", StringComparison.OrdinalIgnoreCase) == true,
                "Background color/alpha did not apply.");
            player.ApplySubtitleStyle(style with { BackgroundEnabled = false });
            var withoutBackground = await SaveFrame(player, Path.Combine(directory, "style-srt-no-background.png"));
            var changedPixels = Difference(withBackground, withoutBackground);
            Require(changedPixels > 100, "Background toggle did not visibly change subtitle pixels.");
            StyleEvidence.Add(new { kind = "background", enabled = "style-srt-background.png", disabled = "style-srt-no-background.png", changedPixels });
        });

        await Check("ASS preserve and force modes retain authored drawing effects", async () =>
        {
            var srtId = Latest.SubtitleTracks.Single(track => track.ExternalPath == srt).Id;
            player.RemoveSubtitle(srtId);
            player.AddSubtitle(ass, true);
            await WaitUntil(() => SelectedTrack?.ExternalPath == ass, "ASS fixture was not selected.");
            var assStyle = style with { TextColor = "#40E0FF", BackgroundEnabled = false, VerticalPosition = 60, OverrideAssStyles = false };
            player.ApplySubtitleStyle(assStyle);
            RecordStyleOptions(player, "style/ass-preserve");
            Require(ReadProperty(player, "sub-ass-override") == "no", "ASS preservation mode was not enabled.");
            var preserved = await SaveFrame(player, Path.Combine(directory, "style-ass-preserved.png"));
            var authoredPinkPixels = CountChangedColor(raw, preserved, (r, g, b) => r > 180 && b > 180 && g > 60 && g < 180);
            Require(authoredPinkPixels > 60, "Original pink ASS style was not preserved.");

            player.ApplySubtitleStyle(assStyle with { OverrideAssStyles = true });
            RecordStyleOptions(player, "style/ass-force");
            Require(ReadProperty(player, "sub-ass-override") == "force", "ASS override did not use selective force mode.");
            var overridden = await SaveFrame(player, Path.Combine(directory, "style-ass-overridden.png"));
            var cyanPixels = CountChangedColor(raw, overridden, (r, g, b) => r < 130 && g > 150 && b > 190);
            Require(cyanPixels > 30, "User cyan style was not rendered on ASS dialogue.");
            var preservedDrawingPixels = DifferenceInRegion(raw, preserved, 10, 10, 35, 35);
            var overriddenDrawingPixels = DifferenceInRegion(raw, overridden, 10, 10, 35, 35);
            Require(preservedDrawingPixels > 200 && overriddenDrawingPixels > 200,
                "ASS vector drawing disappeared; force must not behave like strip.");

            player.ApplySubtitleStyle(assStyle);
            var restored = await SaveFrame(player, Path.Combine(directory, "style-ass-restored.png"));
            Require(Difference(preserved, restored) < 10, "Disabling override did not restore the authored ASS design.");
            StyleEvidence.Add(new { kind = "ASS", preserved = "style-ass-preserved.png", overridden = "style-ass-overridden.png",
                restored = "style-ass-restored.png", authoredPinkPixels, cyanPixels, preservedDrawingPixels, overriddenDrawingPixels,
                changedPixels = Difference(preserved, overridden), effect = "The positioned vector drawing remains present in force mode." });
            var assId = Latest.SubtitleTracks.Single(track => track.ExternalPath == ass).Id;
            player.RemoveSubtitle(assId);
            player.SelectSubtitle(originalId);
            player.ApplySubtitleStyle(new SubtitleStyleSettings());
            await WaitUntil(() => Latest.SubtitleTracks.Count == 2 && Latest.SelectedSubtitleId == originalId,
                "Style fixture cleanup did not restore original subtitle selection.");
        });
    }

    private static async Task VerifyVideoSettingsAsync(MpvPlayer player, string directory, string subtitle)
    {
        player.AddSubtitle(subtitle, true);
        player.SetVolume(41);
        player.SetSpeed(1.25);
        player.SetSubtitleDelay(0.125);
        player.Seek(4);
        await WaitUntil(() => Latest.IsPaused && SelectedTrack?.ExternalPath == subtitle && Math.Abs(Latest.Position - 4) < 0.15,
            "Could not establish paused video/subtitle state for live settings tests.");
        var subtitleId = Latest.SelectedSubtitleId;
        var loadsBefore = Volatile.Read(ref _fileLoaded);

        void AssertPreservedState()
        {
            Require(ReadProperty(player, "pause") == "yes", "Live video setting lost pause state.");
            Require(NearProperty(player, "time-pos", 4), "Live video setting moved playback position.");
            Require(ReadProperty(player, "sid") == subtitleId.ToString(CultureInfo.InvariantCulture), "Live video setting lost selected subtitle.");
            Require(NearProperty(player, "volume", 41) && NearProperty(player, "speed", 1.25)
                && NearProperty(player, "sub-delay", 0.125), "Live video setting changed volume/speed/subtitle timing.");
            Require(Volatile.Read(ref _fileLoaded) == loadsBefore, "Live video setting re-opened the file.");
        }

        await Check("live H.264 decoder modes preserve playback and subtitle state", async () =>
        {
            foreach (var mode in new[] { "no", "d3d11va", "d3d11va-copy", "auto" })
            {
                player.ApplyVideoSettings(new VideoPlaybackSettings { DecoderMode = mode });
                await Task.Delay(350);
                await WaitUntil(() => ReadProperty(player, "seeking") == "no" && ReadProperty(player, "hwdec-current") is not null,
                    "Decoder switch did not finish refreshing the current frame.");
                Require(ReadProperty(player, "hwdec") == mode, "Requested hardware decoding mode was not applied.");
                var actual = ReadProperty(player, "hwdec-current") ?? "unavailable";
                Require(mode switch
                {
                    "no" => actual == "no",
                    "d3d11va" => actual is "d3d11va" or "no",
                    "d3d11va-copy" => actual is "d3d11va-copy" or "no",
                    _ => actual != "unavailable"
                }, $"Unexpected actual decoder {actual} for requested {mode}.");
                AssertPreservedState();
                VideoSettingsEvidence.Add(new
                {
                    kind = "decoder", requested = mode, actual,
                    result = mode != "no" && actual == "no" ? "software fallback" : "active",
                    position = ReadProperty(player, "time-pos"), paused = ReadProperty(player, "pause"),
                    selectedSubtitle = ReadProperty(player, "sid"), volume = ReadProperty(player, "volume"),
                    speed = ReadProperty(player, "speed"), subtitleDelay = ReadProperty(player, "sub-delay")
                });
            }
        });

        await Check("quality to light to balanced resets every live renderer option", async () =>
        {
            foreach (var preset in new[] { "quality", "light", "balanced" })
            {
                player.ApplyVideoSettings(new VideoPlaybackSettings { DecoderMode = "auto", QualityPreset = preset });
                await Task.Delay(200);
                var options = AssertRenderOptions(player, preset);
                AssertPreservedState();
                VideoSettingsEvidence.Add(new { kind = "rendering", preset, options,
                    actualDecoder = ReadProperty(player, "hwdec-current"), allOptionsMatched = true });
                await SaveFrame(player, Path.Combine(directory, "video-preset-" + preset + ".png"));
            }
            Require(ReadProperty(player, "deband") == "no", "High quality debanding leaked into balanced mode.");
            Require(NearProperty(player, "scale-antiring", 0) && NearProperty(player, "deband-grain", 0),
                "High quality antiring/grain leaked into balanced mode.");
            Require(Errors.IsEmpty, "Video settings emitted native playback errors.");
        });

        await Check("GPU sharpening is verified on a paused frame and can be removed without reopening", async () =>
        {
            var baseline = await SaveFrame(player, Path.Combine(directory, "enhancement-original.png"), window: true);
            player.ApplyVideoSettings(new() { EnhancementMode = "sharpen" });
            await WaitUntil(() => Latest.Enhancement.RequestedMode == "sharpen" &&
                (Latest.Enhancement.Active || !Latest.Enhancement.Description.StartsWith("正在")), "Sharpen preview timed out.");
            Diagnostics["enhancement/sharpen"] = Latest.Enhancement.Description;
            Require(Latest.Enhancement.Active, $"Sharpen preview failed: {Latest.Enhancement.Description}, " +
                $"source={ReadProperty(player, "video-params")}, shaders={ReadProperty(player, "glsl-shaders")}");
            Require(ReadProperty(player, "glsl-shaders")?.Contains("LocalPlayer-Sharpen.glsl") == true, "No shader installed.");
            var enhanced = await SaveFrame(player, Path.Combine(directory, "enhancement-gpu.png"), window: true);
            var changed = baseline.Pixels.Zip(enhanced.Pixels).Count(p => Math.Abs(p.First - p.Second) > 3);
            Require(changed > 50, $"The rendered video did not sharpen ({changed} changed channels).");
            AssertPreservedState();
            player.ApplyVideoSettings(new());
            await WaitUntil(() => Latest.Enhancement.RequestedMode == "off" &&
                string.IsNullOrEmpty(ReadProperty(player, "glsl-shaders")), "Sharpen did not clear on cancel.");
            AssertPreservedState();
        });

        await Check("AMD VideoSR verifies actual output and falls back on a decoder change", async () =>
        {
            var settings = new VideoPlaybackSettings { EnhancementMode = "amd" };
            player.ApplyVideoSettings(settings);
            await WaitUntil(() => Latest.Enhancement.RequestedMode == "amd" &&
                (Latest.Enhancement.Active || !Latest.Enhancement.Description.StartsWith("正在")), "AMD preview timed out.");
            Diagnostics["enhancement/amd"] = Latest.Enhancement.Description;
            Console.WriteLine("VideoSR: " + Latest.Enhancement.Description);
            if (Environment.GetCommandLineArgs().Contains("--require-amd-sr"))
                Require(Latest.Enhancement.Active, "Required AMD output not observed: " + Latest.Enhancement.Description);
            if (Latest.Enhancement.Active)
            {
                Require(ReadProperty(player, "video-out-params/pixelformat") == "rgba" &&
                    ReadProperty(player, "video-out-params/w") == "640" && ReadProperty(player, "video-out-params/h") == "360",
                    "Unexpected AMD output format or size.");
                AssertPreservedState();
                var enhanced = await SaveFrame(player, Path.Combine(directory, "enhancement-amd.png"), window: true);
                Require(enhanced.Pixels.Where((_, i) => i % 4 != 3).Count(value => value >= 80) > 10000,
                    "The AMD output frame is blank.");
                player.ApplyVideoSettings(settings with { QualityPreset = "quality" });
                Require(ReadProperty(player, "vf")?.Split("@localplayer-sr:").Length == 2, "Duplicate or missing AMD filter.");
                player.SetPause(false);
                await WaitUntil(() => !Latest.IsPaused && Latest.Position > 4.4 && Latest.Enhancement.Active,
                    "Playback stalled with AMD VideoSR active.");
                player.SetPause(true);
                player.Seek(4);
                await WaitUntil(() => Latest.IsPaused && Math.Abs(Latest.Position - 4) < 0.15 &&
                    Latest.Enhancement.Active && ReadProperty(player, "seeking") == "no", "VideoSR seek did not settle.");
                AssertPreservedState();

                // Simulate a graph which still accepts commands but no longer upscales.
                InvokePlayerCommand(player, "vf", "add", "@localplayer-sr:lavfi=[null]");
                await WaitUntil(() => Latest.Enhancement.Description.StartsWith("已回退") &&
                    ReadProperty(player, "vf")?.Contains("localplayer-sr") != true, "Invalid output was not removed.");
                await Task.Delay(750);
                Require(!Latest.Enhancement.Active && ReadProperty(player, "vf")?.Contains("localplayer-sr") != true,
                    "The failed filter was immediately reinstalled.");
                AssertPreservedState();
            }
            player.ApplyVideoSettings(settings with { DecoderMode = "no" });
            await WaitUntil(() => Latest.HardwareDecoder == "no" && !Latest.Enhancement.Active &&
                Latest.Enhancement.RequestedMode == "amd" && ReadProperty(player, "seeking") == "no",
                "VideoSR did not fall back on software decoding.");
            Require(ReadProperty(player, "vf")?.Contains("localplayer-sr") != true, "AMD filter leaked into software decoding.");
            AssertPreservedState();
            player.ApplyVideoSettings(new());
            await WaitUntil(() => Latest.Enhancement.RequestedMode == "off" && ReadProperty(player, "seeking") == "no",
                "Unable to restore original video settings.");
            AssertPreservedState();
        });

        await Check("decoder switching preserves playing state and resumes time progression", async () =>
        {
            player.SetPause(false);
            player.ApplyVideoSettings(new VideoPlaybackSettings { DecoderMode = "no", QualityPreset = "light" });
            await WaitUntil(() => ReadProperty(player, "hwdec-current") == "no" && !Latest.IsPaused && Latest.Position > 4.2,
                "Playback did not continue after switching to software decoding.");
            player.ApplyVideoSettings(new VideoPlaybackSettings());
            await WaitUntil(() => !Latest.IsPaused && Latest.Position > 4.6,
                "Playback did not continue after switching back to automatic decoding.");
            player.SetPause(true);
            await WaitUntil(() => Latest.IsPaused, "Could not pause after live decoder tests.");
            Require(ReadProperty(player, "sid") == subtitleId.ToString(CultureInfo.InvariantCulture),
                "Playing decoder switch lost subtitle selection.");
        });
    }

    private static async Task VerifyBasicFeaturesAsync(MpvPlayer player, string directory, string video, string chinese, string english)
    {
        var fixture = FeatureFixtures.Create(video, directory);
        await Check("two audio tracks, output devices, channels and AV delay", async () =>
        {
            player.SetVolume(0); // The generated audio test stays silent on the user's machine.
            var loads = Volatile.Read(ref _fileLoaded);
            player.Open(fixture, 0.5);
            await WaitUntil(() => Volatile.Read(ref _fileLoaded) > loads && player.GetAudioTracks().Count == 2,
                "The multi-audio Matroska fixture did not load.");
            player.SetPause(true);
            await WaitUntil(() => Latest.IsPaused && Latest.Duration > 9, "Could not pause the feature fixture.");
            var devices = player.GetAudioDevices();
            Require(devices.Any(device => device.Name == "auto"), "Default audio device missing.");
            player.SetAudioDevice("auto");
            Require(player.CurrentAudioDevice == "auto", "Audio output selection failed.");
            var second = player.GetAudioTracks().Last();
            player.SelectAudioTrack(second.Id);
            await WaitUntil(() => player.GetAudioTracks().Any(track => track.Id == second.Id && track.IsSelected), "Audio track did not switch.");
            foreach (var mode in new[] { "stereo", "mono", "left", "right", "auto" })
            {
                player.SetAudioChannelMode(mode);
                await Task.Delay(120);
                Require(ReadProperty(player, "audio-channels") == (mode == "mono" ? "mono" : mode == "auto" ? "auto-safe" : "stereo"),
                    "Audio channel preference did not apply: " + mode);
            }
            Require(ReadProperty(player, "af")?.Contains("localplayer-channel", StringComparison.Ordinal) != true, "Channel filter leaked into auto mode.");
            player.SetAudioDelay(0.25);
            Require(NearProperty(player, "audio-delay", 0.25), "AV delay failed.");
            player.SetAudioDelay(0);
            Diagnostics["features/audio-devices"] = JsonSerializer.Serialize(devices);
            Diagnostics["features/audio-tracks"] = JsonSerializer.Serialize(player.GetAudioTracks());
            Diagnostics["features/audio-output"] = player.CurrentAudioOutput;
        });

        await Check("chapter listing and chapter seek with on-demand media info", async () =>
        {
            var chapters = player.GetChapters();
            Require(chapters.Count == 2 && chapters[1].Title == "Second half" && Math.Abs(chapters[1].Time - 5) < 0.01,
                "Chapter metadata did not round trip.");
            player.SeekChapter(1);
            await WaitUntil(() => Latest.Position >= 5 && Latest.Position < 5.3, "Chapter seek did not reach second chapter.");
            var info = player.GetMediaInfo();
            Require(info.Any(item => item.Label == "视频编码" && item.Value.Contains("H.264", StringComparison.OrdinalIgnoreCase)), "Video codec missing from media info.");
            Require(info.Any(item => item.Label == "音频编码" && item.Value != "—"), "Audio codec missing from media info.");
            Require(info.Any(item => item.Label.Contains("码率", StringComparison.Ordinal)), "Bitrate fields missing.");
            Diagnostics["features/chapters"] = JsonSerializer.Serialize(chapters);
            Diagnostics["features/media-info"] = JsonSerializer.Serialize(info.Select(item => new { item.Label, item.Value }));
        });

        await Check("simultaneous primary and secondary external subtitles", async () =>
        {
            player.Seek(6);
            await WaitUntil(() => Math.Abs(Latest.Position - 6) < 0.1, "Dual subtitle preview seek failed.");
            var plain = await SaveFrame(player, Path.Combine(directory, "dual-subtitles-video-only.png"));
            player.AddSubtitle(chinese, true);
            player.AddSubtitle(english, false);
            await WaitUntil(() => Latest.SubtitleTracks.Count == 2, "Dual subtitle candidates missing.");
            var first = Latest.SubtitleTracks.Single(track => track.ExternalPath == chinese);
            var second = Latest.SubtitleTracks.Single(track => track.ExternalPath == english);
            player.SelectSubtitle(first.Id);
            player.SelectSecondarySubtitle(second.Id);
            await WaitUntil(() => Latest.SelectedSubtitleId == first.Id && Latest.SelectedSecondarySubtitleId == second.Id,
                "Secondary subtitle selection did not reach snapshot.");
            Require(!string.IsNullOrWhiteSpace(ReadProperty(player, "sub-text")) && !string.IsNullOrWhiteSpace(ReadProperty(player, "secondary-sub-text")),
                "Both subtitle texts are not simultaneously active.");
            var dual = await SaveFrame(player, Path.Combine(directory, "dual-subtitles.png"));
            Require(DifferenceInRegion(plain, dual, 0, 0, dual.Width - 1, 80) > 30 &&
                DifferenceInRegion(plain, dual, 0, 100, dual.Width - 1, dual.Height - 1) > 30,
                "Dual subtitle screenshot must contain distinct visible text at the top and bottom.");
        });

        await Check("AB loop, single-file loop, relative seek and stop", async () =>
        {
            player.Seek(1.2);
            await WaitUntil(() => Math.Abs(Latest.Position - 1.2) < 0.15, "Loop setup seek failed.");
            player.SeekRelative(0.2);
            await WaitUntil(() => Math.Abs(Latest.Position - 1.4) < 0.15, "Relative seek failed.");
            player.SetABLoop(1, 2);
            player.SetPause(false);
            await Task.Delay(1800);
            Require(double.TryParse(ReadProperty(player, "time-pos"), NumberStyles.Float, CultureInfo.InvariantCulture, out var position)
                && position >= 0.9 && position <= 2.1, "AB loop did not remain within the requested interval.");
            player.SetPause(true);
            player.SetABLoop(null, null);
            Require(ReadProperty(player, "ab-loop-a") == "no" && ReadProperty(player, "ab-loop-b") == "no", "AB loop did not clear.");
            var endings = Volatile.Read(ref _ended);
            player.SetLoopFile(true);
            player.Seek(9.8);
            player.SetPause(false);
            await WaitUntil(() => Latest.Position < 2 && !Latest.IsPaused, "Single-file loop did not restart from beginning.");
            Require(Volatile.Read(ref _ended) == endings, "Single-file loop emitted natural completion and would trigger automatic next.");
            player.SetLoopFile(false);
            player.SetPause(true);
            player.Stop();
            await WaitUntil(() => ReadProperty(player, "idle-active") == "yes" && player.CurrentPath is null, "Stop did not unload current media.");
            Require(player.IsInitialized, "Stop shut down the reusable player instance.");
        });

        await Check("runtime shortcuts and fixed native mouse actions", async () =>
        {
            while (UserActions.TryDequeue(out _)) { }
            player.ConfigureShortcuts(new (string, string)[] { ("Ctrl+k", "info"), ("PGUP", "previous"), ("PGDWN", "next"), ("F11", "toggle-fullscreen"), ("ESC", "exit-fullscreen") });
            foreach (var binding in new (string Key, string Action)[] { ("Ctrl+k", "info"), ("PGUP", "previous"), ("PGDWN", "next"),
                ("MBTN_LEFT", "video-click"), ("MBTN_RIGHT", "video-menu"), ("WHEEL_UP", "volume-up"), ("WHEEL_DOWN", "volume-down") })
            {
                InvokePlayerCommand(player, "keypress", binding.Key);
                await WaitUntil(() => !UserActions.IsEmpty, "Configured native shortcut did not arrive: " + binding.Key);
                Require(UserActions.TryDequeue(out var action) && action == binding.Action, "Wrong configured native action for " + binding.Key);
            }
            InvokePlayerCommand(player, "keypress", "f");
            await Task.Delay(150);
            Require(UserActions.IsEmpty, "Old default binding remained after shortcut reconfiguration.");
        });

        await Check("native dropped-files payload forwards once per timestamp", () =>
        {
            var drops = new List<string[]>();
            player.FilesDropped += files => drops.Add(files);
            var handler = typeof(MpvPlayer).GetMethod("ProcessDroppedFiles", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var json = JsonSerializer.Serialize(new { time = 100L, action = "replace", files = new[] { fixture, english } });
            handler.Invoke(player, [json]);
            handler.Invoke(player, [json]);
            handler.Invoke(player, [JsonSerializer.Serialize(new { time = 101L, action = "append", files = new[] { fixture } })]);
            Require(drops.Count == 2 && drops[0].SequenceEqual(new[] { fixture, english }) && drops[1].Single() == fixture,
                "Drop payload forwarding or timestamp deduplication failed.");
            Require(player.CurrentPath is null, "Drop observation bypassed application policy and opened media.");
            Diagnostics["features/drop-verification"] = "Pinned Win32 source producer verified; managed payload and timestamp dedup verified without desktop input.";
            return Task.CompletedTask;
        });
        Require(Errors.IsEmpty, "Feature verification emitted native errors: " + string.Join("; ", Errors));
    }

    private static IReadOnlyDictionary<string, string?> AssertRenderOptions(MpvPlayer player, string preset)
    {
        var actualOptions = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var option in VideoPlaybackOptions.GetRenderOptions(preset))
        {
            var actual = ReadProperty(player, option.Key);
            actualOptions[option.Key] = actual;
            if (double.TryParse(option.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedNumber))
                Require(NearProperty(player, option.Key, expectedNumber), $"{preset} {option.Key}: expected {option.Value}, actual {actual}.");
            else
                Require(string.Equals(actual, option.Value, StringComparison.Ordinal),
                    $"{preset} {option.Key}: expected {option.Value}, actual {actual}.");
        }
        return actualOptions;
    }

    private static void RecordStyleOptions(MpvPlayer player, string prefix)
    {
        foreach (var name in new[] { "sub-font", "sub-font-size", "sub-color", "sub-outline-color", "sub-outline-size",
            "sub-border-style", "sub-back-color", "sub-shadow-offset", "sub-pos", "sub-bold", "sub-ass-override", "sub-scale-signs" })
            Diagnostics[prefix + "/" + name] = ReadProperty(player, name);
    }

    private static bool NearProperty(MpvPlayer player, string property, double expected) =>
        double.TryParse(ReadProperty(player, property), NumberStyles.Float, CultureInfo.InvariantCulture, out var actual)
        && Math.Abs(actual - expected) < 0.001;

    private static async Task<PixelFrame> SaveFrame(MpvPlayer player, string path, bool window = false)
    {
        await Task.Delay(150); // Allow libass's paused-frame redraw to reach the video output.
        if (File.Exists(path)) File.Delete(path);
        if (window) InvokePlayerCommand(player, "screenshot-to-file", path, "window");
        else player.Screenshot(path);
        await WaitUntil(() => File.Exists(path) && new FileInfo(path).Length > 100, "Style screenshot was not saved.");
        using var stream = File.OpenRead(path);
        var source = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return new PixelFrame(bitmap.PixelWidth, bitmap.PixelHeight, pixels);
    }

    private sealed record PixelFrame(int Width, int Height, byte[] Pixels);
    private sealed record PixelBounds(int Left, int Top, int Right, int Bottom)
    {
        public int Height => Bottom - Top + 1;
    }

    private static bool Changed(PixelFrame baseline, PixelFrame frame, int pixel)
    {
        var offset = pixel * 4;
        return Math.Abs(baseline.Pixels[offset] - frame.Pixels[offset]) > 24
            || Math.Abs(baseline.Pixels[offset + 1] - frame.Pixels[offset + 1]) > 24
            || Math.Abs(baseline.Pixels[offset + 2] - frame.Pixels[offset + 2]) > 24;
    }

    private static PixelBounds SubtitleBounds(PixelFrame baseline, PixelFrame frame)
    {
        var left = frame.Width;
        var top = frame.Height;
        var right = -1;
        var bottom = -1;
        for (var y = 0; y < frame.Height; y++)
            for (var x = 0; x < frame.Width; x++)
                if (Changed(baseline, frame, y * frame.Width + x))
                { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y); }
        Require(right >= left, "No subtitle pixels differ from the video-only frame.");
        return new PixelBounds(left, top, right, bottom);
    }

    private static int Difference(PixelFrame baseline, PixelFrame frame) =>
        DifferenceInRegion(baseline, frame, 0, 0, frame.Width - 1, frame.Height - 1);

    private static int DifferenceInRegion(PixelFrame baseline, PixelFrame frame, int left, int top, int right, int bottom)
    {
        Require(frame.Width == baseline.Width && frame.Height == baseline.Height, "Style screenshot dimensions changed.");
        var count = 0;
        for (var y = top; y <= bottom; y++)
            for (var x = left; x <= right; x++)
                if (Changed(baseline, frame, y * frame.Width + x)) count++;
        return count;
    }

    private static int CountChangedColor(PixelFrame baseline, PixelFrame frame, Func<int, int, int, bool> color)
    {
        var count = 0;
        for (var i = 0; i < frame.Width * frame.Height; i++)
            if (Changed(baseline, frame, i) && color(frame.Pixels[i * 4 + 2], frame.Pixels[i * 4 + 1], frame.Pixels[i * 4])) count++;
        return count;
    }

    private static void EncodeVideoFixture(string input, string output, string container, string codec, string? options = null)
    {
        using var native = MpvNative.Load();
        var handle = native.Create();
        Require(handle != IntPtr.Zero, "Could not create fixture encoder.");
        try
        {
            void Option(string name, string value)
            {
                var result = native.SetOptionString(handle, name, value);
                Require(result >= 0, $"Encoder option {name}: {native.DescribeError(result)}.");
            }
            Option("config", "no");
            Option("load-scripts", "no");
            Option("terminal", "no");
            Option("o", output);
            Option("of", container);
            Option("ovc", codec);
            if (options is not null) Option("ovcopts", options);
            Option("vf", "format=fmt=yuv420p");
            Option("aid", "no");
            Option("sub-auto", "no");
            Option("sid", "no");
            var initialize = native.Initialize(handle);
            Require(initialize >= 0, "Encoder initialization failed: " + native.DescribeError(initialize));
            NativeCommand(native, handle, "loadfile", input, "replace");
            var stopwatch = Stopwatch.StartNew();
            var finished = false;
            while (!finished && stopwatch.Elapsed.TotalSeconds < 30)
            {
                var current = Marshal.PtrToStructure<MpvEvent>(native.WaitEvent(handle, 0.1));
                if (current.EventId == 7 && current.Data != IntPtr.Zero)
                {
                    var end = Marshal.PtrToStructure<MpvEndFileEvent>(current.Data);
                    Require(end.Reason == 0, "Encoder playback failed: " + native.DescribeError(end.Error));
                    finished = true;
                }
            }
            Require(finished, "Fixture encoder timed out.");
        }
        finally { native.TerminateDestroy(handle); }
        Require(File.Exists(output) && new FileInfo(output).Length > 1000, $"Encoder did not create a usable {codec} sample.");
    }

    private static void NativeCommand(MpvNative native, IntPtr handle, params string[] arguments)
    {
        var pointers = arguments.Select(Marshal.StringToCoTaskMemUTF8).Append(IntPtr.Zero).ToArray();
        var array = Marshal.AllocHGlobal(pointers.Length * IntPtr.Size);
        try
        {
            Marshal.Copy(pointers, 0, array, pointers.Length);
            var result = native.Command(handle, array);
            Require(result >= 0, "Fixture command failed: " + native.DescribeError(result));
        }
        finally
        {
            foreach (var pointer in pointers)
                if (pointer != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(pointer);
            Marshal.FreeHGlobal(array);
        }
    }

    private static string? ReadProperty(MpvPlayer player, string property)
    {
        // Inspection stays in this test assembly; the product API does not expose
        // arbitrary native commands/options to UI code.
        var gate = typeof(MpvPlayer).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        lock (gate)
            return (string?)typeof(MpvPlayer).GetMethod("ReadString", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(player, [property]);
    }

    private static void InvokePlayerCommand(MpvPlayer player, params string[] arguments) =>
        typeof(MpvPlayer).GetMethod("RunCommand", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(player, [arguments]);
}
