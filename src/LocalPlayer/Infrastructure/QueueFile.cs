using System.IO;
using System.Text;

namespace LocalPlayer.Infrastructure;

/// <summary>Local M3U/M3U8 lists. Entries are paths, never commands or network URLs.</summary>
public static class QueueFile
{
    public static IReadOnlyList<string> Read(string listPath, CancellationToken token = default)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(listPath))!;
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(listPath, Encoding.UTF8))
        {
            token.ThrowIfCancellationRequested();
            var value = line.Trim().Trim('\uFEFF');
            if (value.Length == 0 || value.StartsWith('#')) continue;
            try
            {
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !uri.IsFile) continue;
                var path = Path.GetFullPath(value, folder);
                if (MediaFiles.IsVideo(path) && seen.Add(path)) result.Add(path);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return result;
    }

    public static int Write(string listPath, IEnumerable<string> paths)
    {
        // Publish complete playlists only. A disk failure or interrupted write
        // should leave the previous playlist intact.
        var destination = Path.GetFullPath(listPath);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".playlist.{Guid.NewGuid():N}.tmp");
        try
        {
            var count = WriteEntries(temporary, paths);
            File.Move(temporary, destination, overwrite: true);
            return count;
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static int WriteEntries(string listPath, IEnumerable<string> paths)
    {
        // Only the automatic startup snapshot is bounded. Explicit playlists
        // must round-trip all rows, including offline and removable drives.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var output = new StreamWriter(listPath, append: false, new UTF8Encoding(true));
        output.WriteLine("#EXTM3U");
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\n') || path.Contains('\r')) continue;
            var full = Path.GetFullPath(path);
            if (seen.Add(full)) output.WriteLine(full);
        }
        return seen.Count;
    }
}
