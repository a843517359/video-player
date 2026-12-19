using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace LocalPlayer.Controls;

public sealed class NativeVideoHost : HwndHost
{
    internal IOleDropTarget? RegisteredDropTarget { get; private set; }
    public event Action<string[]>? FilesDropped;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var handle = CreateWindowEx(0, "static", "LocalPlayer Video", 0x40000000 | 0x10000000 | 0x02000000 | 0x04000000,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        // Embedded mpv has a disabled child window. Explorer can hit this host
        // directly over both the rendered frame and its letterbox area.
        var target = new VideoDropTarget(paths => FilesDropped?.Invoke(paths));
        var result = RegisterDragDrop(handle, target);
        if (result == 0) RegisteredDropTarget = target;
        else System.Diagnostics.Trace.TraceWarning($"Video host drag-and-drop registration failed (0x{result:X8}).");
        return new HandleRef(this, handle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (RegisteredDropTarget is not null)
        {
            RevokeDragDrop(hwnd.Handle);
            RegisteredDropTarget = null;
        }
        DestroyWindow(hwnd.Handle);
    }

    [DllImport("ole32.dll")]
    private static extern int RegisterDragDrop(nint hwnd, IOleDropTarget target);
    [DllImport("ole32.dll")]
    private static extern int RevokeDragDrop(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
