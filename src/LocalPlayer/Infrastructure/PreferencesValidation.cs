using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalPlayer.Infrastructure;

internal static class PreferencesValidation
{
    // Healthy files only pay for one ordinary deserialization. On type errors
    // recurse into the failing subtree so e.g. a malformed bookmark position
    // cannot discard that bookmark's subtitles or unrelated settings.
    internal static PlayerPreferences Read(JsonObject raw, JsonSerializerOptions options, out bool damaged)
    {
        try
        {
            var value = raw.Deserialize<PlayerPreferences>(options) ?? new();
            damaged = value.Bookmarks?.Values.Any(bookmark => bookmark is null) == true
                || value.RecentFiles?.Any(entry => entry is null) == true;
            return Normalize(value);
        }
        catch (JsonException)
        {
            damaged = true;
            var repaired = (JsonObject)raw.DeepClone();
            if (!Salvage(repaired, typeof(PlayerPreferences), options))
                throw;
            return Normalize(repaired.Deserialize<PlayerPreferences>(options) ?? new());
        }
    }

    private static bool Salvage(JsonNode? node, Type type, JsonSerializerOptions options)
    {
        if (node is null) return !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;
        try { node.Deserialize(type, options); return true; }
        catch (JsonException) { }

        if (node is JsonArray array)
        {
            Type? element = type.IsArray ? type.GetElementType()
                : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GenericTypeArguments[0] : null;
            if (element is null) return false;
            for (int i = array.Count - 1; i >= 0; i--)
                if (!Salvage(array[i], element, options)) array.RemoveAt(i);
            return true;
        }
        if (node is not JsonObject obj) return false;
        Type? dictionaryValue = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>)
            ? type.GenericTypeArguments[1] : null;
        // Only application settings classes are object-shaped. An object in
        // place of a string/date/number is itself the bad value.
        if (dictionaryValue is null && (!type.IsClass || type.Assembly != typeof(PlayerPreferences).Assembly))
            return false;
        foreach (var pair in obj.ToArray())
        {
            Type? member = dictionaryValue ?? type.GetProperty(pair.Key, BindingFlags.Public | BindingFlags.Instance)?.PropertyType;
            if (member is not null && !Salvage(pair.Value, member, options)) obj.Remove(pair.Key);
        }
        return true;
    }

    internal static PlayerPreferences Normalize(PlayerPreferences value)
    {
        static double Number(double number, double fallback, double minimum, double maximum) =>
            double.IsFinite(number) ? Math.Clamp(number, minimum, maximum) : fallback;
        value.Volume = Number(value.Volume, 75, 0, 100);
        value.SubtitleStyle = (value.SubtitleStyle ?? new()).Normalize();
        value.SecondarySubtitleStyle = value.SecondarySubtitleStyle?.Normalize();
        value.FullscreenOverlayPlacement = (value.FullscreenOverlayPlacement ?? new()).Normalize();
        value.VideoSettings = (value.VideoSettings ?? new()).Normalize();
        value.SubtitleDiscovery = value.SubtitleDiscovery.Normalize();
        Dictionary<string, PlaybackBookmark> bookmarks = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (value.Bookmarks ?? []).Where(entry => !string.IsNullOrWhiteSpace(entry.Key)
            && !entry.Key.Any(char.IsControl) && entry.Value is not null).OrderByDescending(entry => entry.Value.LastPlayedUtc))
        {
            if (bookmarks.ContainsKey(entry.Key)) continue;
            var bookmark = entry.Value;
            bookmark.Position = Number(bookmark.Position, 0, 0, 315360000);
            bookmark.SubtitleDelay = Number(bookmark.SubtitleDelay, 0, -600, 600);
            bookmark.SecondarySubtitleDelay = Number(bookmark.SecondarySubtitleDelay, 0, -600, 600);
            if (bookmark.EmbeddedSubtitleId is <= 0) bookmark.EmbeddedSubtitleId = null;
            if (string.IsNullOrWhiteSpace(bookmark.SubtitlePath)) bookmark.SubtitlePath = null;
            if (bookmark.SecondaryEmbeddedSubtitleId is <= 0) bookmark.SecondaryEmbeddedSubtitleId = null;
            if (string.IsNullOrWhiteSpace(bookmark.SecondarySubtitlePath)) bookmark.SecondarySubtitlePath = null;
            bookmarks[entry.Key] = bookmark;
            if (bookmarks.Count == 300) break;
        }
        value.Bookmarks = bookmarks;
        value.NormalizeQueuePreferences();
        value.Speed = Number(value.Speed, 1, .01, 100);
        value.AudioDelay = Number(value.AudioDelay, 0, -600, 600);
        if (!Enum.IsDefined(value.PlaybackOrder)) value.PlaybackOrder = PlaybackOrder.Sequential;
        // A present action with an empty value explicitly disables its default
        // binding. Legacy null values have the same meaning in CurrentShortcut.
        value.Shortcuts = (value.Shortcuts ?? []).Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value ?? "", StringComparer.Ordinal);
        value.AudioDevice = string.IsNullOrWhiteSpace(value.AudioDevice) ? "auto" : value.AudioDevice;
        value.AudioChannels = string.IsNullOrWhiteSpace(value.AudioChannels) ? "auto" : value.AudioChannels;
        value.Window ??= new();
        value.Window.Left = value.Window.Left is { } left && double.IsFinite(left) ? left : null;
        value.Window.Top = value.Window.Top is { } top && double.IsFinite(top) ? top : null;
        value.Window.Width = value.Window.Width is { } width && double.IsFinite(width) && width > 0 ? width : null;
        value.Window.Height = value.Window.Height is { } height && double.IsFinite(height) && height > 0 ? height : null;
        return value;
    }
}
