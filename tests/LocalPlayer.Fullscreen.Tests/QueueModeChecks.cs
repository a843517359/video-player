using System.IO;
using System.Windows.Threading;
using LocalPlayer;
using LocalPlayer.Controllers;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void RunQueueModeChecks()
    {
        Run("Compact and fullscreen changes preserve the original placement and sidebar choice", () =>
        {
            var options = new WindowPreferences { Compact = true, SidebarHidden = true };
            var modes = new WindowModeController(options);
            var normal = new WindowPlacement(-1500, 80, 1280, 880, true);
            var compact = new WindowPlacement(30, 40, 620, 405, false);
            modes.EnterCompact(normal);
            modes.EnterCompact(compact);
            modes.Remember(compact, fullscreen: false);
            modes.Remember(new(0, 0, 1920, 1080, false), fullscreen: true);
            True(options.Maximized && modes.StartupSize == (1280d, 880d), "Compact size replaced the normal bounds.");
            True(modes.StartupPosition(-1920, 0, 3840, 1080) == (-1500d, 80d), "Secondary monitor position was lost.");
            True(modes.StartupPosition(0, 0, 1920, 1080) is null, "Restored a position on a disconnected monitor.");
            True(!modes.ShowSidebar && modes.ToggleSidebar() == normal, "Sidebar did not exit compact mode.");
            True(modes.ShowSidebar && !options.Compact && modes.ToggleTopmost() && options.AlwaysOnTop,
                "Window preferences disagree with the selected mode.");
        });

        Run("Queue controller updates one snapshot per edit and preserves the running export order", () =>
            WithQueueRegressionState(folder =>
            {
                var rows = new QueueCollection();
                var prefs = new PlayerPreferences();
                var queue = new QueueController(rows, prefs, new(), new(), _ => throw new InvalidOperationException());
                int edits = 0;
                queue.Changed += persist => { if (persist) edits++; };
                var paths = new[] { "a.mkv", "b.mkv", "c.mkv" }.Select(name => Path.Combine(folder, name)).ToArray();
                Equal(3, queue.Append(paths), "Append lost entries.");
                Equal(0, queue.Append(paths), "Duplicate append counted as an edit.");
                var snapshot = rows.Paths;
                var destination = Path.Combine(folder, "snapshot.m3u8");
                var export = queue.ExportAsync(destination);
                True(queue.Move(rows[0], rows[2], after: true), "Move rejected.");
                Equal(2, rows.IndexOfPath(paths[0]), "Path index no longer followed the moved row.");
                True(prefs.QueuePaths.SequenceEqual(new[] { paths[1], paths[2], paths[0] }), "Stored order is stale.");
                True(!queue.Move(rows[2], rows[1], after: true), "A redundant move was reported as an edit.");
                Equal(2, edits, "Unexpected number of preference snapshots.");
                Equal(3, export.GetAwaiter().GetResult(), "Export count mismatch.");
                True(snapshot.SequenceEqual(paths) && QueueFile.Read(destination).SequenceEqual(paths),
                    "An in-flight export observed a later queue edit.");
            }));

        Run("Reopening the same path invalidates an earlier folder scan even without cancellation", () =>
            WithQueueRegressionState(folder =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var playback = new PlaybackController();
                var rows = new QueueCollection();
                var queue = new QueueController(rows, new(), playback, new(), action => dispatcher.InvokeAsync(action).Task);
                string path = Path.Combine(folder, "clip.mkv");
                playback.Begin(new PlaybackSession(1, 2, path));
                queue.Append([path]);
                var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                queue.ReadFolderAsync = (_, _) => delayed.Task;
                bool applied = false;
                var scan = queue.ScanAsync(folder, path, () => applied = true, error => throw error);
                playback.Begin(new PlaybackSession(2, 3, path));
                delayed.SetResult([path, Path.Combine(folder, "old.mkv")]);
                PumpQueueScan(scan);
                True(!queue.IsScanning && !applied && rows.Count == 1, "Old scan reached the second session.");
            }));

        Run("Queue edits invalidate navigation work that is already waiting on the dispatcher", () =>
            WithQueueRegressionState(folder =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var playback = new PlaybackController();
                var rows = new QueueCollection();
                var queue = new QueueController(rows, new(), playback, new(), action => dispatcher.InvokeAsync(action).Task);
                var first = Path.Combine(folder, "one.mkv");
                var second = Path.Combine(folder, "two.mkv");
                File.WriteAllBytes(second, []);
                playback.Begin(new PlaybackSession(1, 1, first));
                queue.Append([first, second]);
                bool changed = false;
                var navigating = queue.NavigateAsync(1, false, _ => changed = true, error => throw error);
                queue.Remove(rows[1]);
                PumpQueueScan(navigating);
                True(!changed && rows.Count == 1, "Stale navigation reopened a removed queue item.");
            }));

        Run("An EOF received during manual navigation does not override the requested previous item", () =>
            WithQueueRegressionState(folder =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var playback = new PlaybackController();
                var queue = new QueueController(new(), new(), playback, new(), action => dispatcher.InvokeAsync(action).Task);
                var paths = new[] { "previous.mkv", "playing.mkv", "next.mkv" }.Select(name => Path.Combine(folder, name)).ToArray();
                foreach (var path in paths) File.WriteAllBytes(path, []);
                var session = new PlaybackSession(1, 1, paths[1]);
                playback.Begin(session);
                playback.Loaded(session);
                queue.Append(paths);
                var opened = new List<string?>();
                bool Open(QueueStep step) { opened.Add(step.Path); return true; }
                var manual = queue.NavigateAsync(-1, false, Open, error => throw error);
                playback.End(session);
                var automatic = queue.NavigateAsync(1, true, Open, error => throw error);
                PumpQueueScan(Task.WhenAll(manual, automatic));
                True(opened.SequenceEqual(new[] { paths[0] }), "Automatic continuation won over a manual previous request.");
            }));
    }
}
