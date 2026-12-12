using System.IO;
using System.Text;

namespace LocalPlayer.Infrastructure;

/// <summary>Local M3U/M3U8 lists. Entries are paths, never commands or network URLs.</summary>
public static class QueueFile
{
    public static IReadOnlyList<string> Read(string listPath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(listPath))!;
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(listPath, Encoding.UTF8))
        {
            var value = line.Trim().Trim('\uFEFF');
            if (value.Length == 0 || value.StartsWith('#')) continue;
            try
            {
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !uri.IsFile) continue;
                var path = Path.GetFullPath(value, folder);
                if (MediaFiles.IsVideo(path) && seen.Add(path)) result.Add(path);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
            if (result.Count >= 10000) break;
        }
        return result;
    }

    public static void Write(string listPath, IEnumerable<string> paths)
    {
        var entries = paths.Where(path => !string.IsNullOrWhiteSpace(path) && !path.Contains('\n') && !path.Contains('\r'))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Take(10000);
        File.WriteAllLines(listPath, new[] { "#EXTM3U" }.Concat(entries), new UTF8Encoding(true));
    }
}
