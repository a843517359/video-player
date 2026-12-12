using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalPlayer;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void RunQueueResumeWindowChecks()
    {
        Run("Local playlist roundtrips retain offline paths without accepting network URLs", () => WithQueueRegressionState(folder =>
        {
            var present = Path.Combine(folder, "present.mkv");
            var offline = Path.Combine(folder, "offline.mkv");
            File.WriteAllText(present, "");
            var playlist = Path.Combine(folder, "queue.m3u8");
            File.WriteAllLines(playlist, ["#EXTM3U", "present.mkv", "offline.mkv", "https://example.com/remote.mkv", "present.mkv", "unsupported.xyz"]);
            var entries = QueueFile.Read(playlist);
            True(entries.SequenceEqual(new[] { present, offline }), "Loading a local playlist erased an offline row or accepted a URL.");
            QueueFile.Write(playlist, entries);
            True(QueueFile.Read(playlist).SequenceEqual(entries), "Saving and loading an offline queue changed its paths/order.");
        }));

        Run("Offline queue rows retain order and persistence until explicitly removed", () => WithQueueRegressionState(folder =>
        {
            var available = Path.Combine(folder, "available.mkv");
            var offline = Path.Combine(folder, "offline-device", "later.mkv");
            File.WriteAllText(available, "");
            var initial = new PreferencesStore();
            initial.Value.QueuePaths = [offline, available];
            initial.Value.RestoreQueueOnStartup = true;
            True(initial.Save(), "Fixture preferences could not be saved.");
            var (window, root) = NewWindow();
            var queue = (ObservableCollection<QueueEntry>)Field(window, "_queue")!;
            PumpUntil(() => Field(window, "_queueAvailability") is null, "Startup availability checks never completed.");
            Equal(2, queue.Count, "An unavailable row disappeared at startup.");
            True(queue.Select(item => item.Path).SequenceEqual(new[] { offline, available }), "Restoration changed the saved order.");
            True(!queue[0].IsAvailable && queue[1].IsAvailable, "Offline rows must remain identifiable and selectable.");
            ((TabControl)Element(window, "SidebarTabs")).SelectedItem = Element(window, "PlaylistTab");
            Layout(root, 940, 650);
            True(Descendants<TextBlock>(Element(window, "QueueList")).Any(text => text.Text.Contains("暂不可用") && text.Visibility == Visibility.Visible), "The queue gives no visible unavailable-file explanation.");
            Invoke(window, "SaveProgress");
            True(new PreferencesStore().Value.QueuePaths.SequenceEqual(new[] { offline, available }), "Idle save erased an offline row.");
            Directory.CreateDirectory(Path.GetDirectoryName(offline)!);
            File.WriteAllText(offline, "");
            queue[0].RefreshAvailability();
            True(queue[0].IsAvailable, "A reconnected file remained marked unavailable.");
            ListBox list = (ListBox)Element(window, "QueueList");
            list.SelectedItem = queue[0];
            Invoke(window, "RemoveQueueSelection", list);
            True(new PreferencesStore().Value.QueuePaths.SequenceEqual(new[] { available }), "An explicit removal did not persist.");
            AssertNoNativeSurface(window);
        }));

        Run("Large queue probing runs off the dispatcher and all-offline navigation terminates", () => WithQueueRegressionState(folder =>
        {
            var paths = Enumerable.Range(1, 200).Select(i => Path.Combine(folder, $"offline-{i}.mkv")).ToArray();
            var initial = new PreferencesStore();
            initial.Value.QueuePaths = paths.ToList();
            True(initial.Save(), "Large fixture could not be saved.");
            var (window, _) = NewWindow();
            True(Field(window, "_queueAvailability") is not null, "Large queue validation blocked construction.");
            PumpUntil(() => Field(window, "_queueAvailability") is null, "Availability checks did not finish.");
            True(QueueRows(window).Count == 200 && QueueRows(window).All(item => !item.IsAvailable), "A missing row was lost or remained available.");
            var scan = (Task)Invoke(window, "NavigateQueueAsync", 1, false)!;
            PumpQueueScan(scan);
            True(((TextBlock)Element(window, "StatusText")).Text.Contains("200"), "All-offline navigation did not report its skipped count.");
            AssertNoNativeSurface(window);
        }));

        Run("Two detached windows cannot silently restore a cleared progress position", () => WithQueueRegressionState(folder =>
        {
            var path = Path.Combine(folder, "clip.mkv");
            var seed = new PreferencesStore();
            seed.Value.Bookmarks[path] = new PlaybackBookmark { Position = 120, SubtitleDelay = .5 };
            seed.Value.RecentFiles.Add(new(path, 120, 600, DateTime.UtcNow));
            True(seed.Save(), "History fixture could not be saved.");
            var (first, _) = NewWindow();
            var (second, _) = NewWindow();
            SetField(second, "_currentPath", path);
            SetField(second, "_mediaLoaded", true);
            SetField(second, "_subtitleDelay", .5d);
            SetField(second, "_snapshot", new PlayerSnapshot(false, 125, 600, 75, 1, "no", [], -1));
            Invoke(second, "OnQueueMediaLoaded");
            Invoke(first, "ClearRecentHistory", path);
            Invoke(second, "QueueProgressSave");
            Invoke(second, "SaveProgress");
            var disk = new PreferencesStore().Value;
            True(disk.RecentFiles.Count == 0 && disk.Bookmarks[path].Position == 0 && disk.Bookmarks[path].SubtitleDelay == .5,
                "The old window restored cleared progress or lost subtitles.");
            var live = ((PreferencesStore)Field(second, "_preferences")!).Value;
            True(live.RecentFiles.Count == 0 && live.Bookmarks[path].Position == 0,
                "The old window did not learn about the clear while saving its progress.");
            AssertNoNativeSurface(first);
            AssertNoNativeSurface(second);
        }));

        Run("Resume normalization preserves unknown duration and clears only ended or known near-end positions", () =>
        {
            foreach (var duration in new[] { 0d, -1d, double.NaN, double.PositiveInfinity })
                Equal(120d, PlaybackProgress.NormalizeResumePosition(120, duration, false), "Unknown duration erased progress.");
            Equal(95d, PlaybackProgress.NormalizeResumePosition(95, 100, false), "Exactly five seconds remaining should remain resumable.");
            Equal(0d, PlaybackProgress.NormalizeResumePosition(96, 100, false), "A known near-end position should restart.");
            Equal(0d, PlaybackProgress.NormalizeResumePosition(40, 100, true), "Natural EOF should restart.");
            Equal(0d, PlaybackProgress.NormalizeResumePosition(double.NaN, 100, false), "Invalid position must not enter JSON preferences.");
            Equal(0d, PlaybackProgress.NormalizeResumePosition(-5, 0, false), "Negative position must normalize safely.");
        });

        Run("Ordinary bookmark and recent resume use one rule for unknown duration and EOF", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var path = Path.Combine(folder, "unknown-duration.mkv");
            SetField(window, "_currentPath", path);
            SetField(window, "_mediaLoaded", true);
            (double Position, double Duration, bool Ended, double Expected)[] samples = [(120, 0, false, 120), (120, -1, false, 120), (96, 100, false, 0), (40, 100, true, 0)];
            foreach (var sample in samples)
            {
                SetField(window, "_snapshot", new PlayerSnapshot(true, sample.Position, sample.Duration, 75, 1, "no", [], -1));
                SetField(window, "_ended", sample.Ended);
                Invoke(window, "SaveProgress");
                var stored = new PreferencesStore().Value;
                Equal(sample.Expected, stored.Bookmarks[path].Position, "Ordinary reopen uses a different resume position.");
                Equal(sample.Expected, stored.RecentFiles.Single(item => item.Path == path).Position, "Recent playback uses a different resume position.");
            }
            AssertNoNativeSurface(window);
        }));

        Run("Paused periodic saves preserve activity timestamps and recent ordering", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var prefs = Preferences(window);
            var path = Path.Combine(folder, "paused.mkv");
            var other = Path.Combine(folder, "more-recent.mkv");
            var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            prefs.Value.Bookmarks[path] = new PlaybackBookmark { Position = 120, LastPlayedUtc = old };
            prefs.Value.RecentFiles = [new(other, 10, 100, old.AddDays(1)), new(path, 120, 0, old)];
            SetField(window, "_currentPath", path);
            SetField(window, "_mediaLoaded", true);
            SetField(window, "_snapshot", new PlayerSnapshot(true, 120, 0, 75, 1, "no", [], -1));
            for (var save = 0; save < 3; save++) Invoke(window, "SaveProgress");
            var unchanged = new PreferencesStore().Value;
            Equal(old, unchanged.Bookmarks[path].LastPlayedUtc, "Idle save refreshed bookmark activity time.");
            Equal(old, unchanged.RecentFiles.Single(item => item.Path == path).LastPlayedUtc, "Idle save refreshed recent activity time.");
            Equal(other, unchanged.RecentFiles[0].Path, "A paused file displaced a more recently watched file.");
            SetField(window, "_snapshot", new PlayerSnapshot(true, 125, 0, 75, 1, "no", [], -1));
            Invoke(window, "SaveProgress");
            var advanced = new PreferencesStore().Value;
            True(advanced.Bookmarks[path].LastPlayedUtc > old, "A changed playback position did not update activity time.");
            Equal(advanced.Bookmarks[path].LastPlayedUtc, advanced.RecentFiles[0].LastPlayedUtc, "Bookmark and recent timestamps diverged.");
            var advancedTime = advanced.Bookmarks[path].LastPlayedUtc;
            Invoke(window, "SaveProgress");
            Equal(advancedTime, new PreferencesStore().Value.Bookmarks[path].LastPlayedUtc, "The next paused save refreshed activity again.");
            AssertNoNativeSurface(window);
        }));

        Run("A newly loaded session updates recency once even at the same paused position", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var path = Path.Combine(folder, "reopened.mkv");
            var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var prefs = Preferences(window);
            prefs.Value.Bookmarks[path] = new PlaybackBookmark { Position = 120, LastPlayedUtc = old };
            prefs.Value.RecentFiles = [new(path, 120, 500, old)];
            SetField(window, "_currentPath", path);
            SetField(window, "_mediaLoaded", true);
            SetField(window, "_snapshot", new PlayerSnapshot(true, 120, 500, 75, 1, "no", [], -1));
            Invoke(window, "OnQueueMediaLoaded");
            Invoke(window, "SaveProgress");
            var firstTime = new PreferencesStore().Value.Bookmarks[path].LastPlayedUtc;
            True(firstTime > old, "A deliberate new session kept the old recency.");
            Invoke(window, "SaveProgress");
            Equal(firstTime, new PreferencesStore().Value.Bookmarks[path].LastPlayedUtc, "The new session's idle saves continued changing its time.");
        }));

        Run("Compact controls fit narrow client areas and restore across fullscreen cycles", () => WithQueueRegressionState(_ =>
        {
            var (window, root) = NewWindow();
            Preferences(window).Value.Window.Compact = true;
            Invoke(window, "ApplyWindowedLayout");
            foreach (var size in new[] { new Size(564, 286), new Size(548, 270), new Size(580, 325) })
            {
                Layout(root, size.Width, size.Height);
                AssertTransportControlsFit(window, root, size);
            }
            Render(root, 580, 325, "compact-client-580.png");
            Apply(window, true);
            True(((ColumnDefinition)window.FindName("TransportStartColumn")).Width.IsStar, "Fullscreen retained compact transport columns.");
            Apply(window, false);
            True(((ColumnDefinition)window.FindName("TransportStartColumn")).Width.IsAuto, "Leaving fullscreen did not restore compact columns.");
            Layout(root, 564, 286);
            AssertTransportControlsFit(window, root, new Size(564, 286));
            Render(root, 564, 286, "compact-client-564.png");
            Preferences(window).Value.Window.Compact = false;
            Invoke(window, "ApplyWindowedLayout");
            Layout(root, 940, 650);
            AssertTransportControlsFit(window, root, new Size(940, 650));
            AssertNoNativeSurface(window);
        }));

        Run("Compact idle open-video action remains fully clickable and restores its normal appearance", () => WithQueueRegressionState(_ =>
        {
            var (window, root) = NewWindow();
            Preferences(window).Value.Window.Compact = true;
            Invoke(window, "ApplyWindowedLayout");
            var action = (Button)Element(window, "EmptyOpenButton");
            foreach (var size in new[] { new Size(548, 270), new Size(564, 286), new Size(580, 325) })
            {
                Layout(root, size.Width, size.Height);
                var visibleVideo = Bounds(Element(window, "VideoContainer"), root);
                True(visibleVideo.Contains(Bounds(action, root)), $"The idle open-video button is clipped in client area {size}.");
                True(action.IsEnabled && action.IsHitTestVisible && action.ActualHeight >= 32 && action.ActualWidth >= 100,
                    "The compact idle action must remain an enabled, usable click target.");
            }
            Equal(Visibility.Collapsed, Element(window, "EmptyStateIcon").Visibility, "Compact idle icon should not consume the video area.");
            Equal(Visibility.Collapsed, Element(window, "EmptyStateFormats").Visibility, "Compact format labels should not consume the video area.");
            Layout(root, 564, 286);
            Render(root, 564, 286, "compact-idle-client-564.png");
            Apply(window, true);
            Equal(Visibility.Visible, Element(window, "EmptyStateIcon").Visibility, "Fullscreen inherited compact idle decorations.");
            Equal(new Thickness(28, 12, 28, 12), action.Padding, "Fullscreen did not restore normal action padding.");
            Apply(window, false);
            Equal(Visibility.Collapsed, Element(window, "EmptyStateIcon").Visibility, "Returning to compact mode did not collapse the idle icon.");
            Preferences(window).Value.Window.Compact = false;
            Invoke(window, "ApplyWindowedLayout");
            Equal(Visibility.Visible, Element(window, "EmptyStateFormats").Visibility, "Normal idle format labels were not restored.");
            Equal(new Thickness(30), Element(window, "EmptyState").Margin, "Normal idle margins changed.");
            Equal(24d, ((TextBlock)Element(window, "EmptyStateTitle")).FontSize, "Normal idle title size changed.");
            Equal(new Thickness(28, 12, 28, 12), action.Padding, "Normal idle button padding changed.");
            AssertNoNativeSurface(window);
        }));

        Run("Directory enumeration fills a single-video queue asynchronously in natural order", () => WithQueueRegressionState(folder =>
        {
            var paths = new[] { "Episode10.mkv", "Episode2.mkv", "Episode1.mkv" }.Select(name => Path.Combine(folder, name)).ToArray();
            foreach (var path in paths) File.WriteAllText(path, "");
            var (window, _) = NewWindow();
            Invoke(window, "SetQueue", (object)new[] { paths[1] });
            var resets = 0;
            ((INotifyCollectionChanged)QueueRows(window)).CollectionChanged += (_, _) => resets++;
            SetField(window, "_currentPath", paths[1]);
            SetField(window, "_mediaLoaded", true);
            var scan = (Task)Invoke(window, "ScanFolderQueueAsync", folder, paths[1], false)!;
            Equal(1, QueueRows(window).Count, "Directory enumeration blocked and replaced the queue synchronously.");
            PumpQueueScan(scan);
            True(QueueRows(window).Select(item => item.Path).SequenceEqual(new[] { paths[2], paths[1], paths[0] }), "Background enumeration lost natural filename ordering.");
            Equal(1, resets, "Directory fill should publish a single collection reset instead of one event per file.");
            Equal(paths[1], (string)Field(window, "_currentPath")!, "Directory fill changed the video selected for immediate playback.");
            AssertNoNativeSurface(window);
        }));

        Run("A late directory result cannot overwrite a newer scan or video", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var older = Path.Combine(folder, "older.mkv");
            var newer = Path.Combine(folder, "newer.mkv");
            var neighbor = Path.Combine(folder, "neighbor.mkv");
            var first = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            SetField(window, "_folderQueueReader", new Func<string, CancellationToken, Task<IReadOnlyList<string>>>((_, _) => ++calls == 1 ? first.Task : second.Task));
            Invoke(window, "SetQueue", (object)new[] { older });
            SetField(window, "_currentPath", older); SetField(window, "_mediaLoaded", true);
            var oldScan = (Task)Invoke(window, "ScanFolderQueueAsync", folder, older, false)!;
            Invoke(window, "SetQueue", (object)new[] { newer });
            SetField(window, "_currentPath", newer);
            var newScan = (Task)Invoke(window, "ScanFolderQueueAsync", folder, newer, false)!;
            first.SetResult([older, neighbor]); PumpQueueScan(oldScan);
            True(QueueRows(window).Select(item => item.Path).SequenceEqual(new[] { newer }), "A canceled scan replaced the newer video queue.");
            second.SetResult([newer, neighbor]); PumpQueueScan(newScan);
            True(QueueRows(window).Select(item => item.Path).SequenceEqual(new[] { newer, neighbor }), "The current scan was incorrectly rejected.");
            AssertNoNativeSurface(window);
        }));

        Run("User queue edits cancel pending directory fill even when the reader ignores cancellation", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var path = Path.Combine(folder, "playing.mkv");
            var appended = Path.Combine(folder, "user-added.mkv");
            File.WriteAllText(appended, "");
            var pending = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observed = default;
            SetField(window, "_folderQueueReader", new Func<string, CancellationToken, Task<IReadOnlyList<string>>>((_, token) => { observed = token; return pending.Task; }));
            Invoke(window, "SetQueue", (object)new[] { path });
            SetField(window, "_currentPath", path); SetField(window, "_mediaLoaded", true);
            var scan = (Task)Invoke(window, "ScanFolderQueueAsync", folder, path, false)!;
            pending.SetResult([path, Path.Combine(folder, "directory-neighbor.mkv")]);
            Invoke(window, "AppendQueuePaths", (object)new[] { appended });
            True(observed.IsCancellationRequested, "A queue edit did not cancel the pending reader.");
            PumpQueueScan(scan);
            True(QueueRows(window).Select(item => item.Path).SequenceEqual(new[] { path, appended }), "A late scan erased the user's appended row.");
            AssertNoNativeSurface(window);
        }));

        Run("Canceled or closing sessions reject pending directory callbacks", () => WithQueueRegressionState(folder =>
        {
            foreach (var closing in new[] { false, true })
            {
                var (window, _) = NewWindow();
                var path = Path.Combine(folder, "session.mkv");
                var pending = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                SetField(window, "_folderQueueReader", new Func<string, CancellationToken, Task<IReadOnlyList<string>>>((_, _) => pending.Task));
                Invoke(window, "SetQueue", (object)new[] { path });
                SetField(window, "_currentPath", path); SetField(window, "_mediaLoaded", true);
                var scan = (Task)Invoke(window, "ScanFolderQueueAsync", folder, path, false)!;
                if (closing) SetField(window, "_closing", true);
                else Invoke(window, "CancelPendingFolderQueueScan");
                pending.SetResult([path, Path.Combine(folder, "late.mkv")]); PumpQueueScan(scan);
                Equal(1, QueueRows(window).Count, "A closed/canceled session accepted a late directory result.");
                AssertNoNativeSurface(window);
            }
        }));
    }

    private static ObservableCollection<QueueEntry> QueueRows(MainWindow window) => (ObservableCollection<QueueEntry>)Field(window, "_queue")!;

    private static void PumpQueueScan(Task scan)
    {
        if (!scan.IsCompleted)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            var timeout = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) => frame.Continue = false;
            _ = scan.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
            timeout.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); }
        }
        True(scan.IsCompleted, "The detached directory callback did not complete within five seconds.");
        scan.GetAwaiter().GetResult();
    }

    private static void WithQueueRegressionState(Action<string> check)
    {
        var previous = Environment.GetEnvironmentVariable("LOCALPLAYER_DATA_DIR");
        var folder = Path.Combine(output, "queue-regression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", Path.Combine(folder, "state"));
        try { check(folder); }
        finally { Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", previous); }
    }

    private static void AssertTransportControlsFit(MainWindow window, Grid root, Size viewport)
    {
        var controls = Descendants<FrameworkElement>(Element(window, "PlaybackControls"))
            .Where(item => item is Button or ComboBox).Where(item => item.Visibility == Visibility.Visible && item.ActualWidth > 0).ToArray();
        foreach (var item in controls)
        {
            var bounds = Bounds(item, root);
            True(bounds.Left >= -.5 && bounds.Top >= -.5 && bounds.Right <= viewport.Width + .5 && bounds.Bottom <= viewport.Height + .5,
                $"{item.Name} lies outside the client area {viewport}.");
        }
        for (var left = 0; left < controls.Length; left++)
            for (var right = left + 1; right < controls.Length; right++)
            {
                var intersection = Rect.Intersect(Bounds(controls[left], root), Bounds(controls[right], root));
                True(intersection.IsEmpty || intersection.Width <= .5 || intersection.Height <= .5,
                    $"Transport controls overlap in client area {viewport}: {controls[left].Name} / {controls[right].Name}.");
            }
    }
}
