using System.Text.Json;

namespace LocalPlayer.Playback;

/// <summary>
/// Narrow access to an initialized player. The caller owns the engine gate for
/// each controller operation. Controllers never manage native handles or threads.
/// </summary>
internal interface IPlaybackControls
{
    string? ReadString(string property);
    double ReadNumber(string property, double fallback = 0);
    JsonDocument? ReadJson(string property);
    long ReadPlayingEntryId();
    void SetProperty(string name, string value);
    void CommandCore(params string[] arguments);
}
