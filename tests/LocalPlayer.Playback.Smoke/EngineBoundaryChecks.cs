using System.Collections.Concurrent;
using System.Diagnostics;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static async Task VerifyEngineBoundariesAsync(string video)
    {
        await Check("same path gets a fresh session and stale events cannot close it", () =>
        {
            var sessions = new PlaybackSessionManager();
            var first = sessions.Begin(100, video);
            sessions.Started(100);
            var second = sessions.Begin(101, video);
            Require(first.Generation != second.Generation && sessions.Loaded() is null,
                "Old file load crossed a replacement.");
            sessions.Started(101);
            Require(sessions.End(100) is null && sessions.Loaded() == second && sessions.Loaded() is null,
                "The new entry was incorrectly ended or loaded twice.");
            Require(sessions.End(101) == second && sessions.End(101) is null && sessions.Loaded() is null,
                "An ended entry accepted callbacks.");
            sessions.Reset();
            Require(sessions.Current is null && !sessions.IsRecovering && !sessions.IsPresent,
                "Reset left an active entry.");
            return Task.CompletedTask;
        });

        await Check("repeated event overflows keep their original deadline and stop at a replacement", () =>
        {
            var sessions = new PlaybackSessionManager();
            var second = Stopwatch.Frequency;
            sessions.Begin(20, video);
            sessions.BeginRecovery(0);
            sessions.BeginRecovery(4 * second);
            Require(sessions.Recover(-1, false, 5 * second) == RecoveryResult.LostOpening && sessions.HasEnded,
                "Repeated overflow postponed a missing entry.");
            sessions.Begin(21, video);
            sessions.BeginRecovery(6 * second);
            var last = sessions.Begin(22, video);
            Require(!sessions.IsRecovering && sessions.Recover(21, true, 8 * second) == RecoveryResult.Pending,
                "Old recovery survived replacement.");
            sessions.Started(22);
            Require(sessions.Loaded() == last, "Replacement was not loaded.");
            sessions.BeginRecovery(9 * second);
            Require(sessions.Recover(22, false, 14 * second) == RecoveryResult.LostPlayback &&
                !sessions.HasEnded && sessions.IsPresent, "A delayed running entry was treated as a failed open.");
            return Task.CompletedTask;
        });

        await Check("failed native startup releases the handle and allows a retry", () =>
        {
            using var player = new MpvPlayer();
            try
            {
                player.Engine.Initialize(() => throw new InvalidOperationException("test startup"), () => { });
                throw new Exception("Unexpected successful setup.");
            }
            catch (InvalidOperationException ex) when (ex.Message == "test startup") { }
            Require(!player.IsInitialized, "A failed engine reported ready.");
            player.Engine.Initialize(() =>
            {
                player.Engine.SetOption("config", "no");
                player.Engine.SetOption("load-scripts", "no");
                player.Engine.SetOption("vo", "null");
                player.Engine.SetOption("ao", "null");
                player.Engine.SetOption("idle", "yes");
            }, player.ObservePlaybackProperties);
            Require(player.IsInitialized, "Retry was blocked by the failed attempt.");
            return Task.CompletedTask;
        });

        await Check("failed subscribers do not suppress other listeners, snapshots or a later open", async () =>
        {
            using var player = CreateDeferredPlayer();
            var received = new ConcurrentQueue<PlaybackSession>();
            var warnings = new ConcurrentQueue<string>();
            var snapshots = new ConcurrentQueue<PlayerSnapshot>();
            player.Diagnostic += _ => throw new InvalidOperationException("unavailable log");
            player.Diagnostic += warnings.Enqueue;
            player.SessionFileLoaded += _ => throw new InvalidOperationException("broken listener");
            player.SessionFileLoaded += received.Enqueue;
            player.SnapshotChanged += snapshots.Enqueue;
            var first = player.Open(video, 1, true);
            StartDeferredEvents(player);
            await WaitUntil(() => snapshots.Any(item => item.Session == first), "First playback lost snapshots.");
            var next = player.Open(video, 2, true);
            await WaitUntil(() => snapshots.Any(item => item.Session == next), "Replacement lost snapshots.");
            Require(received.SequenceEqual([first, next]) && warnings.Count == 2 &&
                warnings.All(message => message.Contains("broken listener")), "Event failure was silent or spread to siblings.");
        });

        await Check("worker-initiated disposal never joins itself or publishes compatibility callbacks", async () =>
        {
            using var player = CreateDeferredPlayer();
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int callbacks = 0;
            player.SessionFileLoaded += _ => { player.Dispose(); closed.TrySetResult(); };
            player.FileLoaded += () => Interlocked.Increment(ref callbacks);
            player.Open(video, 1, true);
            StartDeferredEvents(player);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await player.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Require(callbacks == 0 && !player.IsInitialized && player.CurrentSession is null,
                "The disposed worker still notified the frontend.");
        });
    }
}
