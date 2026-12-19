using System.Globalization;
using System.Text.Json;
using LocalPlayer.Playback;

string[] decoderIds = ["auto", "d3d11va", "d3d11va-copy", "no"];
string[] presetIds = ["light", "balanced", "quality"];
string[] enhancementIds = ["off", "sharpen", "amd"];
string[] rendererKeys =
[
    "scale", "cscale", "dscale", "scale-antiring", "cscale-antiring", "dscale-antiring",
    "correct-downscaling", "sigmoid-upscaling", "linear-upscaling", "linear-downscaling",
    "deband", "deband-iterations", "deband-threshold", "deband-range", "deband-grain",
];

List<(string Name, Action Run)> tests =
[
    ("New settings choose safe automatic decoding and balanced rendering", () =>
    {
        var settings = new VideoPlaybackSettings().Normalize();
        Equal("auto", settings.DecoderMode); Equal("balanced", settings.QualityPreset);
        Equal("off", settings.EnhancementMode);
    }),
    ("All four decoder IDs map directly to the intended mpv hwdec values", () =>
    {
        Sequence(decoderIds, VideoPlaybackOptions.Decoders.Select(option => option.Id));
        foreach (string id in decoderIds)
            Equal(id, new VideoPlaybackSettings { DecoderMode = id }.Normalize().DecoderMode);
    }),
    ("Unlisted RealVideo formats explain the software fallback in every hardware mode", () =>
    {
        var codecs = new HardwareCodecList("h264, hevc, AV1");
        foreach (var mode in new[] { "auto", "d3d11va", "d3d11va-copy" })
        {
            Equal("RealVideo (RV40)", codecs.UnsupportedCodec(mode, "no", "rv40"));
            Equal("RealVideo (RV30)", codecs.UnsupportedCodec(mode, "no", "RV30"));
            Equal("RAWVIDEO", codecs.UnsupportedCodec(mode, "no", "rawvideo"));
        }
    }),
    ("Manual software decoding, working hardware and inconclusive data are not format errors", () =>
    {
        var codecs = new HardwareCodecList("h264, hevc, AV1");
        True(codecs.UnsupportedCodec("no", "no", "rv40") is null);
        foreach (string? actual in new[] { null, "", "d3d11va", "d3d11va-copy" })
            True(codecs.UnsupportedCodec("auto", actual, "rv40") is null);
        foreach (string? format in new[] { null, "", "unknown", "unavailable", "h264", "HEVC", "av1" })
            True(codecs.UnsupportedCodec("auto", "no", format) is null);
        foreach (string? list in new[] { null, "", "all", "ALL,h264", "h264,rv40" })
            True(new HardwareCodecList(list).UnsupportedCodec("auto", "no", "rv40") is null);
    }),
    ("All decoder, preset and enhancement choices remain independent of hardware availability", () =>
    {
        foreach (string decoder in decoderIds)
        foreach (string preset in presetIds)
        foreach (string enhancement in enhancementIds)
        {
            var settings = new VideoPlaybackSettings { DecoderMode = decoder, QualityPreset = preset, EnhancementMode = enhancement };
            Equal(settings, settings.Normalize());
        }
    }),
    ("User preference casing and surrounding whitespace are normalized", () =>
    {
        foreach (string decoder in decoderIds)
        foreach (string preset in presetIds)
        foreach (string enhancement in enhancementIds)
        {
            var settings = new VideoPlaybackSettings
            {
                DecoderMode = " \t" + decoder.ToUpperInvariant() + "\n",
                QualityPreset = " \t" + preset.ToUpperInvariant() + "\n",
                EnhancementMode = " \t" + enhancement.ToUpperInvariant() + "\n",
            }.Normalize();
            Equal(decoder, settings.DecoderMode); Equal(preset, settings.QualityPreset);
            Equal(enhancement, settings.EnhancementMode);
        }
    }),
    ("Unknown, empty, and null preferences fall back to supported defaults", () =>
    {
        foreach (string? invalid in new[] { null, "", " ", "obsolete", "gpu-hq", "auto-unsafe", "d3d11", "yes", "auto;vo=null" })
        {
            var settings = new VideoPlaybackSettings { DecoderMode = invalid!, QualityPreset = invalid!, EnhancementMode = invalid! }.Normalize();
            Equal("auto", settings.DecoderMode); Equal("balanced", settings.QualityPreset);
            Equal("off", settings.EnhancementMode);
        }
    }),
    ("Invalid fields fall back independently without discarding valid choices", () =>
    {
        var decoderInvalid = new VideoPlaybackSettings { DecoderMode = "obsolete", QualityPreset = "quality" }.Normalize();
        Equal("auto", decoderInvalid.DecoderMode); Equal("quality", decoderInvalid.QualityPreset);
        var presetInvalid = new VideoPlaybackSettings { DecoderMode = "no", QualityPreset = "obsolete" }.Normalize();
        Equal("no", presetInvalid.DecoderMode); Equal("balanced", presetInvalid.QualityPreset);
    }),
    ("Normalization is idempotent and leaves the caller's record unchanged", () =>
    {
        var original = new VideoPlaybackSettings { DecoderMode = " NO ", QualityPreset = " QUALITY " };
        var normalized = original.Normalize();
        Equal(normalized, normalized.Normalize());
        Equal(" NO ", original.DecoderMode); Equal(" QUALITY ", original.QualityPreset);
    }),
    ("Malformed serialized preferences normalize and can safely be saved again", () =>
    {
        var settings = JsonSerializer.Deserialize<VideoPlaybackSettings>("{\"DecoderMode\":null,\"QualityPreset\":\"removed-preset\"}")!.Normalize();
        Equal("auto", settings.DecoderMode); Equal("balanced", settings.QualityPreset);
        var restored = JsonSerializer.Deserialize<VideoPlaybackSettings>(JsonSerializer.Serialize(settings))!;
        Equal(settings, restored);
    }),
    ("The catalog exposes exactly three stable application preset IDs", () =>
    {
        Sequence(presetIds, VideoPlaybackOptions.QualityPresets.Select(option => option.Id));
        foreach (var option in VideoPlaybackOptions.Decoders.Concat(VideoPlaybackOptions.QualityPresets).Concat(VideoPlaybackOptions.EnhancementModes))
        {
            True(!string.IsNullOrWhiteSpace(option.Name));
            True(!string.IsNullOrWhiteSpace(option.Description));
        }
    }),
    ("Enhancement modes are opt-in and cannot be enabled by a quality preset", () =>
    {
        Sequence(enhancementIds, VideoPlaybackOptions.EnhancementModes.Select(option => option.Id));
        foreach (string preset in presetIds)
        {
            var settings = new VideoPlaybackSettings { DecoderMode = "d3d11va", QualityPreset = preset };
            Equal("off", settings.EnhancementMode);
            Equal(settings, (settings with { EnhancementMode = "amd;vf=lavfi" }).Normalize());
            foreach (string key in new[] { "glsl-shaders", "sharpen", "vf" })
                True(!Options(preset).ContainsKey(key));
        }
    }),
    ("Disabled, unknown or pending enhancement requests leave playback unchanged", () =>
    {
        foreach (string mode in new[] { "off", "unknown" })
            Equal("off", EnhancementPlan.Resolve(mode, true, "d3d11va", Source(), 2560, 1440).Mode);
        foreach (string mode in new[] { "sharpen", "amd" })
            foreach (var source in new[] { default(JsonElement), Source(w: 0), Source(h: 0) })
                Skipped(EnhancementPlan.Resolve(mode, true, "d3d11va", source, 2560, 1440));
    }),
    ("Sharpen works on SDR software frames at native size and when downscaling", () =>
    {
        var software = JsonSerializer.SerializeToElement(new
        {
            w = 1920, h = 1080, pixelformat = "yuv420p", gamma = "bt.1886", primaries = "bt.709"
        });
        Equal("sharpen", EnhancementPlan.Resolve("sharpen", false, "no", software, 1920, 1080).Mode);
        Equal("sharpen", EnhancementPlan.Resolve("sharpen", false, "no", software, 1280, 720).Mode);
        Equal("sharpen", EnhancementPlan.Resolve("sharpen", true, "d3d11va", Source(), 2560, 1440).Mode);
    }),
    ("Both enhancement paths skip PQ, HLG, BT.2020 and unknown transfer functions", () =>
    {
        foreach (string mode in new[] { "sharpen", "amd" })
        foreach (var source in new[] { Source(gamma: "pq"), Source(gamma: "hlg"), Source(primaries: "bt.2020"), Source(gamma: "unknown") })
            Skipped(EnhancementPlan.Resolve(mode, true, "d3d11va", source, 2560, 1440));
    }),
    ("VideoSR needs AMD rendering with direct D3D11VA NV12 frames and unmodified square-pixel geometry", () =>
    {
        Skipped(EnhancementPlan.Resolve("amd", false, "d3d11va", Source(), 2560, 1440));
        foreach (string decoder in new[] { "no", "d3d11va-copy" })
            Skipped(EnhancementPlan.Resolve("amd", true, decoder, Source(), 2560, 1440));
        foreach (var source in new[] { Source(format: "nv12"), Source(hwFormat: "p010"), Source(rotate: 90),
            Source(par: 1.2), Source(cropWidth: 1200) })
            Skipped(EnhancementPlan.Resolve("amd", true, "d3d11va", source, 2560, 1440));
    }),
    ("VideoSR skips native size, smaller viewports, unavailable bounds and capped input", () =>
    {
        foreach (var (width, height) in new[] { (1280, 720), (640, 360), (1920, 720), (1280, 1080), (0, 0) })
            Skipped(EnhancementPlan.Resolve("amd", true, "d3d11va", Source(), width, height));
        Skipped(EnhancementPlan.Resolve("amd", true, "d3d11va", Source(3840, 2160), 7680, 4320));
    }),
    ("VideoSR fits the viewport proportionally with even dimensions and limits 2x, long and short edges", () =>
    {
        foreach (var (source, width, height, expectedWidth, expectedHeight) in new[]
        {
            (Source(1920, 1080), 2560, 1440, 2560, 1440),
            (Source(), 1801, 1200, 1800, 1012),
            (Source(), 2560, 1080, 1920, 1080),
            (Source(), 3840, 2160, 2560, 1440),
            (Source(2560, 1080), 7680, 4320, 3840, 1620),
            (Source(1920, 1200), 7680, 4320, 3456, 2160),
            (Source(1440, 2560), 4320, 7680, 2160, 3840)
        })
        {
            var plan = EnhancementPlan.Resolve("amd", true, "d3d11va", source, width, height);
            Equal("amd", plan.Mode);
            Equal(expectedWidth, plan.Width);
            Equal(expectedHeight, plan.Height);
        }
    }),
    ("Every preset explicitly writes the same complete renderer option set", () =>
    {
        foreach (string preset in presetIds)
        {
            var options = Options(preset);
            Sequence(rendererKeys.Order(StringComparer.Ordinal), options.Keys.Order(StringComparer.Ordinal));
            True(options.Values.All(value => !string.IsNullOrWhiteSpace(value)));
        }
    }),
    ("Light uses fast scaling with expensive image treatments disabled", () =>
    {
        var options = Options("light");
        Equal("bilinear", options["scale"]); Equal("bilinear", options["cscale"]); Equal("bilinear", options["dscale"]);
        foreach (string key in new[] { "correct-downscaling", "sigmoid-upscaling", "linear-upscaling", "linear-downscaling", "deband" })
            Equal("no", options[key]);
        foreach (string key in new[] { "scale-antiring", "cscale-antiring", "dscale-antiring", "deband-grain" })
            Equal("0", options[key]);
    }),
    ("Balanced keeps ordinary scaling and correct linear downscaling without debanding", () =>
    {
        var options = Options("balanced");
        Equal("lanczos", options["scale"]); Equal("bilinear", options["cscale"]); Equal("mitchell", options["dscale"]);
        Equal("yes", options["correct-downscaling"]); Equal("yes", options["linear-downscaling"]);
        Equal("no", options["deband"]); Equal("no", options["sigmoid-upscaling"]);
    }),
    ("Quality applies fine scaling and the declared conservative debanding treatment", () =>
    {
        var options = Options("quality");
        Equal("ewa_lanczossharp", options["scale"]); Equal("spline36", options["cscale"]); Equal("mitchell", options["dscale"]);
        Equal("0.6", options["scale-antiring"]); Equal("0.5", options["cscale-antiring"]);
        Equal("yes", options["sigmoid-upscaling"]); Equal("yes", options["linear-downscaling"]);
        Equal("yes", options["deband"]); Equal("32", options["deband-threshold"]); Equal("8", options["deband-grain"]);
    }),
    ("Switching quality to light clears previously enabled renderer state", () =>
    {
        var active = new Dictionary<string, string>(Options("quality"), StringComparer.Ordinal);
        foreach (var option in Options("light")) active[option.Key] = option.Value;
        MapEqual(Options("light"), active);
        Equal("no", active["deband"]); Equal("no", active["sigmoid-upscaling"]);
        Equal("no", active["linear-downscaling"]); Equal("0", active["deband-grain"]);
        Equal("bilinear", active["scale"]); Equal("0", active["scale-antiring"]);
    }),
    ("Any sequence of preset changes leaves exactly the final preset configuration", () =>
    {
        foreach (string first in presetIds)
        foreach (string last in presetIds)
        {
            var active = new Dictionary<string, string>(Options(first), StringComparer.Ordinal);
            foreach (var option in Options(last)) active[option.Key] = option.Value;
            MapEqual(Options(last), active);
        }
    }),
    ("Rendering presets never change decoding, output backends, or apply hidden mpv profiles", () =>
    {
        foreach (string preset in presetIds)
        foreach (string forbidden in new[] { "hwdec", "vo", "gpu-api", "gpu-context", "profile", "vf" })
            True(!Options(preset).ContainsKey(forbidden));
    }),
    ("Numeric render values stay within documented mpv option ranges", () =>
    {
        foreach (string preset in presetIds)
        {
            var options = Options(preset);
            foreach (string key in new[] { "scale-antiring", "cscale-antiring", "dscale-antiring" })
                NumberRange(options[key], 0, 1);
            NumberRange(options["deband-iterations"], 0, 16);
            NumberRange(options["deband-threshold"], 0, 4096);
            NumberRange(options["deband-range"], 1, 64);
            NumberRange(options["deband-grain"], 0, 4096);
            // Nonzero antiring on an orthogonal downscaler can introduce aliasing.
            Equal("0", options["dscale-antiring"]);
            Equal("no", options["linear-upscaling"]);
        }
    }),
    ("Unsupported render requests use balanced rather than forwarding arbitrary options", () =>
    {
        foreach (string? invalid in new[] { null, "", "removed", "high-quality", "quality;vf=lavfi" })
            MapEqual(Options("balanced"), Options(invalid!));
        MapEqual(Options("quality"), Options("  QUALITY  "));
    }),
    ("A caller cannot mutate shared preset dictionaries or option lists", () =>
    {
        var mutableOptions = Options("quality") as IDictionary<string, string>;
        if (mutableOptions is not null)
            Throws<NotSupportedException>(() => mutableOptions["deband"] = "no");
        Equal("yes", Options("quality")["deband"]);
        var mutableCatalog = VideoPlaybackOptions.Decoders as IList<VideoPlaybackOption>;
        if (mutableCatalog is not null)
            Throws<NotSupportedException>(() => mutableCatalog[0] = new("unsafe", "Unsafe", "Unsafe"));
        Equal("auto", VideoPlaybackOptions.Decoders[0].Id);
    }),
    ("Normalization and numeric option strings work under non-English cultures", () =>
    {
        var savedCulture = CultureInfo.CurrentCulture;
        var savedUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            foreach (string culture in new[] { "tr-TR", "fr-FR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                var settings = new VideoPlaybackSettings { DecoderMode = "D3D11VA-COPY", QualityPreset = "LIGHT" }.Normalize();
                Equal("d3d11va-copy", settings.DecoderMode); Equal("light", settings.QualityPreset);
                NumberRange(Options("QUALITY")["scale-antiring"], .6, .6);
            }
        }
        finally { CultureInfo.CurrentCulture = savedCulture; CultureInfo.CurrentUICulture = savedUiCulture; }
    }),
];

