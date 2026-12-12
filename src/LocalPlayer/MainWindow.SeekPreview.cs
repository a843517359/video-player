using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalPlayer.Playback;

namespace LocalPlayer;

public partial class MainWindow
{
    private const int PreviewStepSeconds = 3;
    private readonly Popup _seekPreview = new() { Placement = PlacementMode.Top, AllowsTransparency = true, IsHitTestVisible = false };
    private readonly Image _previewImage = new() { Width = 168, Height = 94, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    private readonly TextBlock _previewTime = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(5, 3, 5, 3) };
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly ThumbnailService _thumbnails = new();
    private CancellationTokenSource? _previewRequest;
    private double _previewPosition;
    private long _previewFrame = -1;

    private bool IsSeekPreviewVisible => _seekPreview.IsOpen;

    private void InitializeSeekPreview()
    {
        var panel = new StackPanel();
        panel.Children.Add(_previewImage);
        panel.Children.Add(_previewTime);
        _seekPreview.Child = new Border
        {
            Background = (Brush)FindResource("PanelBackground"),
            BorderBrush = (Brush)FindResource("BorderColor"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Child = panel,
        };
        _seekPreview.PlacementTarget = SeekSlider;
        _seekPreview.VerticalOffset = -5;
        SeekSlider.PreviewMouseMove += UpdateSeekPreview;
        SeekSlider.MouseLeave += (_, _) => ClearSeekPreview();
        SeekSlider.IsVisibleChanged += (_, _) => { if (!SeekSlider.IsVisible) ClearSeekPreview(); };
        Deactivated += (_, _) => ClearSeekPreview();
        _previewTimer.Tick += async (_, _) => await LoadSeekThumbnailAsync();
    }

    private void UpdateSeekPreview(object sender, MouseEventArgs e)
    {
        if (!IsActive || !_mediaLoaded || _ended || !SeekSlider.IsEnabled ||
            SeekSlider.Template.FindName("PART_Track", SeekSlider) is not Track track || track.ActualWidth <= 0) return;
        _previewPosition = track.ValueFromPoint(e.GetPosition(track));
        if (!double.IsFinite(_previewPosition)) return;
        _previewTime.Text = FormatTime(_previewPosition);
        _seekPreview.HorizontalOffset = Math.Clamp(e.GetPosition(SeekSlider).X - 89, 0, Math.Max(0, SeekSlider.ActualWidth - 178));
        _seekPreview.IsOpen = true;
        var frame = (long)(_previewPosition / PreviewStepSeconds);
        if (_previewFrame == frame) return;
        _previewFrame = frame;
        _previewRequest?.Cancel();
        _previewImage.Source = null;
        _previewImage.Visibility = Visibility.Collapsed;
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private async Task LoadSeekThumbnailAsync()
    {
        _previewTimer.Stop();
        if (!_seekPreview.IsOpen || _currentPath is not { } path) return;
        using var request = new CancellationTokenSource();
        _previewRequest = request;
        try
        {
            var image = await _thumbnails.GetThumbnailAsync(path, _previewFrame * PreviewStepSeconds, request.Token);
            if (image is null || request.IsCancellationRequested || !_seekPreview.IsOpen || !SamePath(path, _currentPath)) return;
            using var stream = new System.IO.MemoryStream(image);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            _previewImage.Source = bitmap;
            _previewImage.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            // Timing remains usable even if a particular format has no preview.
            Log("预览缩略图：" + exception.Message);
        }
        finally { if (ReferenceEquals(_previewRequest, request)) _previewRequest = null; }
    }

    private void ClearSeekPreview()
    {
        _previewTimer.Stop();
        _previewRequest?.Cancel();
        _previewFrame = -1;
        _seekPreview.IsOpen = false;
        _previewImage.Source = null;
        _previewImage.Visibility = Visibility.Collapsed;
    }
}
