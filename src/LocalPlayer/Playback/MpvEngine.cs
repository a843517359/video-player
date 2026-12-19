using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LocalPlayer.Playback;

/// <summary>
/// Owns one libmpv handle and the only thread allowed to wait for its events.
/// Commands and state transitions share Gate. The blocking wait and worker join
/// must stay outside it so Dispose can wake a sleeping worker.
/// </summary>
internal sealed class MpvEngine(Action onRelease) : IPlaybackControls, IDisposable, IAsyncDisposable
{
    private MpvNative? _native;
    private IntPtr _handle;
    private Thread? _worker;
    private volatile bool _stopping;

    internal object Gate { get; } = new();
    internal bool Initialized { get; private set; }
    internal bool Disposed { get; private set; }
    internal bool Stopping => _stopping;
    internal MpvNative Native => _native ?? throw new InvalidOperationException("播放内核尚未初始化。");
    internal string? ClientName => Marshal.PtrToStringUTF8(Native.ClientName(_handle));

    internal void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        if (!Initialized) throw new InvalidOperationException("播放内核尚未初始化。");
    }

    // Configure options before mpv_initialize, then register observers before
    // the first wait. A failed setup leaves the same engine available for retry.
    internal void Initialize(Action configure, Action observe, ThreadStart? consume = null)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (Initialized) return;
            _native = MpvNative.Load();
            try
            {
                _handle = Native.Create();
                if (_handle == IntPtr.Zero) throw new InvalidOperationException("创建 libmpv 播放实例失败。");
                configure();
                Check(Native.Initialize(_handle), "初始化播放内核");
                observe();
                Initialized = true;
                if (consume is not null) StartWorker(consume);
            }
            catch
            {
                Release();
                throw;
            }
        }
    }

    internal void StartWorker(ThreadStart consume)
    {
        lock (Gate)
        {
            EnsureInitialized();
            if (_worker is not null) throw new InvalidOperationException("播放事件线程已启动。");
            var thread = new Thread(() =>
            {
                try { consume(); }
                finally { lock (Gate) Release(); }
            }) { IsBackground = true, Name = "LocalPlayer libmpv events" };
            thread.Start();
            _worker = thread;
        }
    }

    // Event data belongs to mpv only until the next call on this worker.
    internal MpvEvent WaitEvent() => Marshal.PtrToStructure<MpvEvent>(Native.WaitEvent(_handle, 0.1));

    internal void ObserveProperty(ulong observer, string property, int format, string operation) =>
        Check(Native.ObserveProperty(_handle, observer, property, format), operation);

    internal int RequestLogMessages(string level) => Native.RequestLogMessages(_handle, level);
    internal string DescribeError(int code) => Native.DescribeError(code);

    public void CommandCore(params string[] arguments)
    {
        using var args = new MpvCommandArguments(arguments);
        Check(Native.Command(_handle, args.Pointer), $"执行 {arguments[0]}");
    }

    internal void SetOption(string name, string value) =>
        Check(Native.SetOptionString(_handle, name, value), $"设置 {name}");

    internal void SetOptionalOption(string name, string value)
    {
        var result = Native.SetOptionString(_handle, name, value);
        // Builds without Lua omit these script options entirely.
        if (result != -5) // MPV_ERROR_OPTION_NOT_FOUND
            Check(result, $"设置 {name}");
    }

    public void SetProperty(string name, string value) =>
        Check(Native.SetPropertyString(_handle, name, value), $"设置 {name}");

    private void Check(int result, string operation)
    {
        if (result < 0)
            throw new InvalidOperationException($"{operation}失败：{Native.DescribeError(result)}（{result}）");
    }

    public string? ReadString(string property)
    {
        var pointer = Native.GetPropertyString(_handle, property);
        if (pointer == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { Native.Free(pointer); }
    }

    public double ReadNumber(string property, double fallback = 0) =>
        double.TryParse(ReadString(property), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) ? value : fallback;

    public JsonDocument? ReadJson(string property)
    {
        var value = ReadString(property);
        if (string.IsNullOrEmpty(value)) return null;
        try { return JsonDocument.Parse(value); }
        catch (JsonException) { return null; }
    }

    public long ReadPlayingEntryId()
    {
        // Read the single node atomically in the core. playlist-pos is the next
        // requested item during replace; only the 'playing' flag identifies the
        // media whose time/tracks are currently exposed by the core.
        using var playlist = ReadJson("playlist");
        if (playlist?.RootElement.ValueKind != JsonValueKind.Array) return -1;
        foreach (var item in playlist.RootElement.EnumerateArray())
            if (item.TryGetProperty("playing", out var playing) && playing.ValueKind == JsonValueKind.True &&
                item.TryGetProperty("id", out var id) && id.TryGetInt64(out var entry)) return entry;
        return -1;
    }

    internal long LoadFileWithEntryId(string path)
    {
        // The command result identifies the playlist entry created by this exact
        // request. Reading path/playlist-pos afterwards cannot identify an event
        // already queued for an older file, especially when reopening one path.
        // https://github.com/mpv-player/mpv/blob/e471496c56/player/command.c#L6506
        MpvNode result = default;
        try
        {
            using var args = new MpvCommandArguments("loadfile", path, "replace");
            Check(Native.CommandResult(_handle, args.Pointer, out result), "打开视频");
            if (result.Format == 8 && result.Pointer != IntPtr.Zero)
            {
                var map = Marshal.PtrToStructure<MpvNodeList>(result.Pointer);
                for (var index = 0; index < map.Count; index++)
                {
                    if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(map.Keys, index * IntPtr.Size)) != "playlist_entry_id") continue;
                    var value = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(map.Values, index * Marshal.SizeOf<MpvNode>()));
                    if (value.Format == 4 && value.Integer >= 0) return value.Integer;
                }
            }
            throw new InvalidOperationException("播放内核未返回播放会话标识，请使用程序附带的 libmpv。");
        }
        finally { Native.FreeNode(ref result); }
    }

    public ValueTask DisposeAsync() => new(Task.Run(Dispose));

    public void Dispose()
    {
        Thread? worker;
        lock (Gate)
        {
            worker = _worker;
            if (!Disposed)
            {
                Disposed = true;
                Initialized = false;
                _stopping = true;
                if (worker is null) Release();
                else Native.Wakeup(_handle);
            }
        }
        // A subscriber is allowed to initiate shutdown on the worker itself.
        if (worker is not null && worker != Thread.CurrentThread) worker.Join();
    }

    private void Release()
    {
        Initialized = false;
        _worker = null;
        try
        {
            if (_handle != IntPtr.Zero) Native.TerminateDestroy(_handle);
        }
        finally
        {
            _handle = IntPtr.Zero;
            _native?.Dispose();
            _native = null;
            onRelease();
        }
    }
}
