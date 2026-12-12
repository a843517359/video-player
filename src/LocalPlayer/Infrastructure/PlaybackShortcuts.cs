using System.Windows.Input;

namespace LocalPlayer.Infrastructure;

internal static class PlaybackShortcuts
{
    public static readonly (string Action, string Label, string Default)[] Actions =
    [
        ("open", "打开视频", "Ctrl+O"),
        ("open-folder", "打开文件夹", "Ctrl+Shift+O"),
        ("toggle-pause", "播放 / 暂停", "Space"),
        ("stop", "停止", "Ctrl+Enter"),
        ("close", "关闭视频", "Ctrl+W"),
        ("previous", "上一集", "PageUp"),
        ("next", "下一集", "PageDown"),
        ("seek-back", "快退", "Left"),
        ("seek-forward", "快进", "Right"),
        ("jump", "跳到时间", "Ctrl+G"),
        ("volume-up", "音量＋", "Up"),
        ("volume-down", "音量－", "Down"),
        ("toggle-mute", "静音", "M"),
        ("speed-down", "减慢倍速", "Ctrl+PageUp"),
        ("speed-normal", "恢复原速", "Ctrl+End"),
        ("speed-up", "加快倍速", "Ctrl+PageDown"),
        ("next-subtitle", "切换主字幕", "B"),
        ("add-subtitle", "添加字幕", "L"),
        ("screenshot", "截图", "J"),
        ("toggle-fullscreen", "全屏 / 退出全屏", "F"),
        ("toggle-controls", "隐藏 / 显示全屏控制条", "H"),
        ("queue", "播放队列", "F3"),
        ("info", "媒体信息", "Ctrl+I"),
        ("video-menu", "播放菜单", "F2"),
    ];

    private static readonly Dictionary<Key, string> OtherKeys = new()
    {
        [Key.Space] = "SPACE", [Key.Enter] = "ENTER", [Key.PageUp] = "PGUP",
        [Key.PageDown] = "PGDWN", [Key.Left] = "LEFT", [Key.Right] = "RIGHT",
        [Key.Up] = "UP", [Key.Down] = "DOWN", [Key.Home] = "HOME", [Key.End] = "END",
        [Key.Insert] = "INS", [Key.Delete] = "DEL", [Key.Back] = "BS",
        [Key.OemComma] = ",", [Key.OemPeriod] = ".", [Key.OemMinus] = "-",
        [Key.OemOpenBrackets] = "[", [Key.OemCloseBrackets] = "]",
    };

    public static bool TryGetKeys(string input, out Key key, out ModifierKeys modifiers, out string native)
    {
        key = Key.None;
        modifiers = ModifierKeys.None;
        native = "";
        var parts = input.Trim().Split('+', StringSplitOptions.TrimEntries);
        foreach (var part in parts.SkipLast(1))
        {
            var flag = part.ToUpperInvariant() switch
            {
                "CTRL" => ModifierKeys.Control,
                "ALT" => ModifierKeys.Alt,
                "SHIFT" => ModifierKeys.Shift,
                _ => ModifierKeys.None
            };
            if (flag == ModifierKeys.None || modifiers.HasFlag(flag)) return false;
            modifiers |= flag;
        }
        var token = parts[^1];
        if (token.Length == 1 && char.IsAsciiDigit(token[0])) token = "D" + token;
        if (!Enum.TryParse(token, true, out key)) return false;
        if (key is Key.F11 or Key.Escape || key == Key.Enter && modifiers == ModifierKeys.Alt) return false;
        string? mpvKey;
        if (key is >= Key.A and <= Key.Z) mpvKey = key.ToString().ToLowerInvariant();
        else if (key is >= Key.D0 and <= Key.D9) mpvKey = key.ToString()[1..];
        else if (key is >= Key.F1 and <= Key.F12) mpvKey = key.ToString();
        else mpvKey = OtherKeys.GetValueOrDefault(key);
        if (mpvKey is null) return false;
        native = (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
            (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
            (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + mpvKey;
        return true;
    }

    public static string ToDisplay(Key key, ModifierKeys modifiers)
    {
        var keyName = key is >= Key.D0 and <= Key.D9 ? key.ToString()[1..] : key.ToString();
        return (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
            (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
            (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + keyName;
    }
}
