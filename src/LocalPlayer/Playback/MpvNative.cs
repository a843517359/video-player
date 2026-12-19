using System.Reflection;
using System.IO;
using System.Runtime.InteropServices;

namespace LocalPlayer.Playback;

// ABI declarations are taken from mpv v0.41.0 include/mpv/client.h.
// https://github.com/mpv-player/mpv/blob/v0.41.0/include/mpv/client.h
internal sealed class MpvNative : IDisposable
{
    private IntPtr _library;

    internal readonly CreateDelegate Create;
    internal readonly ClientNameDelegate ClientName;
    internal readonly InitializeDelegate Initialize;
    internal readonly TerminateDestroyDelegate TerminateDestroy;
    internal readonly SetOptionStringDelegate SetOptionString;
    internal readonly SetPropertyStringDelegate SetPropertyString;
    internal readonly GetPropertyStringDelegate GetPropertyString;
    internal readonly CommandDelegate Command;
    internal readonly CommandResultDelegate CommandResult;
    internal readonly FreeNodeDelegate FreeNode;
    internal readonly ObservePropertyDelegate ObserveProperty;
    internal readonly RequestLogMessagesDelegate RequestLogMessages;
    internal readonly WaitEventDelegate WaitEvent;
    internal readonly WakeupDelegate Wakeup;
    internal readonly FreeDelegate Free;
    internal readonly ErrorStringDelegate ErrorString;

    private MpvNative(IntPtr library)
    {
        _library = library;
        try
        {
            // Windows unsigned long is 32 bits, including in an x64 process.
            var version = Get<ClientApiVersionDelegate>("mpv_client_api_version")();
            if ((version >> 16) != 2)
                throw new NotSupportedException("需要 libmpv 2.x 客户端 API，请安装新版 x64 libmpv。");

            Create = Get<CreateDelegate>("mpv_create");
            ClientName = Get<ClientNameDelegate>("mpv_client_name");
            Initialize = Get<InitializeDelegate>("mpv_initialize");
            TerminateDestroy = Get<TerminateDestroyDelegate>("mpv_terminate_destroy");
            SetOptionString = Get<SetOptionStringDelegate>("mpv_set_option_string");
            SetPropertyString = Get<SetPropertyStringDelegate>("mpv_set_property_string");
            GetPropertyString = Get<GetPropertyStringDelegate>("mpv_get_property_string");
            Command = Get<CommandDelegate>("mpv_command");
            CommandResult = Get<CommandResultDelegate>("mpv_command_ret");
            FreeNode = Get<FreeNodeDelegate>("mpv_free_node_contents");
            ObserveProperty = Get<ObservePropertyDelegate>("mpv_observe_property");
            RequestLogMessages = Get<RequestLogMessagesDelegate>("mpv_request_log_messages");
            WaitEvent = Get<WaitEventDelegate>("mpv_wait_event");
            Wakeup = Get<WakeupDelegate>("mpv_wakeup");
            Free = Get<FreeDelegate>("mpv_free");
            ErrorString = Get<ErrorStringDelegate>("mpv_error_string");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static MpvNative Load()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("播放器需要 Windows x64 运行环境。");

        var candidates = new List<string>();
        var overridePath = Environment.GetEnvironmentVariable("LOCALPLAYER_MPV_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            overridePath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(overridePath.Trim().Trim('"')));
            if (Directory.Exists(overridePath))
                AddNames(candidates, overridePath);
            else
                candidates.Add(overridePath);
        }

        AddNames(candidates, Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"));
        AddNames(candidates, AppContext.BaseDirectory);

        Exception? lastError = null;
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate))
                continue;

            try
            {
                return new MpvNative(NativeLibrary.Load(candidate));
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or NotSupportedException)
            {
                lastError = ex;
            }
        }

        // Search trusted application/system locations, not the current media directory.
        foreach (var name in new[] { "mpv-2.dll", "libmpv-2.dll" })
        {
            if (!NativeLibrary.TryLoad(name, Assembly.GetExecutingAssembly(),
                    DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories,
                    out var library))
                continue;
            try
            {
                return new MpvNative(library);
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or NotSupportedException)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            "无法加载 x64 libmpv 播放内核。请将 mpv-2.dll（或 libmpv-2.dll）及其依赖放入程序目录下的 runtimes\\win-x64\\native，" +
            "也可以通过 LOCALPLAYER_MPV_PATH 指定 DLL 路径。若文件已存在，请检查是否为 x64 版本、依赖是否完整。",
            lastError);
    }

    private static void AddNames(List<string> paths, string directory)
    {
        paths.Add(Path.Combine(directory, "mpv-2.dll"));
        paths.Add(Path.Combine(directory, "libmpv-2.dll"));
    }

    private T Get<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

    internal string DescribeError(int code) =>
        Marshal.PtrToStringUTF8(ErrorString(code)) ?? $"libmpv 错误 {code}";

    public void Dispose()
    {
        var library = Interlocked.Exchange(ref _library, IntPtr.Zero);
        if (library != IntPtr.Zero)
            NativeLibrary.Free(library);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ClientApiVersionDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr CreateDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr ClientNameDelegate(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int InitializeDelegate(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void TerminateDestroyDelegate(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int SetOptionStringDelegate(IntPtr context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int SetPropertyStringDelegate(IntPtr context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr GetPropertyStringDelegate(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int CommandDelegate(IntPtr context, IntPtr arguments);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int CommandResultDelegate(IntPtr context, IntPtr arguments, out MpvNode result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FreeNodeDelegate(ref MpvNode node);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ObservePropertyDelegate(IntPtr context, ulong replyUserdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int RequestLogMessagesDelegate(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string level);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr WaitEventDelegate(IntPtr context, double timeout);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void WakeupDelegate(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FreeDelegate(IntPtr memory);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr ErrorStringDelegate(int error);
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    internal int EventId;
    internal int Error;
    internal ulong ReplyUserdata;
    internal IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEndFileEvent
{
    internal int Reason;
    internal int Error;
    internal long PlaylistEntryId;
    internal long PlaylistInsertId;
    internal int PlaylistInsertCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvStartFileEvent
{
    internal long PlaylistEntryId;
}

// client.h: int num_args; const char **args. Default packing inserts four
// bytes of padding before the pointer in an x64 process (16 bytes total).
[StructLayout(LayoutKind.Sequential)]
internal struct MpvClientMessageEvent
{
    internal int ArgumentCount;
    internal IntPtr Arguments;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvPropertyEvent
{
    internal IntPtr Name;
    internal int Format;
    internal IntPtr Data;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct MpvNode
{
    [FieldOffset(0)] internal IntPtr Pointer;
    [FieldOffset(0)] internal long Integer;
    [FieldOffset(8)] internal int Format;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvNodeList
{
    internal int Count;
    internal IntPtr Values;
    internal IntPtr Keys;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvByteArray
{
    internal IntPtr Data;
    internal UIntPtr Size;
}
