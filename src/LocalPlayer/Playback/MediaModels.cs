namespace LocalPlayer.Playback;

public sealed record AudioDeviceInfo(string Name, string Description);
public sealed record AudioTrackInfo(long Id, string Title, string Language, bool IsSelected);
public sealed record MediaChapter(int Index, string Title, double Time);
