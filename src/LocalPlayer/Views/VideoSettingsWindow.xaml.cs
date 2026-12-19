using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LocalPlayer.Playback;

namespace LocalPlayer.Views;

public partial class VideoSettingsWindow : Window
{
    private readonly string groupSuffix = Guid.NewGuid().ToString("N");
    private bool updating;

    public event Action<VideoPlaybackSettings>? PreviewChanged;
    public VideoPlaybackSettings Settings { get; private set; }

    public VideoSettingsWindow(VideoPlaybackSettings initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        Settings = initial.Normalize();
        InitializeComponent();
        AddChoices(EnhancementModesPanel, VideoPlaybackOptions.EnhancementModes, "画面增强",
            id => Settings with { EnhancementMode = id });
        AddChoices(QualityModesPanel, VideoPlaybackOptions.QualityPresets, "画质预设",
            id => Settings with { QualityPreset = id });
        AddChoices(DecoderModesPanel, VideoPlaybackOptions.Decoders, "解码方式",
            id => Settings with { DecoderMode = id });
        Populate();
        if (Settings.EnhancementMode == "off") SetEnhancementStatus("画面增强已关闭");
    }

    // A requested option may be inactive for the current device, file or window size.
    public void SetEnhancementStatus(string status) =>
        SetStatus(EnhancementStatusText, string.IsNullOrWhiteSpace(status) ? "等待确认画面增强状态" : status);

    public void SetPlaybackStatus(string status) =>
        SetStatus(PlaybackStatusText, string.IsNullOrWhiteSpace(status) ? "未打开视频" : status);

    private void SetStatus(TextBlock target, string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => SetStatus(target, text));
            return;
        }
        if (target.Text != text) target.Text = text;
    }

    private void AddChoices(Panel panel, IReadOnlyList<VideoPlaybackOption> options, string label,
        Func<string, VideoPlaybackSettings> select)
    {
        foreach (var option in options)
        {
            RadioButton choice = new()
            {
                GroupName = $"{panel.Name}_{groupSuffix}",
                Tag = option.Id,
                Content = option,
                Style = (Style)FindResource("PlaybackModeCard"),
                ContentTemplate = (DataTemplate)FindResource("PlaybackModeContent"),
            };
            AutomationProperties.SetName(choice, $"{label}：{option.Name}");
            AutomationProperties.SetHelpText(choice, option.Description);
            choice.Checked += (_, _) =>
            {
                if (!updating) Preview(select(option.Id));
            };
            panel.Children.Add(choice);
        }
    }

    private void Populate()
    {
        static void Select(Panel panel, string id)
        {
            foreach (RadioButton choice in panel.Children)
                choice.IsChecked = (string)choice.Tag == id;
        }

        updating = true;
        try
        {
            Select(EnhancementModesPanel, Settings.EnhancementMode);
            Select(QualityModesPanel, Settings.QualityPreset);
            Select(DecoderModesPanel, Settings.DecoderMode);
        }
        finally { updating = false; }
        UpdateSummary();
    }

    private void Preview(VideoPlaybackSettings next)
    {
        if (next == Settings) return;
        Settings = next;
        UpdateSummary();
        PreviewChanged?.Invoke(Settings);
    }

    private void UpdateSummary()
    {
        string enhancement = VideoPlaybackOptions.EnhancementModes.First(option => option.Id == Settings.EnhancementMode).Name;
        string decoder = VideoPlaybackOptions.Decoders.First(option => option.Id == Settings.DecoderMode).Name;
        string quality = VideoPlaybackOptions.QualityPresets.First(option => option.Id == Settings.QualityPreset).Name;
        SelectionSummary.Text = $"已选　{enhancement} · {quality} · {decoder}";
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        Settings = new VideoPlaybackSettings().Normalize();
        Populate();
        PreviewChanged?.Invoke(Settings);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
