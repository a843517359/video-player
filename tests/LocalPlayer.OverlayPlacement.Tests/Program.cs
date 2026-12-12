using System.Text.Json;
using LocalPlayer.Infrastructure;

List<(string Name, Action Run)> tests =
[
    ("Default placement is horizontally centered twelve DIPs above the bottom", () =>
    {
        Point(760, 988, Resolve(1920, 1080, 400, 80, new()));
    }),
    ("Coordinates are ignored until the user has moved the overlay", () =>
    {
        Point(760, 988, Resolve(1920, 1080, 400, 80, new() { X = 0, Y = 0 }));
    }),
    ("Custom corner positions keep all four edges within the inset", () =>
    {
        Point(12, 12, Resolve(1920, 1080, 400, 80, Custom(0, 0)));
        Point(1508, 12, Resolve(1920, 1080, 400, 80, Custom(1, 0)));
        Point(12, 988, Resolve(1920, 1080, 400, 80, Custom(0, 1)));
        Point(1508, 988, Resolve(1920, 1080, 400, 80, Custom(1, 1)));
    }),
    ("Dragging past the left and top edges clamps to the near corner", () =>
    {
        var placement = Offset(1920, 1080, 400, 80, -500, -800);
        True(placement.HasCustomPosition);
        Near(0, placement.X); Near(0, placement.Y);
        Point(12, 12, Resolve(1920, 1080, 400, 80, placement));
    }),
    ("Dragging past the right and bottom edges clamps to the far corner", () =>
    {
        var placement = Offset(1920, 1080, 400, 80, 5000, 6000);
        Near(1, placement.X); Near(1, placement.Y);
        Point(1508, 988, Resolve(1920, 1080, 400, 80, placement));
    }),
    ("Valid dragged offsets round trip without losing the user's position", () =>
    {
        var placement = Offset(1366, 768, 500, 90, 341.25, 237.75);
        Point(341.25, 237.75, Resolve(1366, 768, 500, 90, placement));
    }),
    ("Normalized positions round trip through measured offsets", () =>
    {
        var original = Custom(.17, .83);
        var point = Resolve(1440, 900, 460, 88, original);
        var restored = Offset(1440, 900, 460, 88, point.X, point.Y);
        Near(original.X, restored.X); Near(original.Y, restored.Y);
    }),
    ("Viewport resizing preserves the proportion of available travel", () =>
    {
        var placement = Custom(.25, .75);
        Point(206, 549, Resolve(1000, 800, 200, 60, placement));
        Point(456, 1149, Resolve(2000, 1600, 200, 60, placement));
    }),
    ("DIP viewports on different DPI monitors retain the same saved position", () =>
    {
        var placement = Custom(.8, .3);
        foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
        {
            double width = 2560 / scale, height = 1440 / scale;
            var point = Resolve(width, height, 480, 84, placement);
            var roundTrip = Offset(width, height, 480, 84, point.X, point.Y);
            Near(.8, roundTrip.X); Near(.3, roundTrip.Y);
        }
    }),
    ("A viewport with insufficient inset space centers the overlay", () =>
    {
        Point(2, 2, Resolve(24, 24, 20, 20, Custom(0, 1)));
        Point(6, 4, Resolve(32, 28, 20, 20, new()));
    }),
    ("An oversized overlay keeps its leading drag handle on screen", () =>
    {
        Point(0, 0, Resolve(200, 40, 500, 80, Custom(1, 1)));
        Point(0, 508, Resolve(200, 600, 500, 80, new()));
    }),
    ("A zero or negative viewport produces a finite nonnegative origin", () =>
    {
        Point(0, 0, Resolve(0, 0, 500, 80, Custom(1, 1)));
        Point(0, 0, Resolve(-200, -100, 500, 80, new()));
    }),
    ("Negative overlay measurements are treated as unmeasured zero sizes", () =>
    {
        Point(400, 588, Resolve(800, 600, -400, -80, new()));
    }),
    ("Preference normalization replaces all nonfinite coordinates with defaults", () =>
    {
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var placement = Custom(invalid, invalid).Normalize();
            Near(.5, placement.X); Near(1, placement.Y);
            True(placement.HasCustomPosition);
            string json = JsonSerializer.Serialize(placement);
            var restored = JsonSerializer.Deserialize<FullscreenOverlayPlacement>(json)!;
            Near(.5, restored.X); Near(1, restored.Y);
        }
    }),
    ("Finite preference coordinates outside the viewport clamp into range", () =>
    {
        var placement = Custom(-.2, 2.5).Normalize();
        Near(0, placement.X); Near(1, placement.Y);
        Point(12, 988, Resolve(1920, 1080, 400, 80, Custom(-.2, 2.5)));
    }),
    ("Invalid dragged coordinates fall back independently without poisoning preferences", () =>
    {
        var xInvalid = Offset(1920, 1080, 400, 80, double.NaN, 12);
        Near(.5, xInvalid.X); Near(0, xInvalid.Y);
        var yInvalid = Offset(1920, 1080, 400, 80, 12, double.PositiveInfinity);
        Near(0, yInvalid.X); Near(1, yInvalid.Y);
        True(yInvalid.HasCustomPosition);
        JsonSerializer.Serialize(yInvalid);
    }),
    ("A dimension with no travel returns stable default coordinates", () =>
    {
        var placement = Offset(20, 20, 100, 80, 300, -200);
        Near(.5, placement.X); Near(1, placement.Y);
        Point(0, 0, Resolve(20, 20, 100, 80, placement));
    }),
    ("Nonfinite dimensions cannot produce nonfinite output or preferences", () =>
    {
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Point(0, 0, Resolve(invalid, invalid, 400, 80, Custom(.3, .7)));
            Point(400, 588, Resolve(800, 600, invalid, invalid, new()));
            var placement = Offset(invalid, invalid, 400, 80, invalid, invalid);
            True(double.IsFinite(placement.X) && double.IsFinite(placement.Y));
            JsonSerializer.Serialize(placement);
        }
    }),
    ("A missing deserialized placement falls back to the default location", () =>
    {
        Point(760, 988, Resolve(1920, 1080, 400, 80, null!));
    }),
    ("Boundary geometry stays visible across small, portrait, and very large viewports", () =>
    {
        foreach (double viewport in new[] { 0d, 1, 12, 24, 100, 768, 3840, double.MaxValue })
        foreach (double overlay in new[] { 0d, 1, 40, 500, 8000, double.MaxValue })
        foreach (double ratio in new[] { 0d, .25, .5, .75, 1 })
        {
            var point = Resolve(viewport, viewport, overlay, overlay, Custom(ratio, ratio));
            True(double.IsFinite(point.X) && double.IsFinite(point.Y));
            True(point.X >= 0 && point.Y >= 0);
            True(point.X <= Math.Max(0, viewport - overlay));
            True(point.Y <= Math.Max(0, viewport - overlay));
        }
    }),
];

int failed = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {name}: {error.Message}"); }
}
Console.WriteLine($"{tests.Count - failed}/{tests.Count} overlay placement tests passed.");
return failed == 0 ? 0 : 1;

static FullscreenOverlayPlacement Custom(double x, double y) => new() { HasCustomPosition = true, X = x, Y = y };
static OverlayPoint Resolve(double width, double height, double overlayWidth, double overlayHeight, FullscreenOverlayPlacement placement) =>
    FullscreenOverlayGeometry.Resolve(width, height, overlayWidth, overlayHeight, placement);
static FullscreenOverlayPlacement Offset(double width, double height, double overlayWidth, double overlayHeight, double left, double top) =>
    FullscreenOverlayGeometry.FromOffset(width, height, overlayWidth, overlayHeight, left, top);
static void Point(double x, double y, OverlayPoint point) { Near(x, point.X); Near(y, point.Y); }
static void Near(double expected, double actual)
{
    if (!double.IsFinite(actual) || Math.Abs(expected - actual) > 0.000001)
        throw new Exception($"Expected {expected}, got {actual}.");
}
static void True(bool condition) { if (!condition) throw new Exception("Condition was false."); }
