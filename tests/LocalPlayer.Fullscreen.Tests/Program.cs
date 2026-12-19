using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalPlayer;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static readonly List<CheckResult> Checks = [];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string output = "";

    [STAThread]
    private static int Main(string[] args)
    {
        output = Path.Combine(RepositoryRoot(), "artifacts", "fullscreen-tests");
        Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("LOCALPLAYER_DATA_DIR", Path.Combine(output, "state"));
        if (args.Contains("--single-instance"))
        {
            Run("External launches restore and reuse the first player window", VerifySingleInstance);
            return Checks.All(check => check.Passed) ? 0 : 1;
        }
        App app = new();
        app.InitializeComponent();
        if (args is ["--drop-source", var hwnd, var host, .. var paths])
            return RunDropSource(nint.Parse(hwnd), nint.Parse(host), paths);
        if (args.Contains("--video-drop"))
        {
            Run("Windows file drops on a playing video and its black bars replace playback once", VerifyVideoDrop);
            return Checks.All(check => check.Passed) ? 0 : 1;
        }
        if (args is ["--realvideo", var fixture])
        {
            Run("RealVideo fallback explains the codec in the settings dialog and badge", () => VerifyCodecWarning(fixture));
            return Checks.All(check => check.Passed) ? 0 : 1;
        }
        if (args.Contains("--drawer"))
        {
            Run("Modeless queue docks to the right and dispatches selection without disabling the owner", VerifyDrawer);
            return Checks.All(check => check.Passed) ? 0 : 1;
        }
        if (args.Contains("--window-playback"))
        {
            Run("Seek taps, drags and volume changes reach a paused player before the next layout", VerifySliderPlayback);
            Run("Native video with subtitles ends at the fullscreen dock and recovers all pixels on hide", VerifyDockPlayback);
            Run("Volume keys and OSD, 3-second key taps and continuous two-way seeking on hold", VerifyTransportPlayback);
            Run("Next, previous, natural EOF and shuffle navigate past offline rows", VerifyQueuePlayback);
            Run("MainWindow selects a ready sidecar while another is locked and preserves playback on a missing next file", VerifyWindowPlayback);
            Run("A second launch replaces playback, saves progress and switches the folder queue and subtitles", VerifyLaunchReplacement);
            Run("Opening cue at 2x, independent secondary styling and delays, restoration, rescanning and fallback", VerifySubtitlePlayback);
            Run("Registered OLE target replaces the playing media once and accepts a separate subtitle", () => VerifyVideoDrop(direct: true));
            return Checks.All(check => check.Passed) ? 0 : 1;
        }

        Run("Mixed file and folder input keeps order, handles special characters and removes duplicates", () =>
        {
            var folder = Path.Combine(output, "列表 (A) & B ! " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var paths = new[] { "第1集.mkv", "第2集.mp4", "第10集.mp4", "字幕.srt" }
                .Select(name => Path.Combine(folder, name)).ToArray();
            foreach (var path in paths) File.WriteAllBytes(path, []);
            var videos = LocalPlayer.Infrastructure.MediaFiles.ExpandSelection(
                [paths[2], folder, paths[1], paths[3], folder], CancellationToken.None);
            True(videos.SequenceEqual(new[] { paths[2], paths[0], paths[1] }), "Bad launch ordering or duplicate media.");
        });
        Run("Detached construction does not show a window or initialize native playback", () =>
        {
            var (window, _) = NewWindow();
            AssertNoNativeSurface(window);
        });
        Run("Main window loads the embedded multi-size player icon", () =>
        {
            var (window, _) = NewWindow();
            var decoder = (window.Icon as BitmapFrame)?.Decoder as IconBitmapDecoder
                ?? throw new InvalidOperationException("Missing embedded ICO on the main window.");
            var sizes = decoder.Frames.Where(frame => frame.PixelWidth == frame.PixelHeight)
                .Select(frame => frame.PixelWidth).ToHashSet();
            foreach (int size in new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 })
                True(sizes.Contains(size), $"Missing {size}px player icon.");
        });
        Run("Idle fullscreen fills a 1920x1080 viewport with no player chrome", () =>
        {
            var (window, root) = NewWindow();
            Apply(window, true);
            Invoke(window, "SetFullscreenControlsVisible", false);
            Layout(root, 1920, 1080);
            AssertFullscreenGeometry(window, root, 1920, 1080);
            foreach (string name in new[] { "Header", "Sidebar", "VideoHeading", "ActiveSubtitleBar", "PlaybackControls", "Footer" })
                Equal(Visibility.Collapsed, Element(window, name).Visibility, name + " must collapse during idle fullscreen.");
            Render(root, 1920, 1080, "fullscreen-idle.png");
            AssertNoNativeSurface(window);
        });
        Run("Showing the dock reserves only its height and hiding it restores the full video", () =>
        {
            var (window, root) = NewWindow();
            Apply(window, true);
            Invoke(window, "SetFullscreenControlsVisible", false);
            Layout(root, 1920, 1080);
            Rect before = Bounds(Element(window, "VideoSurface"), root);
            Invoke(window, "SetFullscreenControlsVisible", true);
            Layout(root, 1920, 1080);
            AssertFullscreenGeometry(window, root, 1920, 1080, dockVisible: true);
            Render(root, 1920, 1080, "fullscreen-docked.png");
            Invoke(window, "SetFullscreenControlsVisible", false);
            Layout(root, 1920, 1080);
            AssertFullscreenGeometry(window, root, 1920, 1080);
            Equal(before, Bounds(Element(window, "VideoSurface"), root), "Hiding controls left unused video space.");
        });
        Run("Repeated enter layout is idempotent and moves dock children only once", () =>
        {
            var (window, root) = NewWindow();
            Apply(window, true);
            Invoke(window, "SetFullscreenControlsVisible", false);
            Layout(root, 1920, 1080);
            string first = CaptureLayout(window);
            var panel = Element(window, "FullscreenDockPanel");
            foreach (int _ in Enumerable.Range(0, 3))
            {
                Invoke(window, "ApplyFullscreenLayout", true);
                Invoke(window, "SetFullscreenControlsVisible", false);
                Layout(root, 1920, 1080);
                Equal(first, CaptureLayout(window), "Repeated enter changed the fullscreen layout.");
                True((bool)Field(window, "_fullscreen")!, "Pure layout must preserve the active fullscreen flag.");
                True(ReferenceEquals(Element(window, "PlaybackControls").Parent, panel), "Playback controls must have one dock parent.");
                True(ReferenceEquals(Element(window, "ActiveSubtitleBar").Parent, panel), "Subtitle bar must have one dock parent.");
            }
        });
        Run("Two fullscreen cycles restore every original layout value and parent", () =>
        {
            var (window, root) = NewWindow();
            Layout(root, 1280, 820);
            string original = CaptureLayout(window);
            DependencyObject playbackParent = Element(window, "PlaybackControls").Parent;
            DependencyObject subtitleParent = Element(window, "ActiveSubtitleBar").Parent;
            for (int cycle = 0; cycle < 2; cycle++)
            {
                Apply(window, true);
                Invoke(window, "SetFullscreenControlsVisible", true);
                Layout(root, 1920, 1080);
                AssertFullscreenGeometry(window, root, 1920, 1080, dockVisible: true);
                Apply(window, false);
                Layout(root, 1280, 820);
                Equal(original, CaptureLayout(window), $"Cycle {cycle + 1} did not restore windowed layout.");
                True(ReferenceEquals(playbackParent, Element(window, "PlaybackControls").Parent), "Playback controls did not return to their original grid.");
                True(ReferenceEquals(subtitleParent, Element(window, "ActiveSubtitleBar").Parent), "Subtitle bar did not return to its original grid.");
                True(!(bool)Field(window, "_fullscreen")!, "Fullscreen flag must remain false after layout restoration.");
                AssertNoNativeSurface(window);
            }
            Render(root, 1280, 820, "windowed-restored.png");
        });
        Run("Repeated exit is idempotent", () =>
        {
            var (window, root) = NewWindow();
            Apply(window, true);
            Apply(window, false);
            Layout(root, 1280, 820);
            string restored = CaptureLayout(window);
            Invoke(window, "ApplyFullscreenLayout", false);
            Invoke(window, "ApplyFullscreenLayout", false);
            Layout(root, 1280, 820);
            Equal(restored, CaptureLayout(window), "Repeated exit altered the restored layout.");
        });
        Run("Layout changes alone preserve Normal and Maximized window state", () =>
        {
            foreach (WindowState state in new[] { WindowState.Normal, WindowState.Maximized })
            {
                var (window, root) = NewWindow();
                window.WindowState = state;
                Apply(window, true);
                Layout(root, 1920, 1080);
                Equal(state, window.WindowState, "Pure layout must not own monitor/window state.");
                Apply(window, false);
                Layout(root, 1280, 820);
                Equal(state, window.WindowState, "Layout exit corrupted the existing window state.");
                AssertNoNativeSurface(window);
            }
        });
        Run("Fullscreen surface supports a viewport below the normal minimum size", () =>
        {
            var (window, root) = NewWindow();
            Apply(window, true);
            Invoke(window, "SetFullscreenControlsVisible", false);
            Layout(root, 960, 540);
            AssertFullscreenGeometry(window, root, 960, 540);
        });
        Run("F text-entry guard classifies controls and visual descendants without keyboard input", VerifyFocusClassification);
        Run("Playback shortcut guard preserves interactive controls and their child elements", VerifyInputControlClassification);
        RunControllerChecks();
        RunQueueModeChecks();
        RunSubtitleControllerChecks();
        RunQueueResumeWindowChecks();
        RunSidebarChecks();
        RunSliderChecks();
        RunThemeChecks();
        foreach (var check in OverlayPolicyChecks.Cases)
            Run(check.Name, check.Test);
        RunOverlayIntegrationChecks();
        Run("Dispatcher rejects callbacks from an earlier opening of the same path", VerifyStaleWindowCallbacks);

        WriteComparison();
        File.WriteAllText(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new
        {
            scope = "Detached WPF layout, queue/resume persistence, activity timestamps and pure focus classification; no Window.Show, Popup opening, native playback, desktop input, or monitor-controller enter/exit.",
            monitorRestore = "Normal/Maximized controller restoration is reviewed separately; layout-state preservation is not proof of native monitor restoration.",
            checks = Checks,
        }, JsonOptions));
        Console.WriteLine($"{Checks.Count(check => check.Passed)}/{Checks.Count} fullscreen checks passed.");
        return Checks.All(check => check.Passed) ? 0 : 1;
    }

    private static (MainWindow Window, Grid Root) NewWindow()
    {
        MainWindow window = new();
        Grid root = (Grid)window.Content;
        window.Content = null;
        root.Resources.MergedDictionaries.Add(window.Resources);
        root.Background ??= window.Background;
        TextElement.SetForeground(root, window.Foreground);
        TextElement.SetFontFamily(root, window.FontFamily);
        TextElement.SetFontSize(root, window.FontSize);
        return (window, root);
    }

    private static void Apply(MainWindow window, bool enabled)
    {
        SetField(window, "_fullscreen", enabled);
        Invoke(window, "ApplyFullscreenLayout", enabled);
    }

    private static void AssertFullscreenGeometry(MainWindow window, Grid root, double width, double height, bool dockVisible = false)
    {
        var dock = Element(window, "FullscreenDock");
        Equal(dockVisible ? Visibility.Visible : Visibility.Collapsed, dock.Visibility, "Unexpected dock visibility.");
        True(ReferenceEquals(root, dock.Parent) && Grid.GetRow(dock) == 2 && root.RowDefinitions[2].Height.IsAuto,
            "The dock must occupy its own auto-sized row.");
        var dockHeight = dockVisible ? dock.ActualHeight : 0;
        Near(dockHeight, root.RowDefinitions[2].ActualHeight, "The dock row left a gap or clipped its contents.");
        var video = new Rect(0, 0, width, height - dockHeight);
        if (dockVisible)
        {
            True(dockHeight > 0 && video.Height > 0, "The video and dock must both have positive heights.");
            NearRect(new Rect(0, video.Bottom, width, dockHeight), Bounds(dock, root),
                "The full-width dock must sit flush against the bottom of the screen.");
            foreach (var name in new[] { "FullscreenDockPanel", "PlaybackControls", "ActiveSubtitleBar" })
            {
                var child = Element(window, name);
                if (child.Visibility == Visibility.Collapsed && name == "ActiveSubtitleBar") continue;
                var bounds = Bounds(child, root);
                True(child.Visibility == Visibility.Visible && bounds.Height > 0 && bounds.Width > 0 &&
                    bounds.Left >= -.5 && bounds.Right <= width + .5 && bounds.Top >= video.Bottom - .5 && bounds.Bottom <= height + .5,
                    $"{name} escaped the bottom dock at {width}×{height}.");
            }
        }
        foreach (string name in new[] { "VideoSurface", "VideoContainer" })
            NearRect(video, Bounds(Element(window, name), root), name + " must fill the area above the dock.");
        HwndHost native = (HwndHost)Field(window, "_videoHost")!;
        NearRect(video, Bounds(native, root), "The native video host must stop at the dock boundary.");
        Border surface = (Border)Element(window, "VideoSurface");
        Equal(new Thickness(0), surface.BorderThickness, "Fullscreen surface must have no border.");
        Equal(new CornerRadius(0), surface.CornerRadius, "Fullscreen surface must have no rounded corners.");
        Equal(new Thickness(0), Element(window, "ContentBody").Margin, "Fullscreen body must have no page margin.");
        Equal(new Thickness(0), Element(window, "PlaybackPane").Margin, "Fullscreen pane must have no sidebar margin.");
        foreach (int index in new[] { 0, 3 })
            Near(0, root.RowDefinitions[index].ActualHeight, "Fullscreen chrome rows must take no space.");
    }

    private static string CaptureLayout(MainWindow window)
    {
        Dictionary<string, object?> values = [];
        foreach (string name in new[] { "Header", "Sidebar", "ContentBody", "PlaybackPane", "VideoHeading", "VideoSurface", "ActiveSubtitleBar", "PlaybackControls", "FullscreenDock", "Footer" })
        {
            FrameworkElement element = Element(window, name);
            values[name] = new
            {
                element.Visibility,
                margin = element.Margin.ToString(),
                row = Grid.GetRow(element), rowSpan = Grid.GetRowSpan(element),
                column = Grid.GetColumn(element), columnSpan = Grid.GetColumnSpan(element), zIndex = Panel.GetZIndex(element),
            };
        }
        Grid root = (Grid)Element(window, "RootLayout");
        Grid pane = (Grid)Element(window, "PlaybackPane");
        values["rootRows"] = root.RowDefinitions.Select(row => row.Height.ToString()).ToArray();
        values["paneRows"] = pane.RowDefinitions.Select(row => row.Height.ToString()).ToArray();
        values["sidebarColumn"] = ((ColumnDefinition)window.FindName("SidebarColumn")).Width.ToString();
        Border surface = (Border)Element(window, "VideoSurface");
        values["surfaceBorder"] = surface.BorderThickness.ToString();
        values["surfaceCorner"] = surface.CornerRadius.ToString();
        return JsonSerializer.Serialize(values);
    }

    private static void VerifyFocusClassification()
    {
        MethodInfo method = typeof(MainWindow).GetMethod("IsTextEntryFocused", BindingFlags.NonPublic | BindingFlags.Static,
            binder: null, types: [typeof(DependencyObject)], modifiers: null)
            ?? throw new InvalidOperationException("The pure IsTextEntryFocused(DependencyObject?) guard is missing.");
        bool Guard(DependencyObject? element) => (bool)method.Invoke(null, [element])!;
        True(!Guard(null), "No focused element must not suppress F.");
        True(Guard(new TextBox()), "F must not interrupt text editing.");
        True(Guard(new RichTextBox()), "F must not interrupt rich text editing.");
        True(Guard(new ComboBox()), "F must not interrupt combo box typing/navigation.");
        True(!Guard(new Button()), "A playback button must not disable F fullscreen.");
        True(!Guard(new Slider()), "A slider must not disable F fullscreen.");
        True(!Guard(new Border()), "A plain video surface must not suppress F.");

        var text = new TextBlock { Text = "1.25×" };
        ComboBoxItem item = new() { Content = text, Width = 140 };
        Grid tree = new();
        tree.Children.Add(item);
        Layout(tree, 200, 60);
        True(Guard(item), "An active combo box item must suppress F.");
        True(Guard(text), "Text within a combo item must be recognized through ancestors.");
    }

    private static void AssertNoNativeSurface(MainWindow window)
    {
        True(!window.IsVisible, "The test must never show a desktop window.");
        True(PresentationSource.FromVisual(window) is null, "The test window must have no desktop presentation source.");
        True(!((MpvPlayer)Field(window, "_player")!).IsInitialized, "The test must not initialize playback.");
        Equal(IntPtr.Zero, ((HwndHost)Field(window, "_videoHost")!).Handle, "Detached layout must not create a video HWND.");
    }

    private static void VerifyInputControlClassification()
    {
        MethodInfo method = typeof(MainWindow).GetMethod("IsInputControlFocused", BindingFlags.NonPublic | BindingFlags.Static,
            binder: null, types: [typeof(DependencyObject)], modifiers: null)
            ?? throw new InvalidOperationException("The pure IsInputControlFocused(DependencyObject?) guard is missing.");
        bool Guard(DependencyObject? element) => (bool)method.Invoke(null, [element])!;
        True(!Guard(null) && !Guard(new Border()), "Noninteractive focus must permit player shortcuts.");
        foreach (DependencyObject control in new DependencyObject[] { new TextBox(), new ComboBox(), new ComboBoxItem(), new Slider(), new Button(), new CheckBox(), new ListBox(), new ListBoxItem() })
            True(Guard(control), $"{control.GetType().Name} must retain its own keyboard behavior.");

        Slider slider = new() { Width = 180 };
        Grid tree = new();
        tree.Children.Add(slider);
        Layout(tree, 200, 60);
        Thumb thumb = Descendants<Thumb>(slider).First();
        True(Guard(thumb), "A slider thumb must retain keyboard behavior through its ancestors.");

        TextBlock label = new() { Text = "Play" };
        Button button = new() { Content = label };
        tree.Children.Clear();
        tree.Children.Add(button);
        Layout(tree, 200, 60);
        True(Guard(label), "Button content must not cause duplicate Space playback actions.");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T matching) yield return matching;
            foreach (T descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static FrameworkElement Element(MainWindow window, string name) => window.FindName(name) as FrameworkElement
        ?? throw new InvalidOperationException($"Named layout element {name} is missing.");
    private static Rect Bounds(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target);
    private static void SetField(object target, string name, object value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(name)).SetValue(target, value);
    private static object? Invoke(object target, string name, params object[] arguments) =>
        (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException(name)).Invoke(target, arguments);

    private static void Layout(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static void Render(FrameworkElement root, int width, int height, string filename, Int32Rect? crop = null)
    {
        RenderTargetBitmap bitmap = new(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(crop is { } region ? new CroppedBitmap(bitmap, region) : (BitmapSource)bitmap));
        using FileStream stream = File.Create(Path.Combine(output, filename));
        encoder.Save(stream);
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Cannot locate the repository.");
    }

    private static void WriteComparison()
    {
        string normalPath = Path.Combine(output, "windowed-restored.png");
        string fullscreenPath = Path.Combine(output, "fullscreen-idle.png");
        if (!File.Exists(normalPath) || !File.Exists(fullscreenPath)) return;
        BitmapImage Load(string path)
        {
            BitmapImage bitmap = new();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        DrawingVisual comparison = new();
        using (DrawingContext drawing = comparison.RenderOpen())
        {
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(243, 245, 250)), null, new Rect(0, 0, 1920, 720));
            void Label(string text, Point point) => drawing.DrawText(new FormattedText(text,
                System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei"), 24, new SolidColorBrush(Color.FromRgb(23, 36, 59)), 1), point);
            Label("普通窗口布局 · 1280 × 820", new Point(32, 24));
            Label("全屏布局 · 1920 × 1080", new Point(992, 24));
            drawing.DrawImage(Load(normalPath), new Rect(32, 76, 896, 574));
            drawing.DrawImage(Load(fullscreenPath), new Rect(992, 111, 896, 504));
            Label("全屏控制条隐藏后，视频恢复占满整个视口。此图使用离屏布局渲染。", new Point(32, 670));
        }
        RenderTargetBitmap image = new(1920, 720, 96, 96, PixelFormats.Pbgra32);
        image.Render(comparison);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using FileStream stream = File.Create(Path.Combine(output, "fullscreen.png"));
        encoder.Save(stream);
    }

    private static void Run(string name, Action action)
    {
        try { action(); Checks.Add(new(name, true, null)); Console.WriteLine("PASS " + name); }
        catch (Exception exception)
        {
            Exception actual = exception is TargetInvocationException { InnerException: not null } invocation ? invocation.InnerException! : exception;
            Checks.Add(new(name, false, actual.Message));
            Console.Error.WriteLine("FAIL " + name + ": " + actual.Message);
        }
    }
    private static void True(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{message} Expected {expected}; got {actual}.");
    }
    private static void Near(double expected, double actual, string message)
    {
        if (Math.Abs(expected - actual) > 0.5) throw new InvalidOperationException($"{message} Expected {expected}; got {actual}.");
    }
    private static void NearRect(Rect expected, Rect actual, string message)
    {
        Near(expected.X, actual.X, message + " X"); Near(expected.Y, actual.Y, message + " Y");
        Near(expected.Width, actual.Width, message + " Width"); Near(expected.Height, actual.Height, message + " Height");
    }
    private sealed record CheckResult(string Name, bool Passed, string? Error);
}
