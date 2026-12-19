using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalPlayer.Infrastructure;
using LocalPlayer.Subtitles;

internal static class PreferencesConcurrencyChecks
{
    internal static int Run(string parent)
    {
        int passed = 0;
        void Check(string name, Action<string> action)
        {
            string directory = Path.Combine(parent, "merge-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string? old = Environment.GetEnvironmentVariable("LOCALPLAYER_DATA_DIR");
            Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", directory);
            try { action(directory); passed++; Console.WriteLine("PASS " + name); }
            finally { Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", old); }
        }

        Check("one broken field is isolated per record and the exact original is backed up", directory =>
        {
            string path = Path.Combine(directory, "preferences.json");
            string raw = """
                {"Volume":32,"QueuePaths":["A.mkv",false,"B.mkv"],
                 "Bookmarks":{"A.mkv":{"Position":123},"B.mkv":{"Position":"bad","SubtitleDelay":0.4},"C.mkv":false},
                 "RecentFiles":[{"Path":"A.mkv","Position":"bad","Duration":600},"broken"],
                 "Shortcuts":{"first":"F1","bad":{"x":4}},
                 "SubtitleStyle":{"FontSize":61,"Bold":"no"},
                 "SubtitleDiscovery":{"LanguagePriority":["ja",false,"en"]},
                 "FutureOption":{"Future":true}}
                """;
            File.WriteAllText(path, raw);
            var store = new PreferencesStore();
            Require(store.Save(), "Repair failed.");
            var value = new PreferencesStore().Value;
            Require(value.Volume == 32 && value.QueuePaths.SequenceEqual(["A.mkv", "B.mkv"])
                && value.Bookmarks.Count == 2 && value.Bookmarks["A.mkv"].Position == 123
                && value.Bookmarks["B.mkv"].Position == 0 && value.Bookmarks["B.mkv"].SubtitleDelay == .4
                && value.RecentFiles.Single().Duration == 600 && value.Shortcuts["first"] == "F1"
                && value.SubtitleStyle.FontSize == 61 && !value.SubtitleStyle.Bold
                && value.SubtitleDiscovery.LanguagePriority.SequenceEqual(["ja", "en"]), "A damaged member destroyed good settings.");
            Require(JsonNode.Parse(File.ReadAllText(path))?["FutureOption"]?["Future"]?.GetValue<bool>() == true,
                "Repair dropped a future field.");
            Require(File.ReadAllText(Directory.EnumerateFiles(directory, "preferences.invalid-*.json").Single()) == raw,
                "Original damaged JSON was not preserved.");
            Require(store.Save() && Directory.EnumerateFiles(directory, "preferences.invalid-*.json").Count() == 1,
                "A valid document was backed up again.");
        });
        Check("unparseable JSON is kept when rebuilding preferences", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "preferences.json"), "{incomplete");
            var store = new PreferencesStore();
            store.Value.Volume = 54;
            Require(store.Save() && new PreferencesStore().Value.Volume == 54, "Malformed JSON blocked recovery.");
            Require(File.ReadAllText(Directory.EnumerateFiles(directory, "preferences.invalid-*.json").Single()) == "{incomplete",
                "Unparseable file was overwritten without a backup.");
        });
        foreach (bool clearAll in new[] { true, false })
            Check("history reset survives stale progress and permits an explicit reopen, clearAll=" + clearAll, _ =>
            {
                var seed = new PreferencesStore();
                foreach (string path in new[] { "A.mkv", "B.mkv" })
                {
                    seed.Value.Bookmarks[path] = new() { Position = 120, SubtitleDelay = .4, SessionStartedUtc = DateTime.UtcNow.AddSeconds(-1) };
                    seed.Value.RecentFiles.Add(new(path, 120, 600, DateTime.UtcNow));
                }
                Require(seed.Save(), "Seed failed.");
                var clear = new PreferencesStore(); var stale = new PreferencesStore();
                clear.Value.ClearHistory(clearAll ? null : "a.MKV");
                Require(clear.Save(), "Clear failed.");
                foreach (double progress in new[] { 125d, 140d })
                {
                    stale.Value.Bookmarks["A.mkv"].Position = progress;
                    stale.Value.Bookmarks["A.mkv"].SubtitleDelay = .5;
                    stale.Value.RecentFiles.RemoveAll(entry => entry.Path == "A.mkv");
                    stale.Value.RecentFiles.Add(new("A.mkv", progress, 600, DateTime.UtcNow));
                    Require(stale.Save(), "Stale save failed.");
                    var merged = new PreferencesStore().Value;
                    Require(merged.Bookmarks["A.mkv"].Position == 0 && merged.Bookmarks["A.mkv"].SubtitleDelay == .5
                        && merged.Bookmarks["B.mkv"].Position == (clearAll ? 0 : 120)
                        && merged.RecentFiles.Count == (clearAll ? 0 : 1)
                        && !merged.RecentFiles.Any(entry => entry.Path == "A.mkv"), "Progress was resurrected or unrelated data was cleared.");
                }
                var restarted = new PreferencesStore();
                restarted.Value.Bookmarks["A.mkv"].SessionStartedUtc = DateTime.UtcNow.AddSeconds(1);
                restarted.Value.Bookmarks["A.mkv"].Position = 33;
                restarted.Value.RecentFiles.Add(new("A.mkv", 33, 600, DateTime.UtcNow));
                Require(restarted.Save(), "New session failed to save.");
                stale.Value.Bookmarks["A.mkv"].Position = 151;
                Require(stale.Save(), "Last stale update failed.");
                var final = new PreferencesStore().Value;
                Require(final.Bookmarks["A.mkv"].Position == 33 && final.RecentFiles.Single(entry => entry.Path == "A.mkv").Position == 33,
                    "A stale session overwrote the deliberately reopened film.");
            });
        Check("background saves detach mutable state, coalesce and flush the final snapshot", _ =>
        {
            var store = new PreferencesStore();
            store.Value.QueuePaths = Enumerable.Range(1, 10000).Select(i => $"Film{i}.mkv").ToList();
            store.Value.Bookmarks["Film1.mkv"] = new() { Position = 12 };
            store.Value.Window.Left = 123;
            var snapshot = store.SaveInBackground();
            store.Value.Bookmarks["Film1.mkv"].Position = 77;
            store.Value.Window.Left = 456;
            store.Value.QueuePaths.Clear();
            Require(snapshot.GetAwaiter().GetResult(), "Initial background save failed.");
            var first = new PreferencesStore().Value;
            Require(first.Bookmarks["Film1.mkv"].Position == 12 && first.Window.Left == 123 && first.QueuePaths.Count == 10000,
                "Worker read mutable live settings.");
            var work = new List<Task<bool>>();
            for (int i = 1; i <= 50; i++)
            {
                store.Value.Bookmarks["Film1.mkv"].Position = 80 + i;
                work.Add(store.SaveInBackground());
            }
            store.Value.Bookmarks["Film1.mkv"].Position = 160;
            Require(store.Save() && Task.WhenAll(work).GetAwaiter().GetResult().All(result => result), "Snapshot or flush failed.");
            var last = new PreferencesStore().Value;
            Require(last.Bookmarks["Film1.mkv"].Position == 160 && last.Window.Left == 456 && last.QueuePaths.Count == 0,
                "An earlier snapshot replaced the explicit final save.");
        });
        Check("ordered navigation is bounded across offline rows and obeys loop and auto-next modes", _ =>
        {
            string[] queue = ["A", "B", "C", "D"];
            var navigator = new QueueNavigator();
            var plan = navigator.Plan(queue, 0, 1, PlaybackOrder.Sequential, true, true);
            Require(plan.First(target => queue[target.Index] != "B").Index == 2, "An offline row blocked the next available item.");
            Require(navigator.Plan(queue, 3, 1, PlaybackOrder.Sequential, true, true).Count == 0, "Unexpected wrap.");
            Require(navigator.Plan(queue, 0, -1, PlaybackOrder.RepeatQueue, false, true).Select(t => t.Index).SequenceEqual([3, 2, 1]),
                "Reverse wrap must visit each other row once.");
            Require(navigator.Plan(queue, 1, 1, PlaybackOrder.RepeatOne, true, true).Single().Index == 1,
                "Automatic repeat-one changed files.");
            Require(navigator.Plan(queue, 1, 1, PlaybackOrder.Sequential, true, false).Count == 0, "Auto-next was disabled.");
        });
        Check("shuffle exhausts each round and back/forward follow actual history", _ =>
        {
            string[] queue = ["A", "B", "C", "D", "E", "F"];
            var navigator = new QueueNavigator();
            navigator.Reset("A");
            List<int> visited = [0];
            QueueTarget Next(int index, int direction) => navigator.Plan(queue, index, direction, PlaybackOrder.Shuffle, false, true)[0];
            for (int i = 1; i < queue.Length; i++)
            {
                QueueTarget target = Next(visited[^1], 1);
                Require(!target.StartsRound && !visited.Contains(target.Index), "Repeated a file before exhausting the round.");
                visited.Add(target.Index);
                navigator.Loaded(queue[target.Index], target);
            }
            QueueTarget back = Next(visited[^1], -1);
            Require(back.Index == visited[^2], "Previous did not return to real history.");
            navigator.Loaded(queue[back.Index], back);
            QueueTarget forward = Next(back.Index, 1);
            Require(forward.Index == visited[^1], "Forward did not retrace real history.");
            navigator.Loaded(queue[forward.Index], forward);
            QueueTarget nextRound = Next(forward.Index, 1);
            Require(nextRound.StartsRound && nextRound.Index != forward.Index, "New round immediately replayed current file.");
            navigator.Loaded(queue[nextRound.Index], nextRound);
            Require(Next(nextRound.Index, -1).Index == forward.Index, "Cross-round history was lost.");
        });
        Check("null bookmark entries recover independently and startup migration remains safe", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "preferences.json"), """{"Volume":32,"Bookmarks":{"C:\\Bad.mkv":null,"C:\\Good.mkv":{"Position":12,"SubtitleDelay":0.4}}}""");
            var store = new PreferencesStore();
            Require(store.Value.Volume == 32 && store.Value.Bookmarks.Count == 1, "Null entry discarded unrelated preferences.");
            _ = store.Value.Bookmarks.Select(item => new RecentPlaybackEntry(item.Key, item.Value.Position, 0, item.Value.LastPlayedUtc)).ToList();
            Require(store.Save(), "Null entry prevented saving.");
            Require(new PreferencesStore().Value.Bookmarks["c:\\good.mkv"].Position == 12, "Good bookmark was lost.");
        });
        Check("different instances merge scalar and nested style edits", _ =>
        {
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.Volume = 32; a.Value.SubtitleStyle = a.Value.SubtitleStyle with { FontSize = 62 };
            b.Value.AutoNext = false; b.Value.SubtitleStyle = b.Value.SubtitleStyle with { TextColor = "#FFFF33" };
            Require(a.Save() && b.Save(), "Sequential saves failed.");
            var value = new PreferencesStore().Value;
            Require(value.Volume == 32 && !value.AutoNext && value.SubtitleStyle.FontSize == 62
                && value.SubtitleStyle.TextColor == "#FFFF33", "A stale snapshot replaced independent fields.");
            Require(b.Value.Volume == 75, "Saving unexpectedly changed this instance's live playback settings.");
        });
        Check("explicitly unbound shortcuts survive saving restart and unrelated concurrent edits", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.Shortcuts["toggle-pause"] = "";
            seed.Value.Shortcuts["open"] = "Alt+O"; Require(seed.Save(), "Shortcut save failed.");
            var remote = new PreferencesStore(); var local = new PreferencesStore();
            Require(local.Value.Shortcuts.TryGetValue("toggle-pause", out var binding) && binding == "",
                "Restart restored the default for an explicitly unbound action.");
            remote.Value.Shortcuts["next"] = "F8"; local.Value.Volume = 32;
            Require(remote.Save() && local.Save(), "Concurrent shortcut save failed.");
            var value = new PreferencesStore().Value;
            Require(value.Shortcuts.TryGetValue("toggle-pause", out binding) && binding == ""
                && value.Shortcuts["open"] == "Alt+O" && value.Shortcuts["next"] == "F8" && value.Volume == 32,
                "An empty binding or independent edit was discarded.");
            var reset = new PreferencesStore(); reset.Value.Shortcuts.Remove("toggle-pause"); Require(reset.Save(), "Binding reset failed.");
            Require(!new PreferencesStore().Value.Shortcuts.ContainsKey("toggle-pause"), "Reset could not restore the default binding.");
        });
        Check("legacy empty and null shortcut values retain their explicit unbound meaning", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "preferences.json"), """{"Shortcuts":{"toggle-pause":"","stop":null,"open":"Alt+O"," ":"F5"}}""");
            var store = new PreferencesStore(); Require(store.Save(), "Legacy unbound shortcut repair failed.");
            var shortcuts = new PreferencesStore().Value.Shortcuts;
            Require(shortcuts.Count == 3 && shortcuts["toggle-pause"] == "" && shortcuts["stop"] == "" && shortcuts["open"] == "Alt+O",
                "Legacy null or empty value was replaced with a missing/default binding.");
        });
        Check("legal zero disabled and negative screen-position preferences survive normalization", _ =>
        {
            var store = new PreferencesStore(); var value = store.Value;
            value.Volume = 0; value.AutoNext = false; value.ResumePlayback = false; value.RestoreQueueOnStartup = false;
            value.Speed = .01; value.Window.Left = -1920; value.Window.Top = 0; value.Window.Width = 620; value.Window.Height = 405;
            value.Window.Compact = true; value.SubtitleStyle = value.SubtitleStyle with { OutlineSize = 0, VerticalPosition = 0, BackgroundEnabled = false };
            value.Bookmarks["C:\\Film.mkv"] = new() { Position = 0, SubtitleDelay = 0, SubtitlesOff = true };
            Require(store.Save(), "Legal edge values failed to save.");
            value = new PreferencesStore().Value;
            Require(value.Volume == 0 && !value.AutoNext && !value.ResumePlayback && !value.RestoreQueueOnStartup && value.Speed == .01
                && value.Window.Left == -1920 && value.Window.Top == 0 && value.Window.Width == 620 && value.Window.Height == 405
                && value.Window.Compact && value.SubtitleStyle.OutlineSize == 0 && value.SubtitleStyle.VerticalPosition == 0
                && !value.SubtitleStyle.BackgroundEnabled && value.Bookmarks["C:\\Film.mkv"].Position == 0
                && value.Bookmarks["C:\\Film.mkv"].SubtitleDelay == 0 && value.Bookmarks["C:\\Film.mkv"].SubtitlesOff,
                "A legal disabled/zero value or secondary-monitor/compact geometry was reset.");
        });
        Check("independent playback and window fields merge and conflicting scalar uses the last save", _ =>
        {
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.VideoSettings = a.Value.VideoSettings with { DecoderMode = "no" };
            b.Value.VideoSettings = b.Value.VideoSettings with { QualityPreset = "quality" };
            a.Value.Window.Left = 200; b.Value.Window.Top = 100;
            a.Value.AudioDelay = .5; b.Value.Speed = 1.5;
            a.Value.Volume = 20; b.Value.Volume = 30;
            Require(a.Save() && b.Save(), "Playback/window saves failed.");
            var value = new PreferencesStore().Value;
            Require(value.VideoSettings.DecoderMode == "no" && value.VideoSettings.QualityPreset == "quality"
                && value.Window.Left == 200 && value.Window.Top == 100 && value.AudioDelay == .5 && value.Speed == 1.5
                && value.Volume == 30, "Independent nested fields or same-field conflict were merged incorrectly.");
        });
        Check("enhancement selection and reset survive stale quality and background saves", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "preferences.json"),
                """{"VideoSettings":{"DecoderMode":"d3d11va","QualityPreset":"balanced"}}""");
            var editor = new PreferencesStore();
            var other = new PreferencesStore();
            editor.Value.VideoSettings = editor.Value.VideoSettings with { EnhancementMode = "amd" };
            Require(editor.Save(), "Enabling enhancement failed.");
            other.Value.VideoSettings = other.Value.VideoSettings with { QualityPreset = "quality" };
            Require(other.SaveInBackground().GetAwaiter().GetResult(), "Background quality change failed.");
            var stale = new PreferencesStore();
            Require(stale.Value.VideoSettings is { DecoderMode: "d3d11va", QualityPreset: "quality", EnhancementMode: "amd" },
                "Stale window overwrote the enhancement mode.");
            editor.Value.VideoSettings = editor.Value.VideoSettings with { EnhancementMode = "off" };
            Require(editor.Save(), "Disabling enhancement failed.");
            stale.Value.VideoSettings = stale.Value.VideoSettings with { DecoderMode = "auto" };
            Require(stale.Save(), "Updating decoder after enhancement reset failed.");
            Require(new PreferencesStore().Value.VideoSettings is { DecoderMode: "auto", QualityPreset: "quality", EnhancementMode: "off" },
                "A stale save restored a disabled enhancement or lost an unrelated setting.");
        });
        Check("independent bookmarks, histories, shortcuts and queue additions survive stale instances", _ =>
        {
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.Bookmarks["C:\\A.mkv"] = new() { Position = 10 };
            b.Value.Bookmarks["C:\\B.mkv"] = new() { Position = 20 };
            a.Value.RecentFiles.Add(new("C:\\A.mkv", 10, 100, DateTime.UtcNow));
            b.Value.RecentFiles.Add(new("C:\\B.mkv", 20, 100, DateTime.UtcNow));
            a.Value.QueuePaths.Add("C:\\A.mkv"); b.Value.QueuePaths.Add("C:\\B.mkv");
            a.Value.Shortcuts["action-a"] = "F7"; b.Value.Shortcuts["action-b"] = "F8";
            Require(a.Save() && b.Save(), "Collection saves failed.");
            var value = new PreferencesStore().Value;
            Require(value.Bookmarks.Count == 2 && value.RecentFiles.Count == 2 && value.QueuePaths.Count == 2
                && value.Shortcuts.Count == 2, "Independent collection entries were discarded.");
        });
        Check("independent fields of one bookmark and history entry merge", _ =>
        {
            var seed = new PreferencesStore();
            seed.Value.Bookmarks["C:\\Film.mkv"] = new() { Position = 1, SubtitleDelay = .1 };
            seed.Value.RecentFiles.Add(new("C:\\Film.mkv", 1, 100, DateTime.UtcNow)); Require(seed.Save(), "Seed failed.");
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.Bookmarks["C:\\Film.mkv"].Position = 123;
            b.Value.Bookmarks["c:\\film.mkv"].SubtitleDelay = .7;
            a.Value.RecentFiles[0] = a.Value.RecentFiles[0] with { Position = 123 };
            b.Value.RecentFiles[0] = b.Value.RecentFiles[0] with { Duration = 200 };
            Require(a.Save() && b.Save(), "Field merge failed.");
            var value = new PreferencesStore().Value;
            Require(value.Bookmarks["C:\\Film.mkv"].Position == 123 && value.Bookmarks["C:\\Film.mkv"].SubtitleDelay == .7,
                "Bookmark field edit was lost.");
            Require(value.RecentFiles[0].Position == 123 && value.RecentFiles[0].Duration == 200, "History field edit was lost.");
        });
        Check("stale entries cannot resurrect another instance's history or bookmark deletion", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.Bookmarks["C:\\Old.mkv"] = new() { Position = 1 };
            seed.Value.RecentFiles.Add(new("C:\\Old.mkv", 1, 100, DateTime.UtcNow)); Require(seed.Save(), "Seed failed.");
            var clear = new PreferencesStore(); var stale = new PreferencesStore();
            clear.Value.Bookmarks.Clear(); clear.Value.RecentFiles.Clear(); Require(clear.Save(), "Clear failed.");
            stale.Value.Bookmarks["C:\\Old.mkv"].Position = 99;
            stale.Value.RecentFiles[0] = stale.Value.RecentFiles[0] with { Position = 99 };
            stale.Value.Volume = 40; Require(stale.Save(), "Stale save failed.");
            stale.Value.Bookmarks["C:\\Old.mkv"].Position = 100;
            stale.Value.RecentFiles[0] = stale.Value.RecentFiles[0] with { Position = 100 };
            Require(stale.Save(), "Repeated stale save failed.");
            var value = new PreferencesStore().Value;
            Require(value.Bookmarks.Count == 0 && value.RecentFiles.Count == 0 && value.Volume == 40, "Deleted data was resurrected.");
        });
        Check("repeated UI snapshots cannot overwrite fields or collections learned only from another instance", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.QueuePaths = ["A"];
            seed.Value.Bookmarks["C:\\Film.mkv"] = new() { Position = 1, SubtitleDelay = .1 };
            Require(seed.Save(), "Seed failed.");
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.Volume = 32; a.Value.QueuePaths.Add("B"); a.Value.Bookmarks["C:\\Film.mkv"].SubtitleDelay = .7;
            Require(a.Save(), "First instance failed.");
            for (int index = 0; index < 3; index++)
            {
                // The second window continues to display/play its own settings.
                b.Value.Volume = 75; b.Value.QueuePaths = ["A"];
                b.Value.Bookmarks["C:\\Film.mkv"].SubtitleDelay = .1;
                b.Value.Bookmarks["C:\\Film.mkv"].Position = 2 + index;
                Require(b.Save(), "Repeated UI snapshot failed.");
            }
            var value = new PreferencesStore().Value;
            Require(value.Volume == 32 && value.QueuePaths.SequenceEqual(new[] { "A", "B" })
                && value.Bookmarks["C:\\Film.mkv"].SubtitleDelay == .7 && value.Bookmarks["C:\\Film.mkv"].Position == 4,
                "An unchanged local runtime snapshot overwrote an independent remote edit.");
        });
        Check("an explicitly removed local entry can be recreated after its removal was committed", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.Bookmarks["C:\\Film.mkv"] = new() { Position = 1 };
            seed.Value.RecentFiles.Add(new("C:\\Film.mkv", 1, 100, DateTime.UtcNow)); Require(seed.Save(), "Seed failed.");
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.Bookmarks.Clear(); a.Value.RecentFiles.Clear(); Require(a.Save(), "Remote removal failed.");
            b.Value.Bookmarks["C:\\Film.mkv"].Position = 2; Require(b.Save(), "Stale update failed.");
            b.Value.Bookmarks.Clear(); b.Value.RecentFiles.Clear(); Require(b.Save(), "Local removal failed.");
            b.Value.Bookmarks["C:\\Film.mkv"] = new() { Position = 30 };
            b.Value.RecentFiles.Add(new("C:\\Film.mkv", 30, 100, DateTime.UtcNow)); Require(b.Save(), "Intentional recreation failed.");
            var value = new PreferencesStore().Value;
            Require(value.Bookmarks["C:\\Film.mkv"].Position == 30 && value.RecentFiles.Single().Position == 30,
                "Committed local removal prevented a later intentional addition.");
        });
        Check("clearing known entries preserves concurrent newly added entries", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.Bookmarks["C:\\Old.mkv"] = new();
            seed.Value.RecentFiles.Add(new("C:\\Old.mkv", 1, 100, DateTime.UtcNow)); Require(seed.Save(), "Seed failed.");
            var add = new PreferencesStore(); var clear = new PreferencesStore();
            add.Value.Bookmarks["C:\\New.mkv"] = new(); add.Value.RecentFiles.Add(new("C:\\New.mkv", 2, 100, DateTime.UtcNow));
            Require(add.Save(), "Add failed."); clear.Value.Bookmarks.Clear(); clear.Value.RecentFiles.Clear(); Require(clear.Save(), "Clear failed.");
            var value = new PreferencesStore().Value;
            Require(value.Bookmarks.Count == 1 && value.Bookmarks.ContainsKey("C:\\New.mkv")
                && value.RecentFiles.Single().Path == "C:\\New.mkv", "Clear deleted an independently added entry.");
        });
        Check("queue reorder preserves concurrent append and remote deletion", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.QueuePaths = ["A", "B", "C"]; Require(seed.Save(), "Seed failed.");
            var edit = new PreferencesStore(); var append = new PreferencesStore();
            edit.Value.QueuePaths = ["C", "A"]; append.Value.QueuePaths.Add("D");
            Require(edit.Save() && append.Save(), "Queue saves failed.");
            Require(string.Join('|', new PreferencesStore().Value.QueuePaths) == "C|A|D", "Queue reorder/deletion/append did not merge.");
        });
        Check("concurrent queue insertions retain prefix middle and suffix anchors", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.QueuePaths = ["A", "B", "C"]; Require(seed.Save(), "Seed failed.");
            var remote = new PreferencesStore(); var local = new PreferencesStore();
            remote.Value.QueuePaths = ["T", "A", "N", "B", "C", "U"];
            local.Value.QueuePaths = ["P", "A", "M", "B", "C", "S"];
            Require(remote.Save() && local.Save(), "Anchored insertion failed.");
            Require(string.Join('|', new PreferencesStore().Value.QueuePaths) == "P|T|A|M|N|B|C|U|S",
                "A prefix, middle insertion or suffix lost its intended position.");
        });
        Check("concurrent queue insertion uses surviving anchors without reviving deleted items", _ =>
        {
            var seed = new PreferencesStore(); seed.Value.QueuePaths = ["A", "B", "C"]; Require(seed.Save(), "Seed failed.");
            var remote = new PreferencesStore(); var local = new PreferencesStore();
            remote.Value.QueuePaths = ["T", "C"]; local.Value.QueuePaths = ["A", "M", "B", "C", "S"];
            Require(remote.Save() && local.Save(), "Deleted-anchor insertion failed.");
            Require(string.Join('|', new PreferencesStore().Value.QueuePaths) == "T|M|C|S", "Deleted anchors were revived or misplaced insertion.");
        });
        Check("large single-instance queues and concurrent appends preserve all items and future fields", directory =>
        {
            string path = Path.Combine(directory, "preferences.json");
            File.WriteAllText(path, """{"FutureOption":{"Enabled":true}}""");
            string[] initial = Enumerable.Range(0, 8000).Select(index => $"C:\\Videos\\Film{index:D5}.mkv").ToArray();
            var store = new PreferencesStore(); store.Value.QueuePaths = initial.ToList();
            var timer = Stopwatch.StartNew(); Require(store.Save(), "Large initial queue save failed.");
            long initialMilliseconds = timer.ElapsedMilliseconds;
            var remote = new PreferencesStore(); var local = new PreferencesStore();
            string[] remoteAdded = Enumerable.Range(0, 128).Select(index => $"C:\\Remote\\Film{index:D5}.mkv").ToArray();
            string[] localAdded = Enumerable.Range(0, 128).Select(index => $"C:\\Local\\Film{index:D5}.mkv").ToArray();
            remote.Value.QueuePaths.AddRange(remoteAdded); local.Value.QueuePaths.AddRange(localAdded);
            timer.Restart(); Require(remote.Save() && local.Save(), "Large concurrent append failed.");
            long appendMilliseconds = timer.ElapsedMilliseconds;
            var value = new PreferencesStore().Value;
            Require(value.QueuePaths.SequenceEqual(initial.Concat(remoteAdded).Concat(localAdded)), "Large queue lost items or reordered existing items.");
            Require(JsonNode.Parse(File.ReadAllText(path))?["FutureOption"]?["Enabled"]?.GetValue<bool>() == true,
                "A fast path dropped a future JSON field.");
            Console.WriteLine($"INFO 8000-item initial Save: {initialMilliseconds} ms; two 128-item append Saves: {appendMilliseconds} ms (local observation, no timing threshold)");
        });
        Check("large independent queues can merge from an empty shared baseline", _ =>
        {
            var remote = new PreferencesStore(); var local = new PreferencesStore();
            remote.Value.QueuePaths = Enumerable.Range(0, 4000).Select(index => $"Remote{index:D5}").ToList();
            local.Value.QueuePaths = Enumerable.Range(0, 4000).Select(index => $"Local{index:D5}").ToList();
            Require(remote.Save() && local.Save(), "Large empty-baseline merge failed.");
            Require(new PreferencesStore().Value.QueuePaths.SequenceEqual(remote.Value.QueuePaths.Concat(local.Value.QueuePaths)),
                "Large empty-baseline merge lost independent additions.");
        });
        Check("directory additions and language/encoding edits merge separately", _ =>
        {
            var a = new PreferencesStore(); var b = new PreferencesStore();
            a.Value.SubtitleDiscovery = a.Value.SubtitleDiscovery with { AdditionalDirectories = ["CaptionsA"], TextEncoding = "gb18030" };
            b.Value.SubtitleDiscovery = b.Value.SubtitleDiscovery with { AdditionalDirectories = ["CaptionsB"], LanguagePriority = ["en", "zh-Hans"] };
            Require(a.Save() && b.Save(), "Discovery saves failed.");
            var value = new PreferencesStore().Value.SubtitleDiscovery;
            Require(value.AdditionalDirectories.Length == 2 && value.TextEncoding == "gb18030" && value.LanguagePriority[0] == "en",
                "Discovery preferences lost independent edits.");
            var restored = new PreferencesStore().Value.SubtitleDiscovery;
            Require(restored.TextEncoding == "gb18030" && restored.LanguagePriority.SequenceEqual(value.LanguagePriority), "Discovery restore failed.");
        });
        Check("legacy language preference and explicit discovery settings migrate", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "preferences.json"), """{"PreferredLanguage":"en-US","Volume":43}""");
            var store = new PreferencesStore(); Require(store.Value.SubtitleDiscovery.LanguagePriority[0] == "en", "Legacy priority was lost.");
            store.Value.SubtitleDiscovery = new() { SearchSubsDirectory = true, TextEncoding = "big5", LanguagePriority = ["zh-Hant", "en"] };
            Require(store.Save(), "Migration save failed.");
            var restored = new PreferencesStore().Value;
            Require(restored.Volume == 43 && restored.SubtitleDiscovery.TextEncoding == "big5" && restored.SubtitleDiscovery.SearchSubsDirectory,
                "Migrated discovery settings did not persist.");
        });
        Check("unchanged and timestamp-only timer saves avoid disk rewrites", directory =>
        {
            var store = new PreferencesStore(); store.Value.Bookmarks["C:\\Film.mkv"] = new() { Position = 10 };
            store.Value.RecentFiles.Add(new("C:\\Film.mkv", 10, 100, DateTime.UtcNow)); Require(store.Save(), "Seed failed.");
            string path = Path.Combine(directory, "preferences.json");
            byte[] original = File.ReadAllBytes(path); DateTime marker = DateTime.UtcNow.AddDays(-1); File.SetLastWriteTimeUtc(path, marker);
            Require(store.Save() && File.GetLastWriteTimeUtc(path) == marker, "No-op Save rewrote the file.");
            store.Value.Bookmarks["C:\\Film.mkv"].LastPlayedUtc = DateTime.UtcNow.AddSeconds(1);
            store.Value.RecentFiles[0] = store.Value.RecentFiles[0] with { LastPlayedUtc = DateTime.UtcNow.AddSeconds(1) };
            Require(store.Save() && File.ReadAllBytes(path).SequenceEqual(original) && File.GetLastWriteTimeUtc(path) == marker,
                "Timestamp-only timer update caused immediate disk churn.");
            store.Value.Volume = 31; Require(store.Save(), "A meaningful change was coalesced incorrectly.");
            Require(new PreferencesStore().Value.Volume == 31 && File.GetLastWriteTimeUtc(path) != marker, "Meaningful edit was not persisted.");
        });
        Check("future root fields survive older-client saves", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "preferences.json"), """{"Volume":42,"FutureOption":{"Enabled":true}}""");
            var store = new PreferencesStore(); store.Value.Volume = 43; Require(store.Save(), "Unknown field save failed.");
            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "preferences.json")))!;
            Require(json["FutureOption"]?["Enabled"]?.GetValue<bool>() == true, "Unknown field was dropped.");
        });
        Check("a locked destination reports failure without truncating JSON and remains retryable", directory =>
        {
            var store = new PreferencesStore(); store.Value.Volume = 31; Require(store.Save(), "Seed failed.");
            string path = Path.Combine(directory, "preferences.json");
            using (FileStream held = new(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                store.Value.Volume = 32;
                Require(!store.Save(), "A destination without delete sharing unexpectedly allowed replacement.");
                Require(JsonNode.Parse(File.ReadAllText(path))?["Volume"]?.GetValue<double>() == 31, "Failed save changed live JSON.");
                Require(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "Failed save leaked a temporary file.");
            }
            Require(store.Save() && new PreferencesStore().Value.Volume == 32, "A failed save advanced its baseline or could not retry.");
        });
        Check("concurrent processes save complete JSON and merge independent entries without temp collisions", ConcurrentProcesses);
        return passed;
    }

    internal static int Worker(string[] args)
    {
        try
        {
            string directory = args[1], id = args[2];
            Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", directory);
            var store = new PreferencesStore();
            File.WriteAllText(Path.Combine(directory, "ready-" + id), "ready");
            var timeout = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(directory, "go")))
            {
                if (timeout.Elapsed > TimeSpan.FromSeconds(15)) return 2;
                Thread.Sleep(10);
            }
            string key = "C:\\Worker" + id + ".mkv";
            for (int iteration = 1; iteration <= 16; iteration++)
            {
                store.Value.Bookmarks[key] = new() { Position = iteration };
                store.Value.RecentFiles.RemoveAll(item => item.Path == key);
                store.Value.RecentFiles.Add(new(key, iteration, 100, DateTime.UtcNow));
                if (!store.Value.QueuePaths.Contains(key)) store.Value.QueuePaths.Add(key);
                store.Value.Shortcuts["worker-" + id] = "F" + iteration;
                if (!store.Save()) { Console.Error.WriteLine("Save returned false at " + iteration); return 3; }
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 4; }
    }

    private static void ConcurrentProcesses(string directory)
    {
        Require(new PreferencesStore().Save(), "Concurrent seed failed.");
        List<Process> children = [];
        using CancellationTokenSource stop = new();
        int completeReads = 0;
        Task reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using FileStream stream = new(Path.Combine(directory, "preferences.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using JsonDocument json = JsonDocument.Parse(stream);
                    Interlocked.Increment(ref completeReads);
                }
                catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33) { }
                Thread.Sleep(2);
            }
        });
        try
        {
            for (int index = 0; index < 8; index++)
            {
                ProcessStartInfo info = new(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
                    info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                foreach (string argument in new[] { "--merge-worker", directory, index.ToString() }) info.ArgumentList.Add(argument);
                children.Add(Process.Start(info)!);
            }
            Wait(() => Enumerable.Range(0, 8).All(index => File.Exists(Path.Combine(directory, "ready-" + index))), "Workers did not become ready.");
            File.WriteAllText(Path.Combine(directory, "go"), "go");
            Wait(() => children.All(child => child.HasExited), "Concurrent workers did not finish.");
            foreach (Process child in children)
                Require(child.ExitCode == 0, "Worker failed: " + child.StandardError.ReadToEnd());
            var value = new PreferencesStore().Value;
            Require(value.Bookmarks.Count == 8 && value.RecentFiles.Count == 8 && value.QueuePaths.Count == 8 && value.Shortcuts.Count == 8,
                "Concurrent collection additions were lost.");
            Require(value.Bookmarks.Values.All(bookmark => bookmark.Position == 16), "A worker's latest position was replaced.");
            Require(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "Unique temporary files were leaked.");
            Require(Volatile.Read(ref completeReads) > 0, "Concurrent reader did not observe JSON during the test.");
        }
        finally
        {
            stop.Cancel();
            try { reader.GetAwaiter().GetResult(); }
            finally
            {
                foreach (Process child in children)
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    child.WaitForExit(); child.Dispose();
                }
            }
        }
    }

    private static void Wait(Func<bool> ready, string message)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(20)) throw new Exception(message);
            Thread.Sleep(10);
        }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
