namespace LocalPlayer.Infrastructure;

public sealed partial class PlayerPreferences
{
    public bool ResumePlayback { get; set; } = true;
    public double Speed { get; set; } = 1;
    public PlaybackOrder PlaybackOrder { get; set; }
    public Dictionary<string, string> Shortcuts { get; set; } = new();
    public string AudioDevice { get; set; } = "auto";
    public string PreferredAudioLanguage { get; set; } = "";
    public string PreferredAudioTitle { get; set; } = "";
    public bool SmartQualityHints { get; set; } = true;
    public string AudioChannels { get; set; } = "auto";
    public double AudioDelay { get; set; }
    public WindowPreferences Window { get; set; } = new();
}

public enum PlaybackOrder
{
    Sequential, RepeatOne, RepeatQueue, Shuffle
}

public sealed class WindowPreferences
{
    internal WindowPreferences Copy() => (WindowPreferences)MemberwiseClone();

    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public bool Maximized { get; set; }
    public bool SidebarHidden { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool Compact { get; set; }
}
