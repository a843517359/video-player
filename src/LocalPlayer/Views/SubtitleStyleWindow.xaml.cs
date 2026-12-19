using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalPlayer.Subtitles;

namespace LocalPlayer.Views;

public partial class SubtitleStyleWindow : Window
{
    private readonly List<ColorChoice> textColors =
    [
        new("白色", "#FFFFFF"), new("暖黄", "#FFE680"),
        new("青色", "#8DE9FF"), new("浅绿", "#A8F0B0"), new("自定义 HEX", ""),
    ];
    private readonly List<ColorChoice> outlineColors =
    [
        new("黑色", "#000000"), new("白色", "#FFFFFF"), new("深灰", "#394454"),
    ];
    private readonly List<ColorChoice> backgroundColors =
    [
        new("黑色 · 50% 不透明", "#80000000"), new("黑色 · 70% 不透明", "#B3000000"),
        new("深蓝 · 50% 不透明", "#80203050"), new("白色 · 70% 不透明", "#B3FFFFFF"),
    ];
    private bool updating;
    private bool ready;

    public event Action<SubtitleStyleSettings>? PreviewChanged;

    public SubtitleStyleSettings Settings { get; private set; }

    internal static SubtitleStyleSettings SecondaryDefault => new() { VerticalPosition = 5, FontSize = 36 };
    internal bool RestoreNative { get; private set; }
    private readonly bool _secondary;

    public SubtitleStyleWindow(SubtitleStyleSettings initial, bool secondary = false)
    {
        ArgumentNullException.ThrowIfNull(initial);
        Settings = initial.Normalize();
        InitializeComponent();
        _secondary = secondary;
        if (secondary)
        {
            NativeRenderingButton.Visibility = Visibility.Visible;
            Title = StyleTitle.Text = "第二字幕样式";
            OverrideAssCheck.Content = "将第二条 ASS/SSA 字幕按纯文字显示（不保留原特效）";
            OutlineHeader.Text = "描边";
            BackgroundCheck.Visibility = BackgroundPicker.Visibility = Visibility.Collapsed;
            StyleNote.Text = "独立样式仅对文字字幕有效。图片字幕和未勾选覆盖的 ASS/SSA 保留原生绘制。显示自定义第二字幕时，截图按当前窗口分辨率保存。";
        }
        FontPicker.ItemsSource = Fonts.SystemFontFamilies.Select(font => font.Source)
            .Append(Settings.FontFamily).Append("Microsoft YaHei")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(font => font, StringComparer.CurrentCultureIgnoreCase).ToList();
        TextColorPicker.ItemsSource = textColors;
        OutlineColorPicker.ItemsSource = outlineColors;
        BackgroundPicker.ItemsSource = backgroundColors;
        Populate(Settings);
        ready = true;
        UpdatePreview();
    }

    private void Populate(SubtitleStyleSettings settings)
    {
        updating = true;
        try
        {
            var font = ((IEnumerable<string>)FontPicker.ItemsSource).FirstOrDefault(value =>
                string.Equals(value, settings.FontFamily, StringComparison.OrdinalIgnoreCase));
            FontPicker.SelectedItem = font;
            FontSizeSlider.Value = settings.FontSize;
            BoldCheck.IsChecked = settings.Bold;
            TextColorInput.Text = settings.TextColor;
            TextColorPicker.SelectedItem = textColors.FirstOrDefault(choice => SameColor(choice.Hex, settings.TextColor)) ?? textColors[^1];
            OutlineColorPicker.SelectedItem = FindOrAddColor(outlineColors, settings.OutlineColor);
            OutlineSizeSlider.Value = settings.OutlineSize;
            BackgroundCheck.IsChecked = settings.BackgroundEnabled;
            BackgroundPicker.SelectedItem = FindOrAddColor(backgroundColors, settings.BackgroundColor);
            PositionSlider.Value = settings.VerticalPosition;
            OverrideAssCheck.IsChecked = settings.OverrideAssStyles;
        }
        finally { updating = false; }
        UpdateLabelsAndValidation();
    }

    private ColorChoice FindOrAddColor(List<ColorChoice> choices, string hex)
    {
        ColorChoice? matching = choices.FirstOrDefault(choice => SameColor(choice.Hex, hex));
        if (matching is not null)
            return matching;
        ColorChoice current = new($"当前颜色 {hex}", hex);
        choices.Add(current);
        // Lists are configured once; refresh when an imported custom color is added.
        if (ReferenceEquals(choices, outlineColors)) OutlineColorPicker.Items.Refresh();
        else BackgroundPicker.Items.Refresh();
        return current;
    }

    private void StyleChoice_Changed(object sender, SelectionChangedEventArgs e) => ReadControls();
    private void StyleToggle_Changed(object sender, RoutedEventArgs e) => ReadControls();
    private void StyleSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => ReadControls();

