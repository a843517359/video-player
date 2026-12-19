using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalPlayer;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;
using LocalPlayer.Views;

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
            bool failed = false;
            try { QueueFile.Write(playlist, [present, "invalid\0path.mkv"]); }
            catch (ArgumentException) { failed = true; }
            True(failed && QueueFile.Read(playlist).SequenceEqual(entries), "A failed export damaged the previous playlist.");
            True(!Directory.EnumerateFiles(folder, ".playlist.*.tmp").Any(), "A failed export leaked a temporary file.");
        }));

        Run("Explicit playlists preserve rows beyond the startup restore limit", () => WithQueueRegressionState(folder =>
        {
            var paths = Enumerable.Range(0, PlayerPreferences.MaxRestoredQueueEntries + 1)
                .Select(i => Path.Combine(folder, $"video{i:D5}.mkv")).ToArray();
            var playlist = Path.Combine(folder, "large.m3u8");
            Equal(paths.Length, QueueFile.Write(playlist, paths.Append(paths[0])), "Export count must match actual unique rows.");
            True(QueueFile.Read(playlist).SequenceEqual(paths), "Explicit playlist was truncated at the preference limit.");
            var (window, _) = NewWindow();
            Invoke(window, "SetQueue", (object)paths);
            Equal(paths.Length, QueueRows(window).Count, "The live queue discarded rows above the restore limit.");
            True(Element(window, "QueueCount").ToolTip is string message && message.Contains("10000"), "Unannounced restore limit.");
            Equal(PlayerPreferences.MaxRestoredQueueEntries, Preferences(window).Value.QueuePaths.Count, "Startup snapshot should stay bounded.");
            ShutdownWindow(window);
        }));

        Run("Single-row edits return before the preferences writer acquires its mutex", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var path = Path.Combine(folder, "queued.mkv");
            // A synchronous Save here could acquire the mutex recursively on
            // this thread. A worker cannot write until we release ownership.
            using var mutex = new Mutex(false, (string)Field(Preferences(window), "_mutexName")!);
            True(mutex.WaitOne(0), "Test profile lock was already owned.");
            try
            {
                Invoke(window, "SetQueue", (object)new[] { path });
                Equal(path, QueueRows(window).Single().Path, "UI queue was not updated immediately.");
                Equal(0, new PreferencesStore().Value.QueuePaths.Count, "A small queue performed a synchronous disk write.");
            }
            finally { mutex.ReleaseMutex(); }
            PumpUntil(() => new PreferencesStore().Value.QueuePaths.SequenceEqual(new[] { path }), "Asynchronous save never committed.");
            AssertNoNativeSurface(window);
        }));

        Run("Changing restore preference and appending duplicates leave a pending scan alive", () => WithQueueRegressionState(folder =>
        {
            var (window, _) = NewWindow();
            var playing = Path.Combine(folder, "playing.mkv");
            var neighbor = Path.Combine(folder, "neighbor.mkv");
            File.WriteAllText(playing, "");
            var reader = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observed = default;
            SetField(window, "_folderQueueReader", new Func<string, CancellationToken, Task<IReadOnlyList<string>>>((_, token) =>
            {
                observed = token;
                return reader.Task;
            }));
            Invoke(window, "SetQueue", (object)new[] { playing });
            SeedPlaying(window, playing);
            var scan = window.ScanFolderQueueAsync(folder, playing);
            Invoke(window, "ExecuteQueueCommand", new QueueCommandEventArgs("restore", false), (ListBox)Element(window, "QueueList"));
            True(!observed.IsCancellationRequested, "A preference-only change canceled directory discovery.");
            Invoke(window, "AppendQueuePaths", (object)new[] { playing });
            True(!observed.IsCancellationRequested, "An unchanged queue canceled directory discovery.");
            reader.SetResult([playing, neighbor]);
            PumpQueueScan(scan);
            True(QueueRows(window).Select(row => row.Path).SequenceEqual(new[] { playing, neighbor }), "A valid scan was lost.");
            FlushProgress(window);
            True(!new PreferencesStore().Value.RestoreQueueOnStartup, "Restore preference was not persisted.");
            AssertNoNativeSurface(window);
        }));

        Run("Queue index follows mutations and only the two playing flags change", () =>
        {
            var rows = new QueueCollection { new("first.mkv", true), new("second.mkv", true), new("third.mkv", true) };
            var changes = new List<string>();
            foreach (var row in rows) row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(row.IsPlaying)) changes.Add(row.Path); };
            rows.MarkPlaying("FIRST.mkv");
            rows.MarkPlaying("first.mkv");
            rows.Move(0, 2);
            rows.MarkPlaying("third.mkv");
            True(changes.SequenceEqual(new[] { "first.mkv", "first.mkv", "third.mkv" }), "Unexpected playing-row notifications.");
            var previous = rows.FindPath("third.mkv")!;
            rows.Remove(previous);
            rows.MarkPlaying("third.mkv");
            True(!previous.IsPlaying && rows.FindPath("third.mkv") is null, "A removed row remained in the path index.");
        });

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
            FlushProgress(window);
            True(new PreferencesStore().Value.QueuePaths.SequenceEqual(new[] { offline, available }), "Idle save erased an offline row.");
            Directory.CreateDirectory(Path.GetDirectoryName(offline)!);
            File.WriteAllText(offline, "");
            queue[0].RefreshAvailability();
            True(queue[0].IsAvailable, "A reconnected file remained marked unavailable.");
            ListBox list = (ListBox)Element(window, "QueueList");
            list.SelectedItem = queue[0];
            Invoke(window, "RemoveQueueSelection", list);
            FlushProgress(window);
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

        Run("History rows finish availability checks off the dispatcher and follow selection", () => WithQueueRegressionState(folder =>
        {
            var now = DateTime.UtcNow;
            var present = Path.Combine(folder, "present.mkv");
            File.WriteAllText(present, "");
            var history = new HistoryWindow([new(present, 10, 100, now), new(Path.Combine(folder, "offline.mkv"), 0, 0, now.AddDays(-1))]);
            try
            {
                var list = (ListBox)history.FindName("HistoryList");
                var button = (Button)history.FindName("ContinueButton");
                var status = (TextBlock)history.FindName("StatusText");
                True(!button.IsEnabled && status.Text.Contains("正在检查"), "History construction synchronously resolved files.");
                PumpUntil(() => button.IsEnabled, "A playable history row never became selectable.");
                list.SelectedIndex = 1;
                PumpUntil(() => status.Text.Contains("暂不可用"), "The missing history file did not receive an offline status.");
                True(!button.IsEnabled, "The missing history file can still be played.");
                list.SelectedIndex = 0;
                True(button.IsEnabled, "Selecting the verified row retriggered a file check.");
                True(PresentationSource.FromVisual(history) is null, "History test created a desktop surface.");
            }
            finally { history.Close(); }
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
            SetField(second, "_subtitleDelay", .5d);
            SeedPlaying(second, path, new PlayerSnapshot(false, 125, 600, 75, 1, "no", [], -1));
            Invoke(second, "OnQueueMediaLoaded");
            Invoke(first, "ClearRecentHistory", path);
            FlushProgress(first);
            Invoke(second, "QueueProgressSave");
            FlushProgress(second);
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
            (double Position, double Duration, bool Ended, double Expected)[] samples = [(120, 0, false, 120), (120, -1, false, 120), (96, 100, false, 0), (40, 100, true, 0)];
            foreach (var sample in samples)
            {
                SeedPlaying(window, path, new PlayerSnapshot(true, sample.Position, sample.Duration, 75, 1, "no", [], -1), sample.Ended);
                FlushProgress(window);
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
            SeedPlaying(window, path, new PlayerSnapshot(true, 120, 0, 75, 1, "no", [], -1));
            for (var save = 0; save < 3; save++) FlushProgress(window);
            var unchanged = new PreferencesStore().Value;
            Equal(old, unchanged.Bookmarks[path].LastPlayedUtc, "Idle save refreshed bookmark activity time.");
            Equal(old, unchanged.RecentFiles.Single(item => item.Path == path).LastPlayedUtc, "Idle save refreshed recent activity time.");
            Equal(other, unchanged.RecentFiles[0].Path, "A paused file displaced a more recently watched file.");
            SeedPlaying(window, path, new PlayerSnapshot(true, 125, 0, 75, 1, "no", [], -1));
            FlushProgress(window);
            var advanced = new PreferencesStore().Value;
            True(advanced.Bookmarks[path].LastPlayedUtc > old, "A changed playback position did not update activity time.");
            Equal(advanced.Bookmarks[path].LastPlayedUtc, advanced.RecentFiles[0].LastPlayedUtc, "Bookmark and recent timestamps diverged.");
            var advancedTime = advanced.Bookmarks[path].LastPlayedUtc;
            FlushProgress(window);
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
            SeedPlaying(window, path, new PlayerSnapshot(true, 120, 500, 75, 1, "no", [], -1));
            Invoke(window, "OnQueueMediaLoaded");
            FlushProgress(window);
            var firstTime = new PreferencesStore().Value.Bookmarks[path].LastPlayedUtc;
            True(firstTime > old, "A deliberate new session kept the old recency.");
            FlushProgress(window);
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
            Invoke(window, "SetFullscreenControlsVisible", true);
            Layout(root, 960, 540);
            AssertFullscreenGeometry(window, root, 960, 540, dockVisible: true);
            Apply(window, false);
            True(((ColumnDefinition)window.FindName("TransportStartColumn")).Width.IsAuto, "Leaving fullscreen did not restore compact columns.");
            Layout(root, 564, 286);
            Equal(Visibility.Collapsed, Element(window, "FullscreenDock").Visibility, "The dock stayed visible in compact mode.");
            Near(80, root.RowDefinitions[2].ActualHeight, "Compact controls did not recover their original height.");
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
            SeedPlaying(window, paths[1]);
            var scan = window.ScanFolderQueueAsync(folder, paths[1]);
            Equal(1, QueueRows(window).Count, "Directory enumeration blocked and replaced the queue synchronously.");
            PumpQueueScan(scan);
            True(QueueRows(window).Select(item => item.Path).SequenceEqual(new[] { paths[2], paths[1], paths[0] }), "Background enumeration lost natural filename ordering.");
            Equal(1, resets, "Directory fill should publish a single collection reset instead of one event per file.");
            Equal(paths[1], window.Playback.Path!, "Directory fill changed the video selected for immediate playback.");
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
            SeedPlaying(window, older);
            var oldScan = window.ScanFolderQueueAsync(folder, older);
            Invoke(window, "SetQueue", (object)new[] { newer });
            SeedPlaying(window, newer);
            var newScan = window.ScanFolderQueueAsync(folder, newer);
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
            SeedPlaying(window, path);
            var scan = window.ScanFolderQueueAsync(folder, path);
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
                SeedPlaying(window, path);
                var scan = window.ScanFolderQueueAsync(folder, path);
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

    private static void AssertTransportControlsFit(MainWindow window, Grid root, Size viewport) =>
        AssertControlsFit(VisibleTransportControls(window), root, viewport);

    private static FrameworkElement[] VisibleTransportControls(MainWindow window)
    {
        // IsVisible is always false on detached elements. A hidden tools group
        // can still own children whose last arranged width is nonzero.
        static bool ParticipatesInLayout(FrameworkElement element)
        {
            for (FrameworkElement? current = element; current != null; current = current.Parent as FrameworkElement)
                if (current.Visibility != Visibility.Visible) return false;
            return element.ActualWidth > 0 && element.ActualHeight > 0;
        }
        return Descendants<FrameworkElement>(Element(window, "PlaybackControls"))
            .Where(item => item is Button or ComboBox or Slider || item.Name == "FullscreenDragHandle")
            .Where(ParticipatesInLayout).ToArray();
    }

    private static void AssertControlsFit(FrameworkElement[] controls, FrameworkElement root, Size viewport)
    {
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
