namespace LocalPlayer.Infrastructure;

/// <summary>Position within the overlay's available travel, independent of screen DPI or resolution.</summary>
public sealed record FullscreenOverlayPlacement
{
    public bool HasCustomPosition { get; init; }
    public double X { get; init; } = .5;
    public double Y { get; init; } = 1;

    /// <summary>Produces finite values safe to persist in preferences.</summary>
    public FullscreenOverlayPlacement Normalize() => this with
    {
        X = NormalizeCoordinate(X, .5),
        Y = NormalizeCoordinate(Y, 1),
    };

    private static double NormalizeCoordinate(double coordinate, double fallback) =>
        double.IsFinite(coordinate) ? Math.Clamp(coordinate, 0, 1) : fallback;
}

public readonly record struct OverlayPoint(double X, double Y);

/// <summary>Pure DIP geometry; the caller supplies viewport and measured overlay sizes in the same units.</summary>
public static class FullscreenOverlayGeometry
{
    private const double Margin = 12;

    public static OverlayPoint Resolve(double viewportWidth, double viewportHeight,
        double overlayWidth, double overlayHeight, FullscreenOverlayPlacement placement)
    {
        FullscreenOverlayPlacement normalized = (placement ?? new FullscreenOverlayPlacement()).Normalize();
        AxisRange horizontal = GetRange(viewportWidth, overlayWidth);
        AxisRange vertical = GetRange(viewportHeight, overlayHeight);
        double x = normalized.HasCustomPosition ? normalized.X : .5;
        double y = normalized.HasCustomPosition ? normalized.Y : 1;
        return new(horizontal.Resolve(x), vertical.Resolve(y));
    }

    public static FullscreenOverlayPlacement FromOffset(double viewportWidth, double viewportHeight,
        double overlayWidth, double overlayHeight, double left, double top)
    {
        AxisRange horizontal = GetRange(viewportWidth, overlayWidth);
        AxisRange vertical = GetRange(viewportHeight, overlayHeight);
        return new FullscreenOverlayPlacement
        {
            HasCustomPosition = true,
            X = horizontal.NormalizeOffset(left, .5),
            Y = vertical.NormalizeOffset(top, 1),
        }.Normalize();
    }

    private static AxisRange GetRange(double viewport, double overlay)
    {
        double freeSpace = Math.Max(0, Dimension(viewport) - Dimension(overlay));
        // Keep the normal 12-DIP inset whenever possible. If the screen is too
        // small, shrink the inset symmetrically; an oversized overlay starts at
        // zero so its leading/top drag handle remains on screen as far as possible.
        double inset = Math.Min(Margin, freeSpace / 2);
        return new(inset, freeSpace - inset);
    }

    private static double Dimension(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;

    private readonly record struct AxisRange(double Start, double End)
    {
        public double Resolve(double coordinate) => Start + (End - Start) * coordinate;

        public double NormalizeOffset(double offset, double fallback)
        {
            double travel = End - Start;
            if (!double.IsFinite(offset) || travel <= 0)
                return fallback;
            return Math.Clamp((offset - Start) / travel, 0, 1);
        }
    }
}
