using System.Windows;
using System.Windows.Threading;
using LocalPlayer.Playback;
using LocalPlayer.Views;

namespace LocalPlayer;

public partial class MainWindow
{
    private readonly QualityAdvisor _advisor = new();
    private readonly DispatcherTimer _performanceTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PerformanceWindow? _performanceWindow;
    private ProcessLoadSampler? _loadSampler;
    private bool _sampling;
    private long? _sampledGeneration;

    private static string QualityLabel(string preset) => preset switch
    {
        "quality" => "高画质", "balanced" => "均衡", "light" => "轻量", _ => "—"
    };

    private string? SuggestedPreset => _preferences.Value.SmartQualityHints && _mediaLoaded && !_ended &&
        _videoSettingsDialog is null && _sampledGeneration == _session?.Generation &&
        _advisor.Suggestion is { } next && (_preferences.Value.VideoSettings.QualityPreset, next)
            is ("quality", "balanced") or ("balanced", "light") ? next : null;

    private void InitializePlaybackEnhancements()
    {
        _player.SessionError += failure =>
        {
            if (!failure.IsAudioOutputFailure) return;
            OnUi(() =>
            {
                if (IsActiveSession(failure.Session) && _player.AudioOutputFailed)
                    ShowOsd("声音输出失败 · 右键选择“切回系统默认声音”");
            });
        };
        _performanceTimer.Tick += async (_, _) => await RefreshPerformanceAsync();
        Loaded += (_, _) => _performanceTimer.Start();
        Closed += (_, _) =>
        {
            _performanceTimer.Stop();
            ReleaseLoadSampler();
        };
    }

    private void ShowPerformance()
    {
        if (_performanceWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var panel = new PerformanceWindow { Owner = this, MaxHeight = Math.Min(580, SystemParameters.WorkArea.Height) };
        _performanceWindow = panel;
        panel.SmartHints.IsChecked = _preferences.Value.SmartQualityHints;
        panel.SetSuggestion(SuggestedPreset is { } initial ? QualityLabel(initial) : null);
        panel.SmartHints.Click += (_, _) =>
        {
            _preferences.Value.SmartQualityHints = panel.SmartHints.IsChecked == true;
            _ = SaveInBackgroundAsync();
            _advisor.Reset();
            panel.SetSuggestion(null);
        };
        panel.LowerQuality.Click += (_, _) =>
        {
            if (SuggestedPreset is { } next) ApplySuggestion(next);
        };
        panel.Closed += (_, _) =>
        {
            _performanceWindow = null;
            ReleaseLoadSampler();
        };
        panel.Show();
        _ = RefreshPerformanceAsync();
    }

    private void ReleaseLoadSampler()
    {
        if (_sampling) return; // Release the worker's PDH handles in its finally block.
        _loadSampler?.Dispose();
        _loadSampler = null;
    }

    private async Task RefreshPerformanceAsync()
    {
        if (_closing || _sampling) return;
        var panel = _performanceWindow;
        var active = _mediaLoaded && !_ended && _session is not null;
        var advise = active && _preferences.Value.SmartQualityHints && _videoSettingsDialog is null &&
            _preferences.Value.VideoSettings.QualityPreset != "light";
        if (!advise) _advisor.Reset();
        if (panel is null && !advise) return;

        _sampling = true;
        try
        {
            var sampler = panel is null ? null : _loadSampler ??= new ProcessLoadSampler();
            var (sample, load) = await Task.Run(() => (active ? _player.ReadPerformance() : null, sampler?.Read() ?? default));
            if (_closing || sample is not null && !IsActiveSession(sample.Session)) return;
            _sampledGeneration = sample?.Session.Generation;
            if (advise && sample is not null && _advisor.Observe(sample) && SuggestedPreset is { } next)
            {
                StatusText.Text = $"检测到持续丢帧 · 右键可切换到{QualityLabel(next)}画质";
                ShowOsd(StatusText.Text);
            }
            if (panel is not null && _performanceWindow == panel)
            {
                panel.RenderSample(sample, load, QualityLabel(sample?.Preset ?? ""));
                panel.SetSuggestion(SuggestedPreset is { } target ? QualityLabel(target) : null);
            }
        }
        catch (Exception ex)
        {
            // Optional diagnostics must never interrupt playback.
            if (!_closing && panel is not null && panel == _performanceWindow)
                panel.Notice.Text = "本次采样不可用，将在下次刷新时重试。";
            Log(ex.ToString(), Infrastructure.LogLevel.Warning);
        }
        finally
        {
            _sampling = false;
            if (_closing || _performanceWindow is null) ReleaseLoadSampler();
        }
    }

    private void ApplySuggestion(string preset)
    {
        if (SuggestedPreset != preset) return;
        var settings = _preferences.Value.VideoSettings with { QualityPreset = preset };
        if (!RunPlayer(() => _player.ApplyVideoSettings(settings))) return;
        _preferences.Value.VideoSettings = settings;
        _advisor.Reset();
        _performanceWindow?.SetSuggestion(null);
        UpdateVideoSettingsDisplay();
        var text = $"已切换至{QualityLabel(preset)}画质";
        StatusText.Text = text;
        _ = SaveInBackgroundAsync();
        ShowOsd(text);
    }
}
