using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LocalPlayer.Playback;

namespace LocalPlayer.Views;

public partial class VideoSettingsWindow : Window
{
    private readonly List<RadioButton> decoderChoices = [];
    private readonly List<RadioButton> qualityChoices = [];
    private readonly string groupSuffix = Guid.NewGuid().ToString("N");
    private bool updating;
    private bool ready;

    public event Action<VideoPlaybackSettings>? PreviewChanged;
    public VideoPlaybackSettings Settings { get; private set; }

    public VideoSettingsWindow(VideoPlaybackSettings initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        Settings = initial.Normalize();
        InitializeComponent();
        foreach (VideoPlaybackOption option in VideoPlaybackOptions.Decoders)
        {
            RadioButton choice = CreateChoice(option, "VideoDecoderMode", "解码方式");
            decoderChoices.Add(choice);
            DecoderModesPanel.Children.Add(choice);
        }
        foreach (VideoPlaybackOption option in VideoPlaybackOptions.QualityPresets)
        {
            RadioButton choice = CreateChoice(option, "VideoQualityPreset", "画质预设");
            qualityChoices.Add(choice);
            QualityModesPanel.Children.Add(choice);
        }
        Populate();
        ready = true;
    }

    /// <summary>Reports observed decoder state separately from the selected mode.</summary>
    public void SetPlaybackStatus(string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => SetPlaybackStatus(status));
            return;
        }
        PlaybackStatusText.Text = string.IsNullOrWhiteSpace(status) ? "未打开视频" : status;
    }

    private RadioButton CreateChoice(VideoPlaybackOption option, string group, string label)
    {
        RadioButton choice = new()
        {
            GroupName = $"{group}_{groupSuffix}",
            Tag = option.Id,
            Content = option,
            Style = (Style)FindResource("PlaybackModeCard"),
            ContentTemplate = (DataTemplate)FindResource("PlaybackModeContent"),
        };
        AutomationProperties.SetName(choice, $"{label}：{option.Name}");
        choice.Checked += Choice_Checked;
        return choice;
    }

    private void Populate()
    {
        updating = true;
        try
        {
            foreach (RadioButton choice in decoderChoices)
                choice.IsChecked = string.Equals((string)choice.Tag, Settings.DecoderMode, StringComparison.OrdinalIgnoreCase);
            foreach (RadioButton choice in qualityChoices)
                choice.IsChecked = string.Equals((string)choice.Tag, Settings.QualityPreset, StringComparison.OrdinalIgnoreCase);
        }
        finally { updating = false; }
        UpdateSummary();
    }

    private void Choice_Checked(object sender, RoutedEventArgs e)
    {
        if (!ready || updating) return;
        var next = (Settings with
        {
            DecoderMode = decoderChoices.FirstOrDefault(choice => choice.IsChecked == true)?.Tag as string ?? Settings.DecoderMode,
            QualityPreset = qualityChoices.FirstOrDefault(choice => choice.IsChecked == true)?.Tag as string ?? Settings.QualityPreset,
        }).Normalize();
        if (next == Settings) return;
        Settings = next;
        UpdateSummary();
        PreviewChanged?.Invoke(Settings);
    }

    private void UpdateSummary()
    {
        string decoder = VideoPlaybackOptions.Decoders.First(option => option.Id == Settings.DecoderMode).Name;
        string quality = VideoPlaybackOptions.QualityPresets.First(option => option.Id == Settings.QualityPreset).Name;
        SelectionSummary.Text = $"你的选择：{decoder} · {quality}";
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
