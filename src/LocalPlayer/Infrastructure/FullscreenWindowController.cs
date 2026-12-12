using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace LocalPlayer.Infrastructure;

/// <summary>
/// Covers the current monitor with a normal, borderless window. Geometry stays
/// in native physical pixels; WPF's PerMonitorV2 support owns DIP/layout scaling.
/// Call from the window dispatcher after the window has been shown.
/// </summary>
public sealed class FullscreenWindowController : IDisposable
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int WmWindowPosChanged = 0x0047;
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;
    private static readonly nint HwndTop = 0;
    private static readonly nint HwndTopmost = -1;
    private static readonly nint HwndNoTopmost = -2;

    private readonly Window _window;
    private HwndSource? _source;
    private nint _handle;
    private SavedWindowState? _saved;
    private bool _applyingBounds;
    private bool _repositionPending;
    private bool _closed;
    private int _generation;

    public FullscreenWindowController(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.Dispatcher.VerifyAccess();
        _window.Closed += OnClosed;
    }

    public bool IsFullscreen { get; private set; }

    public void Enter()
    {
        _window.Dispatcher.VerifyAccess();
        if (_closed)
            throw new InvalidOperationException("The window has already closed.");
        if (IsFullscreen)
            return;

        _handle = new WindowInteropHelper(_window).Handle;
        if (_handle == 0 || !_window.IsVisible)
            throw new InvalidOperationException("Show the window before entering fullscreen.");

        nint monitor = MonitorFromWindow(_handle, MonitorDefaultToNearest);
        MonitorInfo monitorInfo = ReadMonitor(monitor);
        WindowPlacement placement = new() { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(_handle, ref placement))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not save the window position.");

        _saved = new(_window.WindowStyle, _window.ResizeMode, _window.WindowState,
            _window.RestoreBounds, _window.Topmost, _window.MinWidth, _window.MinHeight,
            _window.MaxWidth, _window.MaxHeight, _window.SizeToContent, placement);
        AttachHook();
        IsFullscreen = true;
        ++_generation;
        try
        {
            _applyingBounds = true;
            // Maximized windows use the work area. Fullscreen deliberately uses
            // WindowState.Normal plus rcMonitor, including every taskbar edge.
            _window.SetCurrentValue(Window.WindowStateProperty, WindowState.Normal);
            _window.SetCurrentValue(Window.SizeToContentProperty, SizeToContent.Manual);
            _window.SetCurrentValue(FrameworkElement.MinWidthProperty, 0d);
            _window.SetCurrentValue(FrameworkElement.MinHeightProperty, 0d);
            _window.SetCurrentValue(FrameworkElement.MaxWidthProperty, double.PositiveInfinity);
            _window.SetCurrentValue(FrameworkElement.MaxHeightProperty, double.PositiveInfinity);
            _window.SetCurrentValue(Window.WindowStyleProperty, WindowStyle.None);
            _window.SetCurrentValue(Window.ResizeModeProperty, ResizeMode.NoResize);
            SetMonitorBounds(monitorInfo.Monitor, raiseInZOrder: true);
            MarkShellFullscreen(true);
        }
        catch
        {
            // An unsuccessful transition must not leave the window borderless.
            try { Exit(); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            throw;
        }
        finally
        {
            _applyingBounds = false;
        }
        QueueReposition();
    }

    public void Exit()
    {
        _window.Dispatcher.VerifyAccess();
        if (!IsFullscreen || _saved is not { } saved)
            return;

        IsFullscreen = false;
        ++_generation;
        _repositionPending = false;
        _saved = null;
        MarkShellFullscreen(false);
        if (_closed || _handle == 0 || !IsWindow(_handle))
            return;

        _applyingBounds = true;
        try
        {
            _window.SetCurrentValue(Window.WindowStateProperty, WindowState.Normal);
            _window.SetCurrentValue(Window.WindowStyleProperty, saved.Style);
            _window.SetCurrentValue(Window.ResizeModeProperty, saved.ResizeMode);
            _window.SetCurrentValue(FrameworkElement.MaxWidthProperty, saved.MaxWidth);
            _window.SetCurrentValue(FrameworkElement.MaxHeightProperty, saved.MaxHeight);
            _window.SetCurrentValue(FrameworkElement.MinWidthProperty, saved.MinWidth);
            _window.SetCurrentValue(FrameworkElement.MinHeightProperty, saved.MinHeight);
            _window.SetCurrentValue(Window.TopmostProperty, saved.Topmost);

            // Keep WPF's normal restore geometry as well as the native placement.
            // WINDOWPLACEMENT preserves the original workspace coordinates, so
            // it must not be passed to SetWindowPos as screen coordinates.
            if (!saved.RestoreBounds.IsEmpty && saved.RestoreBounds.Width > 0 && saved.RestoreBounds.Height > 0)
            {
                _window.SetCurrentValue(Window.LeftProperty, saved.RestoreBounds.Left);
                _window.SetCurrentValue(Window.TopProperty, saved.RestoreBounds.Top);
                _window.SetCurrentValue(FrameworkElement.WidthProperty, saved.RestoreBounds.Width);
                _window.SetCurrentValue(FrameworkElement.HeightProperty, saved.RestoreBounds.Height);
            }
            _window.SetCurrentValue(Window.SizeToContentProperty, saved.SizeToContent);
            _window.SetCurrentValue(Window.WindowStateProperty, saved.State);

            WindowPlacement placement = saved.Placement;
            // SW_SHOWNOACTIVATE / SW_SHOWMINNOACTIVE preserve focus when normal
            // or minimized. A maximized window restores its saved show state.
            placement.ShowCommand = saved.State switch
            {
                WindowState.Maximized => 3,
                WindowState.Minimized => 7,
                _ => 4,
            };
            if (!SetWindowPlacement(_handle, ref placement))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not restore the window position.");

            if (!SetWindowPos(_handle, saved.Topmost ? HwndTopmost : HwndNoTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged | SwpNoOwnerZOrder))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not restore the window frame.");
        }
        finally
        {
            _applyingBounds = false;
        }
    }

    /// <summary>Detaches without restoring or activating a window that is closing.</summary>
    public void Dispose()
    {
        _window.Dispatcher.VerifyAccess();
        if (_closed)
            return;
        MarkShellFullscreen(false);
        _closed = true;
        IsFullscreen = false;
        ++_generation;
        _saved = null;
        _repositionPending = false;
        _window.Closed -= OnClosed;
        try { _source?.RemoveHook(WindowProc); }
        catch (ObjectDisposedException) { }
        _source = null;
        _handle = 0;
    }

    private void AttachHook()
    {
        if (_source is not null)
            return;
        _source = HwndSource.FromHwnd(_handle)
            ?? throw new InvalidOperationException("The window has no native WPF source.");
        _source.AddHook(WindowProc);
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (IsFullscreen && !_applyingBounds &&
            message is WmDpiChanged or WmDisplayChange or WmWindowPosChanged)
            QueueReposition();

        // In particular, do not mark WM_DPICHANGED handled: WPF must update its
        // rendering scale before we reapply the physical monitor rectangle.
        return 0;
    }

    private void QueueReposition()
    {
        if (!IsFullscreen || _closed || _repositionPending || _window.Dispatcher.HasShutdownStarted)
            return;
        _repositionPending = true;
        int generation = _generation;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (generation != _generation)
                return;
            _repositionPending = false;
            if (!IsFullscreen || _closed || _handle == 0 || !IsWindow(_handle) || IsIconic(_handle))
                return;

            // Resolving the monitor after WPF processes WM_DPICHANGED also
            // supports Win+Shift+Arrow and displays with negative origins.
            nint monitor = MonitorFromWindow(_handle, MonitorDefaultToNearest);
            if (!TryReadMonitor(monitor, out MonitorInfo info))
                return;
            _applyingBounds = true;
            try
            {
                if (_window.WindowState == WindowState.Maximized)
                    _window.SetCurrentValue(Window.WindowStateProperty, WindowState.Normal);
                if (!GetWindowRect(_handle, out NativeRect current) || !current.Equals(info.Monitor))
                    SetMonitorBounds(info.Monitor, raiseInZOrder: false);
            }
            catch (Win32Exception)
            {
                // A monitor can disappear between GetMonitorInfo and positioning;
                // a later display/position notification will retry.
            }
            finally
            {
                _applyingBounds = false;
            }
        }));
    }

    private void SetMonitorBounds(NativeRect bounds, bool raiseInZOrder)
    {
        // Both rcMonitor and this API use physical pixels in PerMonitorV2. Do
        // not divide a secondary monitor's origin by its DPI scale: that shifts
        // the window to the wrong monitor on mixed-DPI desktops.
        uint flags = SwpNoActivate | SwpFrameChanged | SwpNoOwnerZOrder;
        if (!raiseInZOrder)
            flags |= SwpNoZOrder;
        if (!SetWindowPos(_handle, HwndTop, bounds.Left, bounds.Top,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, flags))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not cover the current monitor.");
    }

    private static MonitorInfo ReadMonitor(nint monitor) => TryReadMonitor(monitor, out MonitorInfo info)
        ? info
        : throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the current monitor.");

    private static bool TryReadMonitor(nint monitor, out MonitorInfo info)
    {
        info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != 0 && GetMonitorInfo(monitor, ref info)
            && info.Monitor.Right > info.Monitor.Left && info.Monitor.Bottom > info.Monitor.Top;
    }

    private void MarkShellFullscreen(bool fullscreen)
    {
        if (_handle == 0 || !IsWindow(_handle))
            return;
        ITaskbarList2? taskbar = null;
        try
        {
            taskbar = (ITaskbarList2)new TaskbarList();
            taskbar.HrInit();
            // Lets the shell lower its taskbar while this window is active,
            // without keeping the player above other apps via Topmost=true.
            taskbar.MarkFullscreenWindow(_handle, fullscreen);
        }
        catch (COMException)
        {
            // Explorer may be restarting or absent; physical fullscreen still works.
        }
        finally
        {
            if (taskbar is not null)
                Marshal.ReleaseComObject(taskbar);
        }
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        // Never call Exit here: restoring/raising a closing window can steal
        // focus or flash its old frame. Only detach callbacks and shell state.
        Dispose();
    }

    private sealed record SavedWindowState(WindowStyle Style, ResizeMode ResizeMode, WindowState State,
        Rect RestoreBounds, bool Topmost, double MinWidth, double MinHeight,
        double MaxWidth, double MaxHeight, SizeToContent SizeToContent, WindowPlacement Placement);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCommand;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    private class TaskbarList { }

    [ComImport, Guid("602D4995-B13A-429B-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        void HrInit();
        void AddTab(nint window);
        void DeleteTab(nint window);
        void ActivateTab(nint window);
        void SetActiveAlt(nint window);
        void MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }
}