    private void TextColorPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating || TextColorPicker.SelectedItem is not ColorChoice choice)
            return;
        if (choice.Hex.Length == 0)
        {
            TextColorInput.Focus();
            TextColorInput.SelectAll();
            return;
        }
        updating = true;
        TextColorInput.Text = choice.Hex;
        updating = false;
        ReadControls();
    }

    private void TextColorInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!ready || updating) return;
        updating = true;
        TextColorPicker.SelectedItem = textColors.FirstOrDefault(choice => SameColor(choice.Hex, TextColorInput.Text)) ?? textColors[^1];
        updating = false;
        ReadControls();
    }

    private void TextColorInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!TryHexColor(TextColorInput.Text, out string color)) return;
        updating = true;
        TextColorInput.Text = color;
        updating = false;
    }

    private void ReadControls()
    {
        if (!ready || updating) return;
        bool validColor = TryHexColor(TextColorInput.Text, out string textColor);
        var next = (Settings with
        {
            FontFamily = FontPicker.SelectedItem as string ?? Settings.FontFamily,
            FontSize = FontSizeSlider.Value,
            TextColor = validColor ? textColor : Settings.TextColor,
            OutlineColor = (OutlineColorPicker.SelectedItem as ColorChoice)?.Hex ?? Settings.OutlineColor,
            OutlineSize = OutlineSizeSlider.Value,
            BackgroundEnabled = BackgroundCheck.IsChecked == true,
            BackgroundColor = (BackgroundPicker.SelectedItem as ColorChoice)?.Hex ?? Settings.BackgroundColor,
            VerticalPosition = PositionSlider.Value,
            Bold = BoldCheck.IsChecked == true,
            OverrideAssStyles = OverrideAssCheck.IsChecked == true,
        }).Normalize();
        UpdateLabelsAndValidation();
        if (next == Settings) return;
        Settings = next;
        UpdatePreview();
        PreviewChanged?.Invoke(Settings);
    }

    private void UpdateLabelsAndValidation()
    {
        FontSizeValue.Text = $"{FontSizeSlider.Value:0}";
        OutlineSizeValue.Text = $"{OutlineSizeSlider.Value:0.0}";
        PositionValue.Text = $"{PositionSlider.Value:0}%";
        BackgroundPicker.IsEnabled = BackgroundCheck.IsChecked == true;
        bool valid = TryHexColor(TextColorInput.Text, out _);
        ColorError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        if (valid)
            TextColorInput.ClearValue(BorderBrushProperty);
        else
            TextColorInput.BorderBrush = ColorError.Foreground;
        SaveButton.IsEnabled = valid;
    }

    private void UpdatePreview() => StylePreview.Update(Settings);

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        Settings = _secondary ? SecondaryDefault : new SubtitleStyleSettings();
        Populate(Settings);
        UpdatePreview();
        PreviewChanged?.Invoke(Settings);
    }

    private void NativeRendering_Click(object sender, RoutedEventArgs e)
    {
        RestoreNative = true;
        DialogResult = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryHexColor(TextColorInput.Text, out _))
        {
            TextColorInput.Focus();
            return;
        }
        ReadControls();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private static bool SameColor(string left, string right) =>
        TryHexColor(left, out string first) && TryHexColor(right, out string second) && first == second;

    private static bool TryHexColor(string value, out string normalized)
    {
        normalized = "";
        string hex = value.Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;
        if (!Regex.IsMatch(hex, "^#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.CultureInvariant))
            return false;
        Color color = (Color)ColorConverter.ConvertFromString(hex);
        normalized = color.A == 255 ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : color.ToString();
        return true;
    }

    private sealed class ColorChoice(string name, string hex)
    {
        public string Name { get; } = name;
        public string Hex { get; } = hex;
        public Brush Brush { get; } = hex.Length == 0 ? Brushes.Transparent : new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
    }
}

/// <summary>Draws text outlines and backgrounds without involving the playback engine.</summary>
public sealed class SubtitleStylePreview : FrameworkElement
{
    private SubtitleStyleSettings settings = new();

    public void Update(SubtitleStyleSettings value)
    {
        settings = value;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (ActualWidth < 40 || ActualHeight < 20) return;
        double fontSize = Math.Min(settings.FontSize * 0.6, ActualHeight / 2.8);
        var typeface = new Typeface(new FontFamily(settings.FontFamily), FontStyles.Normal,
            settings.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        var text = new FormattedText("这是一段字幕预览\nSubtitle style preview", CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            TextAlignment = TextAlignment.Center,
            MaxTextWidth = Math.Max(20, ActualWidth - 24),
        };
        double top = Math.Max(0, ActualHeight - text.Height - 12) * settings.VerticalPosition / 100;
        if (settings.BackgroundEnabled)
        {
            double width = Math.Min(ActualWidth, text.WidthIncludingTrailingWhitespace + 20);
            var bounds = new Rect((ActualWidth - width) / 2, top, width, Math.Min(ActualHeight, text.Height + 12));
            drawingContext.DrawRoundedRectangle(ToBrush(settings.BackgroundColor), null, bounds, 4, 4);
        }
        Geometry geometry = text.BuildGeometry(new Point(12, top + 6));
        Pen? outline = settings.OutlineSize > 0
            ? new Pen(ToBrush(settings.OutlineColor), settings.OutlineSize * 0.7) { LineJoin = PenLineJoin.Round }
            : null;
        // Paint the outline behind the glyph fill. Stroking after the fill would
        // obscure thin glyphs in this deliberately scaled-down preview.
        if (outline is not null) drawingContext.DrawGeometry(null, outline, geometry);
        drawingContext.DrawGeometry(ToBrush(settings.TextColor), null, geometry);
    }

    private static Brush ToBrush(string hex) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
}
