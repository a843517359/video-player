using LocalPlayer.Infrastructure;

namespace LocalPlayer.Controllers;

internal readonly record struct WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized)
{
    public bool IsValid => double.IsFinite(Left) && double.IsFinite(Top) &&
        double.IsFinite(Width) && Width > 0 && double.IsFinite(Height) && Height > 0;
}

/// <summary>Normal bounds and the sidebar preference survive compact and fullscreen transitions.</summary>
internal sealed class WindowModeController(WindowPreferences options)
{
    private WindowPlacement? _beforeCompact;

    public bool ShowSidebar => !options.Compact && !options.SidebarHidden;
    public bool ToggleTopmost() => options.AlwaysOnTop = !options.AlwaysOnTop;

    public (double Width, double Height)? StartupSize =>
        options.Width is >= 940 and <= 12000 && options.Height is >= 650 and <= 12000
            ? (options.Width.Value, options.Height.Value) : null;

    public (double Left, double Top)? StartupPosition(double left, double top, double width, double height) =>
        options.Left is { } x && options.Top is { } y && double.IsFinite(x) && double.IsFinite(y) &&
        x >= left && y >= top && x < left + width - 100 && y < top + height - 80 ? (x, y) : null;

    public void Remember(WindowPlacement current, bool fullscreen)
    {
        if (fullscreen) return;
        if ((options.Compact ? _beforeCompact : current) is not { IsValid: true } normal) return;
        options.Left = normal.Left;
        options.Top = normal.Top;
        options.Width = normal.Width;
        options.Height = normal.Height;
        options.Maximized = normal.Maximized;
    }

    public void EnterCompact(WindowPlacement current)
    {
        // Also called at startup with Compact already true in saved preferences.
        _beforeCompact ??= current;
        options.Compact = true;
    }

    public WindowPlacement? ExitCompact()
    {
        var normal = _beforeCompact;
        _beforeCompact = null;
        options.Compact = false;
        return normal;
    }

    public WindowPlacement? ToggleSidebar()
    {
        options.SidebarHidden = !options.SidebarHidden;
        return options.Compact ? ExitCompact() : null;
    }
}
