using System.IO;
using LocalPlayer.Infrastructure;

namespace LocalPlayer.Controllers;

internal enum MediaOpenKind { Unavailable, Subtitle, Single, Selection, QueueItem }
internal readonly record struct MediaOpenPlan(MediaOpenKind Kind, string[] Paths);

/// <summary>Only the newest file-system result may be committed on the window thread.</summary>
internal sealed class MediaOpenService
{
    private CancellationTokenSource? _pending;
    public bool IsPending => _pending is not null;

    public void CancelPending()
    {
        var previous = _pending;
        _pending = null;
        previous?.Cancel();
    }

    // Begin and Complete run on the dispatcher. File.Exists on an offline share
    // may outlive cancellation, so the result needs a second check at commit.
    public CancellationTokenSource Begin()
    {
        CancelPending();
        return _pending = new CancellationTokenSource();
    }

    public bool Complete(CancellationTokenSource request)
    {
        if (request != _pending) return false;
        _pending = null;
        return !request.IsCancellationRequested;
    }

    public static MediaOpenPlan Resolve(string[] paths, bool queueItem, bool allowUnknown, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var items = paths.Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (items is [var file] && File.Exists(file))
        {
            if (queueItem) return new(MediaOpenKind.QueueItem, items);
            if (MediaFiles.IsSubtitle(file)) return new(MediaOpenKind.Subtitle, items);
            if (allowUnknown || MediaFiles.IsVideo(file)) return new(MediaOpenKind.Single, items);
            return new(MediaOpenKind.Unavailable, []);
        }
        if (queueItem) return new(MediaOpenKind.Unavailable, []);
        var expanded = MediaFiles.ExpandSelection(items, token).ToArray();
        return new(expanded.Length == 0 ? MediaOpenKind.Unavailable : MediaOpenKind.Selection, expanded);
    }

    public static double StartPosition(PlayerPreferences prefs, string path, bool resume, bool forceResume) =>
        forceResume || resume && prefs.ResumePlayback ? prefs.Bookmarks.GetValueOrDefault(path)?.Position ?? 0 : 0;
}
