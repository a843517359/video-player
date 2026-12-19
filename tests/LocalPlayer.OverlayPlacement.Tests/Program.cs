using System.Text.Json;
using LocalPlayer.Infrastructure;
using static LocalPlayer.Infrastructure.FullscreenOverlayGeometry;

List<(string Name, Action Run)> tests =
[
    ("Default placement is horizontally centered", () =>
    {
        Near(760, ResolveLeft(1920, 400, new()));
    }),
    ("Coordinates are ignored until the user has moved the controls", () =>
    {
        Near(760, ResolveLeft(1920, 400, new() { X = 0, Y = 0 }));
    }),
    ("Custom placements can use both edges of the dock without extra padding", () =>
    {
        Near(0, ResolveLeft(1920, 400, Custom(0)));
        Near(1520, ResolveLeft(1920, 400, Custom(1)));
    }),
    ("Dragging past the left edge clamps at zero", () =>
    {
        var placement = FromLeft(1920, 400, -500);
        True(placement.HasCustomPosition);
        Near(0, placement.X);
        Near(0, ResolveLeft(1920, 400, placement));
    }),
    ("Dragging past the right edge clamps at the end of the dock", () =>
    {
        var placement = FromLeft(1920, 400, 5000);
        Near(1, placement.X);
        Near(1520, ResolveLeft(1920, 400, placement));
    }),
    ("Fractional dragged offsets round trip through preferences", () =>
    {
        var placement = FromLeft(1366, 500, 341.25);
        var restored = JsonSerializer.Deserialize<FullscreenOverlayPlacement>(JsonSerializer.Serialize(placement));
        Near(341.25, ResolveLeft(1366, 500, restored));
    }),
    ("Legacy floating bar height is preserved on read and ignored in dock layout", () =>
    {
        var legacy = JsonSerializer.Deserialize<FullscreenOverlayPlacement>(
            """{"HasCustomPosition":true,"X":0.17,"Y":0.32}""")!.Normalize();
        Near(.32, legacy.Y);
        foreach (double y in new[] { -10d, 0, .32, 1, 20, double.NaN, double.PositiveInfinity })
        {
            double left = ResolveLeft(1440, 460, legacy with { Y = y });
            Near(166.6, left);
            var saved = FromLeft(1440, 460, left);
            Near(.17, saved.X);
            Near(1, saved.Y);
        }
    }),
    ("Viewport resizing preserves the proportion of available travel", () =>
    {
        var placement = Custom(.25);
        Near(200, ResolveLeft(1000, 200, placement));
        Near(0, ResolveLeft(200, 200, placement));
        Near(450, ResolveLeft(2000, 200, placement));
    }),
    ("DIP viewports on different DPI monitors retain the same saved position", () =>
    {
        var placement = Custom(.8);
        foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
        {
            double width = 2560 / scale;
            double left = ResolveLeft(width, 480, placement);
            Near((width - 480) * .8, left);
            Near(.8, FromLeft(width, 480, left).X);
        }
    }),
    ("Even a small amount of horizontal travel can be used", () =>
    {
        Near(0, ResolveLeft(24, 20, Custom(0)));
        Near(2, ResolveLeft(24, 20, new()));
        Near(4, ResolveLeft(24, 20, Custom(1)));
    }),
    ("An oversized panel starts at the viewport's left edge", () =>
    {
        Near(0, ResolveLeft(200, 500, Custom(1)));
        Near(0, ResolveLeft(200, 500, new()));
    }),
    ("A zero or negative viewport produces a finite nonnegative origin", () =>
    {
        Near(0, ResolveLeft(0, 500, Custom(1)));
        Near(0, ResolveLeft(-200, 500, new()));
    }),
    ("Negative panel measurements are treated as unmeasured zero sizes", () =>
    {
        Near(400, ResolveLeft(800, -400, new()));
    }),
    ("Preference normalization replaces all nonfinite coordinates with defaults", () =>
    {
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var raw = Custom(invalid, invalid);
            Near(760, ResolveLeft(1920, 400, raw));
            var placement = raw.Normalize();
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
        Near(0, ResolveLeft(1920, 400, Custom(-.2, 2.5)));
        Near(1520, ResolveLeft(1920, 400, Custom(1.25, -.5)));
    }),
    ("Invalid dragged offsets fall back to the center without poisoning preferences", () =>
    {
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var placement = FromLeft(1920, 400, invalid);
            Near(.5, placement.X); Near(1, placement.Y);
            Near(760, ResolveLeft(1920, 400, placement));
            JsonSerializer.Serialize(placement);
        }
    }),
    ("A dock with no travel returns stable default coordinates", () =>
    {
        foreach (double panelWidth in new[] { 20d, 100 })
        {
            var placement = FromLeft(20, panelWidth, 300);
            Near(.5, placement.X); Near(1, placement.Y);
            Near(0, ResolveLeft(20, panelWidth, placement));
        }
    }),
    ("Nonfinite dimensions cannot produce nonfinite output or preferences", () =>
    {
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Near(0, ResolveLeft(invalid, 400, Custom(.3)));
            Near(400, ResolveLeft(800, invalid, new()));
            var placement = FromLeft(invalid, 400, invalid);
            True(double.IsFinite(placement.X) && double.IsFinite(placement.Y));
            JsonSerializer.Serialize(placement);
        }
    }),
    ("A missing deserialized placement falls back to the default location", () =>
    {
        Near(760, ResolveLeft(1920, 400, null));
    }),
    ("Boundary geometry stays visible across small, portrait, and very large viewports", () =>
    {
        foreach (double viewport in new[] { 0d, 1, 12, 24, 100, 768, 3840, double.MaxValue })
        foreach (double panel in new[] { 0d, 1, 40, 500, 8000, double.MaxValue })
        foreach (double ratio in new[] { 0d, .25, .5, .75, 1 })
        {
            double left = ResolveLeft(viewport, panel, Custom(ratio));
            True(double.IsFinite(left));
            True(left >= 0 && left <= Math.Max(0, viewport - panel));
            Near(viewport > panel ? ratio : .5, FromLeft(viewport, panel, left).X);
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

static FullscreenOverlayPlacement Custom(double x, double y = 1) => new() { HasCustomPosition = true, X = x, Y = y };
static void Near(double expected, double actual)
{
    if (!double.IsFinite(actual) || Math.Abs(expected - actual) > 0.000001)
        throw new Exception($"Expected {expected}, got {actual}.");
}
static void True(bool condition) { if (!condition) throw new Exception("Condition was false."); }
