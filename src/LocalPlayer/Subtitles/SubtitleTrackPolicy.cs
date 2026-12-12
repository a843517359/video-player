using LocalPlayer.Playback;

namespace LocalPlayer.Subtitles;

internal readonly record struct SubtitleSelection(long Primary, long Secondary, bool PrimaryMissing, bool SecondaryMissing);

internal static class SubtitleTrackPolicy
{
    internal static SubtitleSelection Choose(IReadOnlyList<SubtitleTrack> tracks,
        IReadOnlyList<SubtitleCandidate> candidates, SubtitleDiscoverySettings settings,
        bool primaryOff, string? primaryFile, long? embeddedPrimary, string? secondaryFile, long? embeddedSecondary)
    {
        SubtitleTrack? Remembered(string? file, long? id) => tracks.FirstOrDefault(track =>
            file is not null ? track.IsExternal && file.Equals(track.ExternalPath, StringComparison.OrdinalIgnoreCase)
                : !track.IsExternal && track.Id == id);

        var primary = primaryOff ? null : Remembered(primaryFile, embeddedPrimary);
        var secondary = Remembered(secondaryFile, embeddedSecondary);
        if (primary is not null && primary.Id == secondary?.Id) secondary = null;
        bool missing = !primaryOff && primary is null && (primaryFile is not null || embeddedPrimary.HasValue);
        if (!primaryOff && primary is null)
        {
            var order = settings.Normalize().LanguagePriority;
            var paths = candidates.Select((candidate, index) => (candidate, index))
                .ToDictionary(item => item.candidate.Path, StringComparer.OrdinalIgnoreCase);
            // File candidates are already sorted by language, flags, format and directory.
            // For equal language priority prefer the user's sidecar over the embedded track.
            (int Language, int Source, int Index) Rank(SubtitleTrack track)
            {
                if (track.IsExternal && paths.TryGetValue(track.ExternalPath, out var found))
                    return (found.candidate.Rank / 1000, 0, found.index);
                var language = SubtitleDiscoveryOptions.NormalizeLanguage(track.Language)
                    ?? SubtitleDiscoveryOptions.NormalizeLanguage(track.Title) ?? "und";
                int index = Array.IndexOf(order, language);
                return (index < 0 ? order.Length : index, 1, 0);
            }

            primary = tracks.Where(track => track.Id != secondary?.Id &&
                (!track.IsExternal || paths.ContainsKey(track.ExternalPath))).OrderBy(Rank).FirstOrDefault();
        }
        return new(primary?.Id ?? -1, secondary?.Id ?? -1, missing,
            secondary is null && (secondaryFile is not null || embeddedSecondary.HasValue));
    }
}
