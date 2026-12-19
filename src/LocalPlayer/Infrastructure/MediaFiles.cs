using System.IO;
using System.Runtime.InteropServices;

namespace LocalPlayer.Infrastructure;

public static class MediaFiles
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".ts", ".mts", ".m2ts", ".mpg", ".mpeg", ".rm", ".rmvb", ".vob", ".ogv", ".3gp", ".asf", ".mxf" };
    public static bool IsVideo(string path) => Extensions.Contains(Path.GetExtension(path));
    public static string VideoFilter { get; } = "视频文件|" + string.Join(";", Extensions.Select(ext => "*" + ext)) + "|所有文件|*.*";
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".srt", ".ass", ".ssa", ".vtt", ".idx", ".sub", ".sup" };
    public static bool IsSubtitle(string path) => SubtitleExtensions.Contains(Path.GetExtension(path));
    public static string SubtitleFilter { get; } = "字幕文件|" + string.Join(";", SubtitleExtensions.Select(ext => "*" + ext)) + "|所有文件|*.*";

    // Keep the selected order, naturally sort each folder and do not add
    // duplicate paths when a video and its parent are dropped together.
    public static IReadOnlyList<string> ExpandSelection(IEnumerable<string> paths, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var videos = new List<string>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(path))
            {
                foreach (var video in InFolder(path, token))
                    if (seen.Add(video)) videos.Add(video);
            }
            else if (IsVideo(path) && File.Exists(path) && seen.Add(path)) videos.Add(path);
        }
        return videos;
    }

    public static IReadOnlyList<string> InFolder(string folder, CancellationToken cancellationToken = default)
    {
        try
        {
            var videos = new List<string>();
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsVideo(path)) videos.Add(path);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return videos.OrderBy(path => Path.GetFileName(path), NaturalComparer.Instance).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private sealed class NaturalComparer : IComparer<string>
    {
        internal static readonly NaturalComparer Instance = new();
        public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "");
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string x, string y);
    }
}
