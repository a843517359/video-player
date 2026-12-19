using System.Globalization;
using System.Text.Json;
using LocalPlayer.Playback;

internal static partial class Program
{
    // Controller checks use a monotonic clock and property map so timeouts and
    // optional hardware failures do not require a driver or a sleeping test.
    private sealed class ControllerClock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private sealed class ControllerEngine : IPlaybackControls
    {
        public Dictionary<string, string> Values { get; } = new();
        public long EntryId = 10;
        public string? RejectProperty;
        public Action<string[]>? Command;
        public long ReadPlayingEntryId() => EntryId;
        public string? ReadString(string property) => Values.GetValueOrDefault(property);
        public double ReadNumber(string property, double fallback = 0) =>
            double.TryParse(ReadString(property), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value : fallback;
        public JsonDocument? ReadJson(string property) =>
            ReadString(property) is { } value ? JsonDocument.Parse(value) : null;
        public void SetProperty(string name, string value)
        {
            if (name == RejectProperty) throw new InvalidOperationException(name);
            Values[name] = value;
        }
        public void CommandCore(params string[] arguments) => Command?.Invoke(arguments);
    }

    private static async Task VerifyMediaControllersAsync()
    {
        var session = new PlaybackSession(1, 10, "movie");
        var sample = new PlayerSnapshot(false, 2, 100, 50, 1, "d3d11va", [], -1) { Session = session };

        await Check("audio preferences survive bad devices and channel failures stay local to a track", () =>
        {
            var engine = new ControllerEngine { RejectProperty = "audio-device" };
            var warnings = new List<PlaybackFailure>();
            var audio = new AudioController(engine, warnings.Add);
            audio.SetDevice("missing", false, null);
            audio.SetDelay(0.3, false);
            audio.SetChannelMode("right", false);
            audio.ApplyCachedSettings();
            Require(warnings is [{ IsFatal: false }] && engine.ReadNumber("audio-delay") == 0.3 &&
                engine.ReadString("audio-channels") == "stereo", "A bad device interfered with other settings.");
            engine.Values["aid"] = "3";
            engine.Values["audio-params/channel-count"] = "1";
            engine.Command = args =>
            {
                if (args is ["af", "add", _]) throw new InvalidOperationException("pan");
            };
            audio.RefreshChannelFilter(session);
            audio.RefreshChannelFilter(session);
            Require(warnings.Count == 2 && !warnings[1].IsFatal && warnings[1].Session == session,
                "Channel failure was fatal, repeated or unrelated to the active session.");
            string? filter = null;
            engine.Command = args => filter = args[^1];
            engine.Values["aid"] = "4";
            audio.RefreshChannelFilter(session);
            Require(filter?.Contains("c1=c0") == true, "Failed to recover on a new mono track.");
            return Task.CompletedTask;
        });

        await Check("audio warnings count audible time and cannot retry a stale entry", () =>
        {
            var engine = new ControllerEngine();
            var clock = new ControllerClock();
            var warnings = new List<PlaybackFailure>();
            var audio = new AudioController(engine, warnings.Add, clock);
            engine.Values["track-list"] = """[null,{"type":"audio","id":"bad"},{"type":"audio","id":3,"selected":true}]""";
            audio.PrepareTrack(session);
            audio.CheckOutput(sample);
            clock.Milliseconds += 600;
            audio.CheckOutput(sample with { Volume = 0 });
            clock.Milliseconds += 3000;
            audio.CheckOutput(sample);
            Require(warnings.Count == 0, "Time spent muted counted as missing audio.");
            clock.Milliseconds += 1200;
            audio.CheckOutput(sample);
            audio.CheckOutput(sample);
            Require(warnings is [{ IsFatal: false, IsAudioOutputFailure: true }], "Audio warning count changed.");
            engine.EntryId++;
            audio.SetDevice("auto", true, session);
            Require(engine.ReadString("file-local-options/aid") is null, "An old entry selected the new film's audio.");
            audio.ResetFile();
            Require(!audio.OutputFailed, "Output failure leaked into the new file.");
            return Task.CompletedTask;
        });

        await Check("VideoSR waits for stable dimensions, verifies output and recovers a lost filter", () =>
        {
            var engine = new ControllerEngine();
            var clock = new ControllerClock();
            var warnings = new List<PlaybackFailure>();
            var video = new VideoEnhancementController(engine, warnings.Add, clock);
            video.ObserveDevice("Device ID: 1002:1234");
            engine.Values["video-params"] = """{"w":320,"h":180,"gamma":"srgb","pixelformat":"d3d11","hw-pixelformat":"nv12"}""";
            engine.Values["osd-width"] = "480";
            engine.Values["osd-height"] = "360";
            engine.Values["vf"] = "";
            var commands = new List<string[]>();
            engine.Command = commands.Add;
            EnhancementStatus Update() => video.Update(sample, "amd", true);

            Require(!Update().Active && video.NeedsRefresh, "Debounce did not begin.");
            clock.Milliseconds += 300;
            engine.Values["osd-width"] = "640";
            Update();
            clock.Milliseconds += 300;
            Require(!Update().Active && commands.Count == 0, "Resizing installed a transient filter.");
            clock.Milliseconds += 150;
            Require(!Update().Active && commands.Count == 1 && commands[0][2].Contains("w=640:h=360"),
                "Target filter was missing, mis-sized or marked active without a frame.");
            engine.Values["video-out-params/pixelformat"] = "rgba";
            engine.Values["video-out-params/w"] = "640";
            engine.Values["video-out-params/h"] = "360";
            Require(Update().Active && !video.NeedsRefresh, "Matching output was not accepted.");
            engine.Values["video-out-params/w"] = "320";
            Require(!Update().Active && video.NeedsRefresh, "Lost GPU output was considered active.");
            clock.Milliseconds += 2500;
            Require(Update().Description.StartsWith("已回退") && commands.Count == 2 &&
                commands[1] is ["vf", "remove", "@localplayer-sr"], "Timed-out output did not remove the filter.");
            Update();
            Require(commands.Count == 2 && !video.NeedsRefresh, "Failed GPU graph retried for the same file.");
            video.ResetFile();
            Require(!Update().Active && video.NeedsRefresh, "New file did not retry on the same GPU.");
            video.ResetRenderer();
            Require(!Update().Active && !video.NeedsRefresh && warnings.Count == 0,
                "Renderer teardown retained old device capabilities.");
            return Task.CompletedTask;
        });
    }
}
