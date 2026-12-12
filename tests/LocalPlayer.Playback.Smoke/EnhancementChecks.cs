using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static async Task VerifyEnhancementsAsync(string directory, string avi, string h264)
    {
        await Check("native event overflow resynchronizes the exact replacement session once", async () =>
        {
            using var player = CreateDeferredPlayer();
            var loaded = new ConcurrentQueue<PlaybackSession>();
            var snapshots = new ConcurrentQueue<PlayerSnapshot>();
            var failures = new ConcurrentQueue<PlaybackFailure>();
            player.SessionFileLoaded += loaded.Enqueue;
            player.SnapshotChanged += snapshots.Enqueue;
            player.SessionError += failures.Enqueue;
            player.Open(avi, 1);
            player.SetPause(true);
            await WaitUntil(() => ReadProperty(player, "duration") is not null, "First file did not load.");
            for (int i = 0; i < 1500; i++)
                InvokePlayerCommand(player, "script-message", "overflow-test", i.ToString(CultureInfo.InvariantCulture));
            var current = player.Open(h264, 2);
            player.SetPause(true);
            await WaitUntil(() => PlayingEntryId(player) == current.PlaylistEntryId && ReadProperty(player, "time-pos") is not null,
                "Replacement did not load.");
            var native = (MpvNative)typeof(MpvPlayer).GetField("_native", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(player)!;
            var original = native.WaitEvent;
            int overflow = 0;
            MpvNative.WaitEventDelegate count = (context, seconds) =>
            {
                var pointer = original(context, seconds);
                if (Marshal.PtrToStructure<MpvEvent>(pointer).EventId == 24) Interlocked.Increment(ref overflow);
                return pointer;
            };
            typeof(MpvNative).GetField("WaitEvent", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(native, count);
            StartDeferredEvents(player);
            await WaitUntil(() => !loaded.IsEmpty && !snapshots.IsEmpty, "Lost Loaded/snapshot after overflow.");
            await Task.Delay(300);
            Require(overflow > 0 && loaded.Count == 1 && loaded.Single() == current && failures.IsEmpty &&
                    snapshots.All(s => s.Session == current && Math.Abs(s.Position - 2) < .3),
                "Overflow was not exercised or published a stale event.");
        });

        var fixture = FeatureFixtures.Create(h264, directory);
        await Check("failed WASAPI output reports once without stopping video, then retries the desired track", async () =>
        {
            using var player = CreateDeferredPlayer("wasapi");
            var failures = new ConcurrentQueue<PlaybackFailure>();
            player.SessionError += failures.Enqueue;
            player.SetAudioDevice("wasapi/localplayer-test-unavailable-00000000");
            var session = player.Open(fixture, 1);
            player.SetPause(true);
            StartDeferredEvents(player);
            await WaitUntil(() => ReadProperty(player, "aid") == "no" && ReadProperty(player, "time-pos") is not null,
                "Expected output initialization failure with the synthetic WASAPI device.");
            // Keep native playback paused and point only at an unavailable endpoint.
            player.SetVolume(10);
            await WaitUntil(() => !failures.IsEmpty, "Output failure was silently ignored.");
            await Task.Delay(250);
            Require(failures.Count == 1 && failures.Single() is { IsFatal: false, IsAudioOutputFailure: true } warning &&
                warning.Session == session && player.AudioOutputFailed && player.CurrentSession == session,
                "Missing, repeated or fatal audio warning.");
            player.SetVolume(0);
            player.SetAudioDevice("auto");
            Require(!player.AudioOutputFailed && player.CurrentAudioDevice == "auto" && player.CurrentSession == session,
                "Audio retry did not preserve playback.");
        });
        await Check("language preference uses metadata instead of track number and preserves fallback", async () =>
        {
            using var player = CreateDeferredPlayer();
            player.SetAudioPreference("ja-JP", "");
            StartDeferredEvents(player);
            var session = player.Open(fixture, 1);
            player.SetPause(true);
            await WaitUntil(() => player.GetAudioTracks().Any(t => t.IsSelected && t.Language == "jpn"),
                "Preferred Japanese track was not selected.");
            var sample = player.ReadPerformance();
            Require(sample is { SourceFps: > 0, Interrupted: true } && sample.Session == session, "Playback telemetry has no active source.");
            player.SetAudioPreference("zh", "");
            var next = player.Open(fixture, 2);
            player.SetPause(true);
            await WaitUntil(() => player.ReadPerformance()?.Session == next && player.GetAudioTracks().Any(t => t.IsSelected && t.Language == "eng"),
                "Missing preferred language reused the previous numeric track ID instead of the film default.");
            var tracks = new AudioTrackInfo[] { new(2, "Commentary", "zho", true), new(5, "Main", "zh-CN", false) };
            Require(AudioLanguages.Match(tracks, "chi", "Main")?.Id == 5 &&
                AudioLanguages.Match(tracks, "de", "Main") is null, "Audio fallback or title preference failed.");
            Diagnostics["performance/paused"] = JsonSerializer.Serialize(player.ReadPerformance());
        });
        await Check("quality advice ignores isolated drops, seeks and pauses, then recommends only one step", () =>
        {
            var advisor = new QualityAdvisor();
            PlaybackPerformance Sample(int second, int lost, string preset = "quality") =>
                new(new(1, 1, avi), "no", preset, 30, 30, lost, 0, second, 1, false, second);
            Require(!advisor.Observe(Sample(0, 20)) && !advisor.Observe(Sample(1, 25)) &&
                !advisor.Observe(Sample(2, 25)) && !advisor.Observe(Sample(3, 31) with { Interrupted = true }) &&
                !advisor.Observe(Sample(4, 36)) && !advisor.Observe(Sample(5, 46) with { Position = 55 }) &&
                !advisor.Observe(Sample(6, 50)) && !advisor.Observe(Sample(7, 55)) && !advisor.Observe(Sample(8, 61)) &&
                advisor.Observe(Sample(9, 66)) && advisor.Suggestion == "balanced" && !advisor.Observe(Sample(10, 70)),
                "Unstable interval triggered advice or sustained drops were missed.");
            for (int i = 0; i <= 5; i++) Require(!advisor.Observe(Sample(i, i * 6, "light")), "Cannot downgrade below light.");
            Require(advisor.Suggestion is null, "Stale advice after preset switch.");
            return Task.CompletedTask;
        });
        await Check("process load counters return bounded values or an explicit unavailable state", async () =>
        {
            using var counters = new ProcessLoadSampler();
            counters.Read();
            await Task.Delay(1050);
            var value = counters.Read();
            Require(value.Cpu is >= 0 and <= 100 && value.Gpu is null or >= 0 and <= 100, "Invalid process load sample.");
            Diagnostics["performance/load"] = JsonSerializer.Serialize(value);
        });
    }
}
