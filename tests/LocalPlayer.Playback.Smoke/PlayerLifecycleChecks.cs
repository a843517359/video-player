using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using LocalPlayer.Playback;

internal static partial class Program
{
    private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private static MpvNative NativeOf(MpvPlayer player) =>
        (MpvNative)typeof(MpvPlayer).GetField("_native", NonPublicInstance)!.GetValue(player)!;

    private static void ReplaceNative(MpvNative native, string field, Delegate replacement) =>
        typeof(MpvNative).GetField(field, NonPublicInstance)!.SetValue(native, replacement);

    private static object? InvokeMpvMethod(MpvPlayer player, string name, params object[] args) =>
        typeof(MpvPlayer).GetMethod(name, NonPublicInstance)!.Invoke(player, args);

    private static async Task VerifyPlayerLifecycleAsync(string video)
    {
        foreach (var mode in new[] { "sharpen", "amd" })
        {
            await Check(mode + " removal failure cannot block Stop or leak into a replacement", async () =>
            {
                using var player = CreateDeferredPlayer();
                var native = NativeOf(player);
                var command = native.Command;
                var set = native.SetPropertyString;
                var option = mode == "amd" ? "vf" : "glsl-shaders";
                int failures = 0, restores = 0;
                var rejectRestore = false;
                MpvNative.CommandDelegate failRemove = (handle, args) =>
                {
                    string? Arg(int index) => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(args, index * IntPtr.Size));
                    if ((Arg(0) == "vf" && Arg(1) == "remove") ||
                        (Arg(0) == "change-list" && Arg(1) == "glsl-shaders" && Arg(2) == "remove"))
                    {
                        failures++;
                        return -12;
                    }
                    if (Arg(0) == "vf" && Arg(1) == "add" && Arg(2)!.Contains("sr_amf"))
                    {
                        // Keep a real labelled graph on non-AMD test devices.
                        NativeCommand(native, handle, "vf", "add", "@localplayer-sr:lavfi=[null]");
                        return 0;
                    }
                    return command(handle, args);
                };
                MpvNative.SetPropertyStringDelegate failRestore = (handle, name, value) =>
                {
                    if (name == "file-local-options/" + option && rejectRestore)
                    {
                        restores++;
                        return -12;
                    }
                    return set(handle, name, value);
                };
                ReplaceNative(native, "Command", failRemove);
                ReplaceNative(native, "SetPropertyString", failRestore);
                var session = player.Open(video, 1, true);
                await WaitUntil(() => PlayingEntryId(player) == session.PlaylistEntryId && ReadProperty(player, "time-pos") != null,
                    "Initial video did not load.");
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    rejectRestore = false;
                    InvokeMpvMethod(player, "InstallEnhancement", new EnhancementPlan(mode, 640, 360, ""));
                    Require(!string.IsNullOrEmpty(ReadProperty(player, option)), "Native enhancement was not installed.");
                    rejectRestore = attempt > 0;
                    InvokeMpvMethod(player, "ResetEnhancement");
                    Require(failures == attempt + 1 && restores == attempt, "Remove/restore failures were not exercised.");
                    if (attempt == 0)
                    {
                        Require(string.IsNullOrEmpty(ReadProperty(player, option)), "Could not restore the original filter list.");
                        continue;
                    }
                    Require(!string.IsNullOrEmpty(ReadProperty(player, option)), "Expected a stuck native effect.");
                    if (attempt == 2)
                    {
                        player.Stop();
                        Require(player.CurrentSession is null, "Stop retained a session after failed effect cleanup.");
                    }
                    var next = player.OpenExisting(video, attempt + 1, true);
                    await WaitUntil(() => PlayingEntryId(player) == next.PlaylistEntryId && ReadProperty(player, "time-pos") != null,
                        "Replacement did not load after failed effect cleanup.");
                    Require(string.IsNullOrEmpty(ReadProperty(player, option)), "File-local enhancement leaked into the replacement.");
                }
            });
        }

        foreach (var timeout in new[] { false, true })
        {
            await Check(timeout ? "lost opening events time out once and a new file can load"
                : "slow opening after overflow still recovers beyond five seconds", async () =>
            {
                using var player = CreateDeferredPlayer();
                var loaded = new ConcurrentQueue<PlaybackSession>();
                var failures = new ConcurrentQueue<PlaybackFailure>();
                player.SessionFileLoaded += loaded.Enqueue;
                player.SessionError += failures.Enqueue;
                var session = player.Open(video, 1, true);
                await WaitUntil(() => PlayingEntryId(player) == session.PlaylistEntryId && ReadProperty(player, "time-pos") != null,
                    "Recovery fixture did not load.");
                var native = NativeOf(player);
                var get = native.GetPropertyString;
                MpvNative.GetPropertyStringDelegate slow = (handle, name) => name == "time-pos" ? IntPtr.Zero : get(handle, name);
                ReplaceNative(native, "GetPropertyString", slow);
                InvokeMpvMethod(player, "BeginOverflowRecovery");
                SetPlayerField(player, "_recoveryStarted", Stopwatch.GetTimestamp() - (timeout ? 31 : 6) * Stopwatch.Frequency);
                Require(InvokeMpvMethod(player, "TryRecoverOverflow") is false, "Recovery succeeded without media time.");
                ReplaceNative(native, "GetPropertyString", get);
                if (!timeout)
                    Require(InvokeMpvMethod(player, "TryRecoverOverflow") is true, "Slow opening was abandoned too early.");
                StartDeferredEvents(player);
                if (timeout)
                {
                    await WaitUntil(() => !failures.IsEmpty && ReadProperty(player, "idle-active") == "yes",
                        "Unrecoverable opening did not stop.");
                    Require(failures.Single().IsFatal && failures.Single().Session == session && loaded.IsEmpty,
                        "Timed-out session reported a warning or accepted a late Loaded event.");
                    session = player.Open(video, 3, true);
                }
                await WaitUntil(() => !loaded.IsEmpty, "New session did not load after overflow.");
                Require(loaded.Single() == session && failures.Count == (timeout ? 1 : 0), "Duplicated or stale overflow callbacks.");
            });
        }

        await Check("asynchronous disposal waits for a single native teardown without blocking the caller", async () =>
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var player = CreateDeferredPlayer();
            var native = NativeOf(player);
            var terminate = native.TerminateDestroy;
            var calls = 0;
            MpvNative.TerminateDestroyDelegate delayed = handle =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                terminate(handle);
            };
            ReplaceNative(native, "TerminateDestroy", delayed);
            StartDeferredEvents(player);
            var first = player.DisposeAsync().AsTask();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
                var second = player.DisposeAsync().AsTask();
                await Task.Delay(50);
                Require(!first.IsCompleted && !second.IsCompleted, "DisposeAsync blocked the caller or returned before native teardown.");
                release.Set();
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
                Require(calls == 1 && !player.IsInitialized, "Concurrent disposal released the native handle incorrectly.");
            }
            finally { release.Set(); await player.DisposeAsync(); }
        });
    }
}
