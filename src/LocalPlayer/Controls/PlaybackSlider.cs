using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace LocalPlayer.Controls;

/// <summary>Horizontal transport slider. A press anywhere can turn into a drag.</summary>
public sealed class PlaybackSlider : Slider
{
    public bool IsAdjusting { get; private set; }
    public event EventHandler? AdjustmentCompleted;

    // WPF's Track.ValueFromPoint uses the previously arranged thumb position.
    // Absolute coordinates also work for successive clicks before the next layout.
    internal double ValueAt(double x)
    {
        if (GetTemplateChild("PART_Track") is not Track { Thumb: { } thumb } track) return Value;
        var travel = track.ActualWidth - thumb.ActualWidth;
        if (travel <= 0 || !double.IsFinite(x)) return Value;
        var start = track.TranslatePoint(new Point(), this).X + thumb.ActualWidth / 2;
        var fraction = Math.Clamp((x - start) / travel, 0, 1);
        if (IsDirectionReversed) fraction = 1 - fraction;
        return Minimum + fraction * (Maximum - Minimum);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // Own the press before Slider's move-to-point logic can change Value
        // or mark it handled. Keyboard focus is not required to commit a tap.
        e.Handled = true;
        Focus();
        var captured = CaptureMouse();
        BeginAdjustment(e.GetPosition(this).X);
        if (!captured) CompleteAdjustment();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (!IsAdjusting || !IsMouseCaptured) return;
        if (e.LeftButton == MouseButtonState.Pressed)
            UpdateAdjustment(e.GetPosition(this).X);
        else
            CompleteAdjustment();
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsAdjusting) return;
        e.Handled = true;
        UpdateAdjustment(e.GetPosition(this).X);
        CompleteAdjustment();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        CompleteAdjustment();
    }

    private void BeginAdjustment(double x)
    {
        IsAdjusting = true;
        UpdateAdjustment(x);
    }

    private void UpdateAdjustment(double x) => SetCurrentValue(ValueProperty, ValueAt(x));

    private void CompleteAdjustment()
    {
        if (!IsAdjusting) return;
        IsAdjusting = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (IsEnabled) AdjustmentCompleted?.Invoke(this, EventArgs.Empty);
    }
}
