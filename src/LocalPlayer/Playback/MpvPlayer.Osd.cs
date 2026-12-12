namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    // mpv draws on the actual video surface. A normal WPF element would sit
    // behind the native child window, especially with D3D11 hardware output.
    public void ShowMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var line = string.Concat(text.Where(c => !char.IsControl(c)));
        if (line.Length > 72) line = line[..32] + "…" + line[^36..];
        RunCommand("show-text", line, "1350", "1");
    }
}
