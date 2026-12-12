using System.Windows;
using System.Windows.Input;
using LocalPlayer.Playback;

namespace LocalPlayer.Views;

public partial class PerformanceWindow : Window
{
    private bool _firstSample = true;

    public PerformanceWindow()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    internal void RenderSample(PlaybackPerformance? playback, ProcessLoad load, string quality)
    {
        string Percentage(double? value) => value is { } n ? $"{n:F1}%" : _firstSample ? "采样中" : "不可用";
        static string Fps(double? value) => value is > 0 ? $"{value:F2} fps" : "—";
        static string Count(long? value) => value is >= 0 ? $"{value:N0}" : "—";
        Cpu.Text = Percentage(load.Cpu);
        Gpu.Text = Percentage(load.Gpu);
        _firstSample = false;
        Decoder.Text = playback is null ? "等待播放" :
            (playback.Decoder is "no" or "" ? "软件解码" : playback.Decoder.ToUpperInvariant()) + "  ·  " + quality;
        SourceFps.Text = Fps(playback?.SourceFps);
        EstimatedFps.Text = Fps(playback?.EstimatedFps);
        RenderDrops.Text = Count(playback?.RenderDrops);
        DecoderDrops.Text = Count(playback?.DecoderDrops);
    }

    internal void SetSuggestion(string? label)
    {
        LowerQuality.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        LowerQuality.Content = $"切换到{label}画质";
        Notice.Text = label is not null ? "检测到持续丢帧，降低一档画质可能改善流畅度。" :
            SmartHints.IsChecked == true ? "连续丢帧时会给出提示。仅在你确认后调整画质。" : "画质建议已关闭，仍会显示实时数据。";
    }
}