int failed = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {name}: {error.Message}"); }
}
Console.WriteLine($"{tests.Count - failed}/{tests.Count} video settings tests passed.");
return failed == 0 ? 0 : 1;

static JsonElement Source(int w = 1280, int h = 720, string format = "d3d11", string hwFormat = "nv12",
    string gamma = "bt.1886", string primaries = "bt.709", int rotate = 0, double par = 1, int? cropWidth = null) =>
    JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["w"] = w, ["h"] = h, ["pixelformat"] = format, ["hw-pixelformat"] = hwFormat,
        ["gamma"] = gamma, ["primaries"] = primaries, ["rotate"] = rotate, ["par"] = par, ["crop-w"] = cropWidth ?? w
    });

static void Skipped(EnhancementPlan plan)
{
    Equal("off", plan.Mode);
    True(!string.IsNullOrWhiteSpace(plan.Reason));
}

static IReadOnlyDictionary<string, string> Options(string preset) => VideoPlaybackOptions.GetRenderOptions(preset);
static void MapEqual(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual)
{
    Equal(expected.Count, actual.Count);
    foreach (var pair in expected)
    {
        True(actual.TryGetValue(pair.Key, out string? value));
        Equal(pair.Value, value);
    }
}
static void Sequence(IEnumerable<string> expected, IEnumerable<string> actual) => Equal(string.Join("|", expected), string.Join("|", actual));
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected '{expected}', got '{actual}'.");
}
static void True(bool condition) { if (!condition) throw new Exception("Condition was false."); }
static void NumberRange(string text, double minimum, double maximum)
{
    double value = double.Parse(text, CultureInfo.InvariantCulture);
    True(double.IsFinite(value) && value >= minimum && value <= maximum);
}
static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
