using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static async Task VerifySessionOwnershipAsync(string directory, string avi, string h264)
    {
        foreach (var samePath in new[] { false, true })
        {
            await Check(samePath ? "same-path reopen rejects queued EOF and Loaded from its old generation"
                : "queued EOF and Loaded cannot be attributed to a newer file", async () =>
            {
                using var player = CreateDeferredPlayer();
                var loaded = new ConcurrentQueue<PlaybackSession>();
                var ended = new ConcurrentQueue<PlaybackSession>();
                var failures = new ConcurrentQueue<PlaybackFailure>();
                var snapshots = new ConcurrentQueue<PlayerSnapshot>();
                var legacyLoaded = 0; var legacyEnded = 0;
                player.SessionFileLoaded += loaded.Enqueue;
                player.SessionPlaybackEnded += ended.Enqueue;
                player.SessionError += failures.Enqueue;
                player.SnapshotChanged += snapshots.Enqueue;
                player.FileLoaded += () => Interlocked.Increment(ref legacyLoaded);
                player.PlaybackEnded += () => Interlocked.Increment(ref legacyEnded);
                var first = player.Open(avi, 9.5);
                await WaitUntil(() => player.CurrentPath == avi, "First queued file did not start.");
                await WaitUntil(() => ReadProperty(player, "idle-active") == "yes", "First queued file did not finish.");
                var secondPath = samePath ? avi : h264;
                var second = player.Open(secondPath, 2);
                player.SetPause(true);
                await WaitUntil(() => PlayingEntryId(player) == second.PlaylistEntryId && ReadProperty(player, "duration") is not null,
                    "Second file did not load while events were deferred.");
                Require(second.Generation > first.Generation && second.PlaylistEntryId != first.PlaylistEntryId,
                    "A new Open request reused its old generation or native entry ID.");
                StartDeferredEvents(player);
                await WaitUntil(() => loaded.Any(item => item.Generation == second.Generation) && !snapshots.IsEmpty,
                    "Current session did not produce Loaded and a coherent snapshot.");
                await Task.Delay(200);
                Require(loaded.Count == 1 && loaded.Single() == second && ended.IsEmpty && failures.IsEmpty,
                    "Queued old events escaped their media session.");
                Require(legacyLoaded == 1 && legacyEnded == 0, "Compatibility events forwarded an old entry.");
                Require(snapshots.All(item => item.Session == second && item.IsPaused && Math.Abs(item.Position - 2) < .3),
                    "A stale or mixed snapshot was labeled as the new session.");
                Diagnostics[samePath ? "sessions/same-path-backlog" : "sessions/different-path-backlog"] = JsonSerializer.Serialize(new
                {
                    first, second, loaded = loaded.ToArray(), ended = ended.ToArray(), snapshots = snapshots.Count
                });
            });
        }

        var invalid = Path.Combine(directory, "invalid-session-fixture.avi");
        await File.WriteAllTextAsync(invalid, "This locally generated file is deliberately not a video.");
        await Check("queued old media errors cannot fail a newer session", async () =>
        {
            using var player = CreateDeferredPlayer();
            var failures = new ConcurrentQueue<PlaybackFailure>();
            var loaded = new ConcurrentQueue<PlaybackSession>();
            player.SessionError += failures.Enqueue; player.SessionFileLoaded += loaded.Enqueue;
            var bad = player.Open(invalid);
            await Task.Delay(350);
            Require(ReadProperty(player, "idle-active") == "yes", "Invalid media did not reach an error/idle state.");
            var good = player.Open(h264, 2); player.SetPause(true);
            await WaitUntil(() => PlayingEntryId(player) == good.PlaylistEntryId && ReadProperty(player, "duration") is not null,
                "Replacement after the invalid file did not load.");
            StartDeferredEvents(player);
            await WaitUntil(() => loaded.Any(item => item == good), "Replacement Loaded was lost.");
            await Task.Delay(200);
            Require(failures.IsEmpty && loaded.All(item => item == good), "Old error or Loaded was attributed to the replacement.");
            Diagnostics["sessions/old-error-suppressed"] = JsonSerializer.Serialize(new { bad, good });
        });
        await Check("current media EOF and errors carry their exact session", async () =>
        {
            using var player = CreateDeferredPlayer();
            var failures = new ConcurrentQueue<PlaybackFailure>(); var ended = new ConcurrentQueue<PlaybackSession>();
            player.SessionError += failures.Enqueue; player.SessionPlaybackEnded += ended.Enqueue;
            var bad = player.Open(invalid);
            StartDeferredEvents(player);
            await WaitUntil(() => !failures.IsEmpty, "Current media failure was not delivered.");
            Require(failures.Count == 1 && failures.Single().Session == bad && failures.Single().IsFatal && ended.IsEmpty,
                "Current media failure has the wrong identity, severity, or EOF event.");
            var good = player.Open(avi, 9.5);
            await WaitUntil(() => ended.Any(item => item == good), "Current EOF was not delivered with its session.");
            Require(ended.Count == 1 && failures.Count == 1, "EOF generated duplicate or unrelated errors.");
            player.Stop();
            Require(player.CurrentSession is null, "Stop kept a live session identity.");
            Diagnostics["sessions/current-failure-and-eof"] = JsonSerializer.Serialize(new { failure = failures.Single(), ended = ended.Single() });
        });
        await Check("rapid replacement and Stop invalidate pending native events", async () =>
        {
            using var player = CreateDeferredPlayer();
            var loaded = new ConcurrentQueue<PlaybackSession>(); var snapshots = new ConcurrentQueue<PlayerSnapshot>();
            var ended = new ConcurrentQueue<PlaybackSession>(); var failures = new ConcurrentQueue<PlaybackFailure>();
            player.SessionFileLoaded += loaded.Enqueue; player.SnapshotChanged += snapshots.Enqueue;
            player.SessionPlaybackEnded += ended.Enqueue; player.SessionError += failures.Enqueue;
            PlaybackSession? latest = null;
            for (var index = 0; index < 12; index++) latest = player.Open(index % 2 == 0 ? avi : h264, 2);
            player.SetPause(true);
            await WaitUntil(() => PlayingEntryId(player) == latest!.PlaylistEntryId && ReadProperty(player, "duration") is not null,
                "Rapid replacement did not settle on its last entry.");
            StartDeferredEvents(player);
            await WaitUntil(() => loaded.Any(item => item == latest) && !snapshots.IsEmpty, "Last rapid replacement did not publish state.");
            Require(loaded.All(item => item == latest) && snapshots.All(item => item.Session == latest) && ended.IsEmpty && failures.IsEmpty,
                "Rapid replacements published an old generation.");
            player.Stop();
            while (snapshots.TryDequeue(out _)) { }
            await Task.Delay(250);
            Require(player.CurrentSession is null && snapshots.IsEmpty, "Stop allowed snapshots from an invalidated session.");
            var final = player.Open(avi, 2); player.SetPause(true);
            await WaitUntil(() => loaded.Any(item => item == final), "Player did not reopen after Stop.");
            player.Dispose();
            Require(player.CurrentSession is null && !player.IsInitialized, "Dispose retained a live session.");
            Diagnostics["sessions/rapid-replacement-count"] = "12";
        });
    }

    private static async Task VerifyAudioLayoutChangesAsync(string directory, string h264)
    {
        await Check("steady playback avoids track JSON reads while subtitle changes remain observable", async () =>
        {
            using var player = CreateDeferredPlayer();
            var native = (MpvNative)typeof(MpvPlayer).GetField("_native", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(player)!;
            var reads = 0;
            var original = native.GetPropertyString;
            MpvNative.GetPropertyStringDelegate counted = (handle, property) =>
            {
                if (property == "track-list") Interlocked.Increment(ref reads);
                return original(handle, property);
            };
            // Instrument the managed delegate in this isolated test instance;
            // no native hooks or production-only diagnostic counters are needed.
            typeof(MpvNative).GetField("GetPropertyString", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(native, counted);
            PlayerSnapshot? latest = null;
            player.SnapshotChanged += value => Volatile.Write(ref latest, value);
            StartDeferredEvents(player);
            var session = player.Open(h264, 1);
            await WaitUntil(() => Volatile.Read(ref latest)?.Session == session, "Cached-track fixture did not publish a session snapshot.");
            await Task.Delay(1000); // Let initial decoder/track metadata settle.
            var settledReads = Volatile.Read(ref reads);
            var position = Volatile.Read(ref latest)!.Position;
            await Task.Delay(1200);
            Require(Volatile.Read(ref latest)!.Position > position + .5, "The cache test did not exercise advancing playback.");
            Require(Volatile.Read(ref reads) == settledReads, "Time-position notifications repeatedly fetched track-list JSON.");
            player.SetPause(true);
            player.AddSubtitle(Path.Combine(directory, "同名字幕演示.zh-CN.srt"), false);
            await WaitUntil(() => Volatile.Read(ref latest)?.SubtitleTracks.Count == 1, "Adding a subtitle did not invalidate the track cache.");
            Require(Volatile.Read(ref latest)!.SelectedSubtitleId == -1, "Adding an unselected subtitle stole selection.");
            var chinese = Volatile.Read(ref latest)!.SubtitleTracks.Single().Id;
            player.SelectSubtitle(chinese);
            await WaitUntil(() => Volatile.Read(ref latest)?.SelectedSubtitleId == chinese, "Cached tracks hid a subtitle selection change.");
            player.AddSubtitle(Path.Combine(directory, "同名字幕演示.en.srt"), false);
            await WaitUntil(() => Volatile.Read(ref latest)?.SubtitleTracks.Count == 2, "Second subtitle did not refresh the track cache.");
            Require(Volatile.Read(ref latest)!.SelectedSubtitleId == chinese, "Adding another candidate changed the selected subtitle.");
            var english = Volatile.Read(ref latest)!.SubtitleTracks.Single(track => track.Id != chinese).Id;
            player.RemoveSubtitle(english);
            await WaitUntil(() => Volatile.Read(ref latest)?.SubtitleTracks.Count == 1, "Removing a subtitle left stale cached tracks.");
            player.SelectSubtitle(-1);
            await WaitUntil(() => Volatile.Read(ref latest)?.SelectedSubtitleId == -1, "Subtitle off was hidden by the track cache.");
            Diagnostics["tracks/json-cache"] = JsonSerializer.Serialize(new { settledReads, steadyPlaybackExtraReads = 0,
                totalReadsAfterAddSelectRemove = Volatile.Read(ref reads) });
        });
        await Check("right-channel routing survives stereo to mono and back with real audio samples", async () =>
        {
            var fixture = FeatureFixtures.Create(h264, directory, monoSecondTrack: true);
            using var player = CreateDeferredPlayer();
            var failures = new ConcurrentQueue<PlaybackFailure>(); player.SessionError += failures.Enqueue;
            StartDeferredEvents(player);
            var session = player.Open(fixture, 2); player.SetPause(true);
            await WaitUntil(() => ReadProperty(player, "audio-params/channels") == "stereo", "Stereo source did not initialize.");
            player.SetAudioChannelMode("right");
            InvokePlayerCommand(player, "af", "add", "@smoke-level:lavfi=[astats=metadata=1:reset=1]");
            player.SetPause(false);
            await WaitUntil(() => PeakIsAudible(player), "Stereo right-channel routing produced silence.");
            var stereoPeak = ReadProperty(player, "af-metadata/smoke-level/lavfi.astats.Overall.Peak_level");
            player.SelectAudioTrack(2);
            await WaitUntil(() => ReadProperty(player, "current-tracks/audio/audio-channels") == "1" &&
                ReadProperty(player, "af")?.Contains("c0=c0|c1=c0", StringComparison.Ordinal) == true && PeakIsAudible(player),
                "Switching right-channel mode to a mono track produced silence or stale c1 routing.");
            await Task.Delay(300); // Sample newly decoded mono audio, not the last stereo metadata.
            Require(PeakIsAudible(player), "The mono right-channel output became silent after new frames arrived.");
            var monoPeak = ReadProperty(player, "af-metadata/smoke-level/lavfi.astats.Overall.Peak_level");
            player.SelectAudioTrack(1);
            await WaitUntil(() => ReadProperty(player, "current-tracks/audio/audio-channels") == "2" &&
                ReadProperty(player, "af")?.Contains("c0=c1|c1=c1", StringComparison.Ordinal) == true && PeakIsAudible(player),
                "Switching back to stereo kept mono routing or produced silence.");
            await Task.Delay(300);
            Require(PeakIsAudible(player), "Restored stereo routing became silent after new frames arrived.");
            player.SetPause(true);
            Require(player.CurrentSession == session && failures.IsEmpty, "Channel refresh changed the playback session or reported an error.");
            Diagnostics["audio/stereo-mono-right-channel-peaks"] = JsonSerializer.Serialize(new { stereoPeak, monoPeak,
                stereoRestoredPeak = ReadProperty(player, "af-metadata/smoke-level/lavfi.astats.Overall.Peak_level") });
        });
    }

    private static bool PeakIsAudible(MpvPlayer player) => double.TryParse(
        ReadProperty(player, "af-metadata/smoke-level/lavfi.astats.Overall.Peak_level"), NumberStyles.Float,
        CultureInfo.InvariantCulture, out var level) && double.IsFinite(level) && level > -50;

    // Queue actual native events before starting the unmodified application
    // EventLoop. This deterministically exercises a delayed consumer without
    // blocking a production callback, sending desktop input, or creating a UI.
    private static MpvPlayer CreateDeferredPlayer(string audioDriver = "null")
    {
        var native = MpvNative.Load(); var handle = native.Create();
        try
        {
            Require(handle != IntPtr.Zero, "Could not create the session test player.");
            foreach (var option in new[] { ("config", "no"), ("load-scripts", "no"), ("terminal", "no"),
                ("idle", "yes"), ("vo", "null"), ("ao", audioDriver), ("volume", "0"), ("sub-auto", "no") })
                Require(native.SetOptionString(handle, option.Item1, option.Item2) >= 0, "Headless option failed: " + option.Item1);
            Require(native.Initialize(handle) >= 0, "Headless player initialization failed.");
            Require(native.ObserveProperty(handle, 2, "time-pos", 0) >= 0 &&
                native.ObserveProperty(handle, 7, "track-list", 0) >= 0 &&
                native.ObserveProperty(handle, 8, "sid", 0) >= 0 &&
                native.ObserveProperty(handle, 9, "secondary-sid", 0) >= 0, "Headless property observation failed.");
            var player = new MpvPlayer();
            SetPlayerField(player, "_native", native); SetPlayerField(player, "_handle", handle); SetPlayerField(player, "_initialized", true);
            SetPlayerField(player, "_trackListObserver", 7UL);
            return player;
        }
        catch { if (handle != IntPtr.Zero) native.TerminateDestroy(handle); native.Dispose(); throw; }
    }

    private static void StartDeferredEvents(MpvPlayer player)
    {
        var method = typeof(MpvPlayer).GetMethod("EventLoop", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var thread = new Thread(() => method.Invoke(player, null)) { IsBackground = true, Name = "LocalPlayer deferred session smoke" };
        SetPlayerField(player, "_eventThread", thread); thread.Start();
    }

    private static void SetPlayerField(MpvPlayer player, string name, object value) =>
        typeof(MpvPlayer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(player, value);

    private static long PlayingEntryId(MpvPlayer player)
    {
        var gate = typeof(MpvPlayer).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(player)!;
        lock (gate) return (long)typeof(MpvPlayer).GetMethod("ReadPlayingEntryId", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(player, null)!;
    }
}
