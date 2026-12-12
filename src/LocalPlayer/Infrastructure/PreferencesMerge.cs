using System.Text.Json.Nodes;

namespace LocalPlayer.Infrastructure;

/// <summary>Three-way merge: only changes from this instance's baseline overwrite current disk values.</summary>
internal static class PreferencesMerge
{
    // A timestamp on the last progress write is insufficient: a window opened
    // *before* a clear may keep generating newer timestamps every 15 seconds.
    // Only an explicit new playback session is allowed to cross that boundary.
    internal static void ApplyHistoryClears(PlayerPreferences result, PlayerPreferences local, PlayerPreferences disk)
    {
        static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;
        result.HistoryClearedUtc = Later(local.HistoryClearedUtc, disk.HistoryClearedUtc);
        if (result.HistoryClearedUtc == default && !local.Bookmarks.Values.Any(b => b.HistoryClearedUtc != default)
            && !disk.Bookmarks.Values.Any(b => b.HistoryClearedUtc != default)) return;

        var paths = result.Bookmarks.Keys.Concat(result.RecentFiles.Select(r => r.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var path in paths)
        {
            var ours = local.Bookmarks.GetValueOrDefault(path);
            var theirs = disk.Bookmarks.GetValueOrDefault(path);
            DateTime perFile = Later(ours?.HistoryClearedUtc ?? default, theirs?.HistoryClearedUtc ?? default);
            DateTime cleared = Later(perFile, result.HistoryClearedUtc);
            if (cleared == default) continue;
            var target = result.Bookmarks.GetValueOrDefault(path);
            if (target is not null) target.HistoryClearedUtc = perFile;
            bool localActive = ours?.SessionStartedUtc > cleared;
            bool diskActive = theirs?.SessionStartedUtc > cleared;
            if (localActive && diskActive) continue;
            var current = localActive ? local : diskActive ? disk : null;
            var source = current?.Bookmarks.GetValueOrDefault(path);
            if (target is not null)
            {
                target.Position = source?.Position ?? 0;
                if (source is not null)
                {
                    target.SessionStartedUtc = source.SessionStartedUtc;
                    target.LastPlayedUtc = source.LastPlayedUtc;
                }
            }
            result.RecentFiles.RemoveAll(r => StringComparer.OrdinalIgnoreCase.Equals(path, r.Path));
            var recent = current?.RecentFiles.FirstOrDefault(r => StringComparer.OrdinalIgnoreCase.Equals(path, r.Path));
            if (recent is not null) result.RecentFiles.Add(recent);
        }
        result.NormalizeQueuePreferences();
    }

    internal static JsonObject Apply(JsonObject baseline, JsonObject local, JsonObject latest) =>
        (JsonObject)Merge(new(true, baseline), new(true, local), new(true, latest), "").Node!;

    internal static bool TimestampOnlyChange(JsonObject baseline, JsonObject local)
    {
        static JsonNode Scrub(JsonNode node)
        {
            JsonNode copy = node.DeepClone();
            void Visit(JsonNode? current)
            {
                if (current is JsonObject obj)
                {
                    obj.Remove("LastPlayedUtc");
                    foreach (var pair in obj.ToArray()) Visit(pair.Value);
                }
                else if (current is JsonArray array)
                    foreach (JsonNode? item in array) Visit(item);
            }
            Visit(copy);
            // Recent-file ordering is derived from LastPlayedUtc, not an editable queue order.
            if (copy is JsonObject root && root["RecentFiles"] is JsonArray recent)
                root["RecentFiles"] = new JsonArray(recent.OrderBy(item => item?["Path"]?.GetValue<string>(),
                    StringComparer.OrdinalIgnoreCase).Select(item => item?.DeepClone()).ToArray());
            return copy;
        }
        return JsonNode.DeepEquals(Scrub(baseline), Scrub(local));
    }

    private readonly record struct Slot(bool Exists, JsonNode? Node)
    {
        internal Slot Copy() => new(Exists, Node?.DeepClone());
    }

    private static Slot Get(JsonObject? obj, string name, StringComparer comparer)
    {
        if (obj is not null)
            foreach (var pair in obj)
                if (comparer.Equals(pair.Key, name)) return new(true, pair.Value);
        return default;
    }

    private static bool Same(Slot first, Slot second) => first.Exists == second.Exists
        && (!first.Exists || JsonNode.DeepEquals(first.Node, second.Node));

    private static Slot Merge(Slot baseline, Slot local, Slot latest, string path)
    {
        if (Same(local, baseline)) return latest.Copy();
        if (Same(local, latest) || Same(latest, baseline)) return local.Copy();
        if (!local.Exists) return default;
        if (path == "RecentFiles" && local.Node is JsonArray localRecent)
            return new(true, MergeRecent(baseline.Node as JsonArray, localRecent, latest.Node as JsonArray));
        if (path is "QueuePaths" or "SubtitleDiscovery.AdditionalDirectories" && local.Node is JsonArray localPaths)
            return new(true, MergePaths(baseline.Node as JsonArray, localPaths, latest.Node as JsonArray));
        if (local.Node is JsonObject localObject && latest.Node is JsonObject latestObject)
            return new(true, MergeObject(baseline.Node as JsonObject, localObject, latestObject, path));
        return local.Copy(); // Conflicting edits to the same scalar/ordered language preference use the latest save.
    }

    private static JsonObject MergeObject(JsonObject? baseline, JsonObject local, JsonObject latest, string path)
    {
        bool keyedCollection = path is "Bookmarks" or "Shortcuts";
        StringComparer comparer = path == "Bookmarks" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var names = latest.Select(pair => pair.Key).Concat(baseline?.Select(pair => pair.Key) ?? [])
            .Concat(local.Select(pair => pair.Key)).Distinct(comparer);
        JsonObject result = new();
        foreach (string name in names)
        {
            Slot before = Get(baseline, name, comparer), ours = Get(local, name, comparer), theirs = Get(latest, name, comparer);
            // Do not revive an entry another instance deleted from a baseline we still hold.
            if (keyedCollection && before.Exists && !theirs.Exists && ours.Exists) continue;
            Slot merged = Merge(before, ours, theirs, path.Length == 0 ? name : path + "." + name);
            if (merged.Exists) result[name] = merged.Node;
        }
        return result;
    }

    private static JsonArray MergeRecent(JsonArray? baseline, JsonArray local, JsonArray? latest)
    {
        static JsonObject ByPath(JsonArray? entries)
        {
            JsonObject result = new();
            foreach (JsonNode? entry in entries ?? [])
                if (entry is JsonObject obj && obj["Path"]?.GetValue<string>() is { Length: > 0 } path)
                {
                    string? oldKey = result.Select(pair => pair.Key).FirstOrDefault(key => key.Equals(path, StringComparison.OrdinalIgnoreCase));
                    if (oldKey is not null) result.Remove(oldKey);
                    result[path] = obj.DeepClone();
                }
            return result;
        }
        JsonObject before = ByPath(baseline), ours = ByPath(local), theirs = ByPath(latest);
        JsonObject merged = new();
        foreach (string path in theirs.Select(pair => pair.Key).Concat(before.Select(pair => pair.Key))
            .Concat(ours.Select(pair => pair.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Slot b = Get(before, path, StringComparer.OrdinalIgnoreCase), l = Get(ours, path, StringComparer.OrdinalIgnoreCase),
                r = Get(theirs, path, StringComparer.OrdinalIgnoreCase);
            if (b.Exists && !r.Exists && l.Exists) continue;
            Slot entry = Merge(b, l, r, "RecentFiles." + path);
            if (entry.Exists) merged[path] = entry.Node;
        }
        return new JsonArray(merged.Select(pair => pair.Value?.DeepClone()).ToArray());
    }

    private static JsonArray MergePaths(JsonArray? baseline, JsonArray local, JsonArray? latest)
    {
        static List<string> Paths(JsonArray? array) => (array ?? []).Select(node => node?.GetValue<string>())
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        List<string> before = Paths(baseline), ours = Paths(local), theirs = Paths(latest);
        var beforeSet = before.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var oursSet = ours.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = before.Where(path => !oursSet.Contains(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> result = theirs.Where(path => !removed.Contains(path)).ToList();
        bool reordered = !before.Where(oursSet.Contains).SequenceEqual(ours.Where(beforeSet.Contains), StringComparer.OrdinalIgnoreCase);
        if (reordered)
        {
            var members = result.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in ours.Where(path => !beforeSet.Contains(path))) members.Add(path);
            result = ours.Where(members.Contains).Concat(result).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        else
        {
            // Stable node references allow additions at either end or between
            // surviving anchors without rescanning/shifting the whole queue.
            LinkedList<string> ordered = new(result);
            Dictionary<string, LinkedListNode<string>> nodes = new(StringComparer.OrdinalIgnoreCase);
            for (var node = ordered.First; node is not null; node = node.Next) nodes.Add(node.Value, node);
            var successors = new LinkedListNode<string>?[ours.Count];
            LinkedListNode<string>? successor = null;
            int firstBase = -1, lastBase = -1;
            for (int index = ours.Count - 1; index >= 0; index--)
            {
                successors[index] = successor;
                if (nodes.TryGetValue(ours[index], out var node)) successor = node;
                if (beforeSet.Contains(ours[index]))
                {
                    firstBase = index;
                    if (lastBase < 0) lastBase = index;
                }
            }
            LinkedListNode<string>? prefixCursor = ordered.First, predecessor = null;
            for (int index = 0; index < ours.Count; index++)
            {
                string path = ours[index];
                bool prefix = before.Count > 0 && (firstBase < 0 || index < firstBase);
                if (nodes.TryGetValue(path, out var node))
                {
                    predecessor = node;
                    if (prefix) prefixCursor = prefixCursor?.Next;
                    continue;
                }
                if (beforeSet.Contains(path)) continue; // Preserve a remote deletion.
                node = prefix ? prefixCursor is not null ? ordered.AddBefore(prefixCursor, path) : ordered.AddLast(path)
                    : index > lastBase ? ordered.AddLast(path)
                    : predecessor is not null ? ordered.AddAfter(predecessor, path)
                    : successors[index] is { } next ? ordered.AddBefore(next, path) : ordered.AddLast(path);
                nodes.Add(path, node);
                predecessor = node;
            }
            result = ordered.ToList();
        }
        return new JsonArray(result.Select(path => (JsonNode?)JsonValue.Create(path)).ToArray());
    }
}
