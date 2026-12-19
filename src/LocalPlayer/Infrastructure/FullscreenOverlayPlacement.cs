namespace LocalPlayer.Infrastructure;

/// <summary>Horizontal position within the fullscreen dock, independent of DPI and resolution.</summary>
public sealed record FullscreenOverlayPlacement
{
    public bool HasCustomPosition { get; init; }
    public double X { get; init; } = .5;

    // Retain the old floating bar's Y for preferences compatibility. The dock owns its row.
    public double Y { get; init; } = 1;

    internal double HorizontalRatio => HasCustomPosition ? NormalizeCoordinate(X, .5) : .5;

    /// <summary>Produces finite values safe to persist in preferences.</summary>
    public FullscreenOverlayPlacement Normalize() => this with
    {
        X = NormalizeCoordinate(X, .5),
        Y = NormalizeCoordinate(Y, 1),
    };

    private static double NormalizeCoordinate(double coordinate, double fallback) =>
        double.IsFinite(coordinate) ? Math.Clamp(coordinate, 0, 1) : fallback;
}

/// <summary>Horizontal travel in DIPs. The panel width includes its own padding.</summary>
public static class FullscreenOverlayGeometry
{
    public static double ResolveLeft(double viewportWidth, double panelWidth, FullscreenOverlayPlacement? placement) =>
        Travel(viewportWidth, panelWidth) * (placement?.HorizontalRatio ?? .5);

    public static FullscreenOverlayPlacement FromLeft(double viewportWidth, double panelWidth, double left)
    {
        double travel = Travel(viewportWidth, panelWidth);
        return new FullscreenOverlayPlacement
        {
            HasCustomPosition = true,
            X = travel > 0 && double.IsFinite(left) ? Math.Clamp(left, 0, travel) / travel : .5,
        };
    }

    private static double Travel(double viewportWidth, double panelWidth) =>
        Math.Max(0, Width(viewportWidth) - Width(panelWidth));

    private static double Width(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;
}
