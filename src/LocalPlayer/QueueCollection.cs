using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace LocalPlayer;

/// <summary>Publishes one reset per batch and only updates the two affected playing flags.</summary>
public sealed class QueueCollection : ObservableCollection<QueueEntry>
{
    private Dictionary<string, int>? _byPath;
    private string[]? _paths;
    private QueueEntry? _playing;

    // Workers retain their original order snapshot even if the live queue is reordered.
    internal IReadOnlyList<string> Paths => _paths ??= this.Select(row => row.Path).ToArray();

    internal int IndexOfPath(string? path)
    {
        if (path is null) return -1;
        if (_byPath is null)
        {
            var index = new Dictionary<string, int>(Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Count; i++) index.Add(this[i].Path, i);
            _byPath = index;
        }
        return _byPath.GetValueOrDefault(path, -1);
    }

    public QueueEntry? FindPath(string? path)
    {
        int index = IndexOfPath(path);
        return index < 0 ? null : this[index];
    }

    public void MarkPlaying(string? path)
    {
        var current = FindPath(path);
        if (ReferenceEquals(_playing, current)) return;
        if (_playing is not null) _playing.IsPlaying = false;
        _playing = current;
        if (_playing is not null) _playing.IsPlaying = true;
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        _paths = null;
        _byPath = null;
        base.OnCollectionChanged(e);
    }

    internal void ReplaceAll(IReadOnlyList<QueueEntry> entries)
    {
        CheckReentrancy();
        Items.Clear();
        AddRange(entries);
    }

    internal void AddRange(IReadOnlyList<QueueEntry> entries)
    {
        CheckReentrancy();
        foreach (var entry in entries) Items.Add(entry);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    internal static List<QueueEntry> PrepareScannedRows(IReadOnlyList<string> paths, string? expectedPath, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<QueueEntry>(paths.Count);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (seen.Add(path)) rows.Add(new QueueEntry(path, true));
        }
        if (expectedPath is not null && !seen.Contains(expectedPath))
            rows.Insert(0, new QueueEntry(expectedPath, true));
        return rows;
    }
}

public sealed class QueueEntry(string path, bool? isAvailable = null) : INotifyPropertyChanged
{
    private bool _isPlaying;
    private bool _isAvailable = isAvailable ?? File.Exists(path);
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public bool IsAvailable => _isAvailable;
    public bool RefreshAvailability()
    {
        var available = File.Exists(Path);
        UpdateAvailability(available);
        return available;
    }
    internal bool HasBeenRechecked { get; private set; }
    internal void UpdateAvailability(bool available)
    {
        HasBeenRechecked = true;
        if (_isAvailable == available) return;
        _isAvailable = available;
        OnPropertyChanged(nameof(IsAvailable));
    }
    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (_isPlaying == value) return; _isPlaying = value; OnPropertyChanged(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public override string ToString() => Path;
}
