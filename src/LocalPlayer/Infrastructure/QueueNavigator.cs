namespace LocalPlayer.Infrastructure;

internal readonly record struct QueueTarget(int Index, int HistoryIndex = -1, bool StartsRound = false);

/// <summary>Navigation only becomes history when the player confirms a load.</summary>
internal sealed class QueueNavigator
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    private readonly List<string> _history = [];
    private readonly HashSet<string> _played = new(Comparer);
    private int _cursor = -1;

    internal void Reset(string? current)
    {
        _history.Clear();
        _cursor = -1;
        _played.Clear();
        if (current is not null) Loaded(current);
    }

    internal void Loaded(string path, QueueTarget? target = null)
    {
        if (target is { StartsRound: true }) _played.Clear();
        _played.Add(path);
        if (target is { HistoryIndex: >= 0 } step && step.HistoryIndex < _history.Count
            && Comparer.Equals(path, _history[step.HistoryIndex]))
        {
            _cursor = step.HistoryIndex;
            return;
        }
        if (_cursor >= 0 && Comparer.Equals(path, _history[_cursor])) return;
        if (_cursor + 1 < _history.Count) _history.RemoveRange(_cursor + 1, _history.Count - _cursor - 1);
        _history.Add(path);
        if (_history.Count > 10000) _history.RemoveAt(0);
        _cursor = _history.Count - 1;
    }

    // Snapshot on the UI thread. Probing the files later must not mutate the
    // order, even when an open request fails or is superseded.
    internal List<QueueTarget> Plan(IReadOnlyList<string> queue, int current, int direction,
        PlaybackOrder order, bool automatic, bool autoNext)
    {
        int count = queue.Count;
        if (count == 0 || automatic && order == PlaybackOrder.Sequential && (!autoNext || current < 0)) return [];
        if (automatic && order == PlaybackOrder.RepeatOne) return current < 0 ? [] : [new(current)];
        if (order == PlaybackOrder.Shuffle) return Shuffle(queue, current, direction);
        List<QueueTarget> targets = [];
        int start = current < 0 && direction < 0 ? count : current;
        for (int step = 1; step <= count; step++)
        {
            int index = start + step * direction;
            if (order == PlaybackOrder.RepeatQueue) index = (index + count) % count;
            if (index < 0 || index >= count || index == current && count > 1) break;
            targets.Add(new(index));
        }
        return targets;
    }

    private List<QueueTarget> Shuffle(IReadOnlyList<string> queue, int current, int direction)
    {
        if (queue.Count == 1 && direction > 0) return [new(0)];
        var indexes = new Dictionary<string, int>(Comparer);
        for (int i = 0; i < queue.Count; i++) indexes[queue[i]] = i;
        var seen = new HashSet<int> { current };
        var targets = new List<QueueTarget>();
        for (int i = _cursor + direction; i >= 0 && i < _history.Count; i += direction)
            if (indexes.TryGetValue(_history[i], out int index) && seen.Add(index))
                targets.Add(new(index, i));
        if (direction < 0) return targets;

        int[] shuffled = Enumerable.Range(0, queue.Count).Where(i => !seen.Contains(i)).ToArray();
        Random.Shared.Shuffle(shuffled);
        foreach (var index in shuffled)
            if (!_played.Contains(queue[index])) targets.Add(new(index));
        // Only start a new round once no unplayed file is available. Each
        // path appears at most once, including when an entire drive is offline.
        foreach (var index in shuffled)
            if (_played.Contains(queue[index])) targets.Add(new(index, StartsRound: true));
        return targets;
    }
}
