using namespace System.Windows
using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging

# Run after editing PlayerMark.xaml. The generated icon is checked in so that
# normal builds and publishing never depend on a separate graphics tool.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$assets = Join-Path $PSScriptRoot '..\src\LocalPlayer\Assets'
$art = [Markup.XamlReader]::Parse((Get-Content (Join-Path $assets 'PlayerMark.xaml') -Raw -Encoding UTF8))
$sizes = 16, 20, 24, 28, 32, 36, 40, 48, 56, 60, 64, 72, 80, 96, 128, 256

function Export-IconFrame([int]$Size) {
    # Supersample the vector drawing to keep the small diagonal edges smooth.
    $canvas = [DrawingVisual]::new()
    $context = $canvas.RenderOpen()
    $padding = [Math]::Round($Size / 32)
    $side = $Size - 2 * $padding
    $context.DrawImage($art['PlayerMark'], [Rect]::new($padding, $padding, $side, $side))
    $context.Close()
    $bitmap = [RenderTargetBitmap]::new($Size * 4, $Size * 4, 384, 384, [PixelFormats]::Pbgra32)
    $bitmap.Render($canvas)
    $scaled = [TransformedBitmap]::new($bitmap, [ScaleTransform]::new(0.25, 0.25))
    $png = [PngBitmapEncoder]::new()
    $png.Frames.Add([BitmapFrame]::Create($scaled))
    $stream = [IO.MemoryStream]::new()
    try {
        $png.Save($stream)
        return ,$stream.ToArray()
    } finally { $stream.Dispose() }
}

# ICONDIR and one 16-byte ICONDIRENTRY per 32-bit PNG frame.
$frames = foreach ($size in $sizes) { Export-IconFrame $size }
$output = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($output)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dimension = [byte]($sizes[$i] % 256) # 0 encodes 256 pixels.
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frames[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
    [IO.File]::WriteAllBytes((Join-Path $assets 'LocalPlayer.ico'), $output.ToArray())
} finally {
    $writer.Dispose()
    $output.Dispose()
}
