using System.Runtime.InteropServices;

namespace LocalPlayer.Playback;

// mpv_command and mpv_command_ret expect a null-terminated char**. Pass
// filenames as individual UTF-8 strings, never input.conf command text.
internal sealed class MpvCommandArguments : IDisposable
{
    private readonly IntPtr[] _strings;
    internal IntPtr Pointer { get; private set; }

    internal MpvCommandArguments(params string[] arguments)
    {
        _strings = new IntPtr[arguments.Length];
        Pointer = Marshal.AllocHGlobal(checked((arguments.Length + 1) * IntPtr.Size));
        try
        {
            for (var i = 0; i < arguments.Length; i++)
            {
                if (arguments[i].Contains('\0'))
                    throw new ArgumentException("命令参数不能包含空字符。", nameof(arguments));
                _strings[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);
                Marshal.WriteIntPtr(Pointer, i * IntPtr.Size, _strings[i]);
            }
            Marshal.WriteIntPtr(Pointer, arguments.Length * IntPtr.Size, IntPtr.Zero);
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Pointer == IntPtr.Zero) return;
        foreach (var value in _strings)
            if (value != IntPtr.Zero) Marshal.FreeCoTaskMem(value);
        Marshal.FreeHGlobal(Pointer);
        Pointer = IntPtr.Zero;
    }
}
