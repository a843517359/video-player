using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LocalPlayer.Playback;

/// <summary>Extracts local video previews in a separate, silent libmpv instance.</summary>
public sealed class ThumbnailService : IDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public async Task<byte[]?> GetThumbnailAsync(string path, double seconds, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) return null;
        seconds = Math.Max(0, Math.Round(seconds, 1));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _serial.WaitAsync(cancellation.Token).ConfigureAwait(false);
        try
        {
            var key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" + seconds.ToString("F1", CultureInfo.InvariantCulture);
            if (_cache.TryGetValue(key, out var cached)) return cached;
            var result = await Task.Run(() => Extract(path, seconds, cancellation.Token), cancellation.Token).ConfigureAwait(false);
            if (result is not null)
            {
                if (_cache.Count >= 48) _cache.Remove(_cache.Keys.First());
                _cache[key] = result;
            }
            return result;
        }
        finally { _serial.Release(); }
    }

    private static byte[]? Extract(string path, double seconds, CancellationToken cancellation)
    {
        using var native = MpvNative.Load();
        var handle = native.Create();
        if (handle == IntPtr.Zero) return null;
        try
        {
            void Option(string name, string value)
            {
                var error = native.SetOptionString(handle, name, value);
                if (error < 0) throw new InvalidOperationException(native.DescribeError(error));
            }
            Option("config", "no");
            Option("load-scripts", "no");
            Option("terminal", "no");
            Option("vo", "null");
            Option("ao", "null");
            Option("audio", "no");
            Option("sub-auto", "no");
            Option("sid", "no");
            Option("hwdec", "no");
            Option("pause", "yes");
            Option("start", seconds.ToString("R", CultureInfo.InvariantCulture));
            Option("resume-playback", "no");
            Option("vf", "lavfi=[scale=320:180:force_original_aspect_ratio=decrease]");
            if (native.Initialize(handle) < 0) return null;
            using (var arguments = new NativeArguments("loadfile", path, "replace"))
                if (native.Command(handle, arguments.Pointer) < 0) return null;

            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(8))
            {
                cancellation.ThrowIfCancellationRequested();
                var message = Marshal.PtrToStructure<MpvEvent>(native.WaitEvent(handle, 0.05));
                if (message.EventId == 7) return null;
                if (message.EventId != 21) continue; // First decoded paused frame is ready.
                using var arguments = new NativeArguments("screenshot-raw", "video", "bgra");
                var error = native.CommandResult(handle, arguments.Pointer, out var result);
                if (error < 0) return null;
                try { return EncodePng(result); }
                finally { native.FreeNode(ref result); }
            }
            return null;
        }
        catch (InvalidOperationException) { return null; }
        finally { native.TerminateDestroy(handle); }
    }

    private static byte[]? EncodePng(MpvNode result)
    {
        if (result.Format != 8 || result.Pointer == IntPtr.Zero) return null;
        var map = Marshal.PtrToStructure<MpvNodeList>(result.Pointer);
        var fields = new Dictionary<string, MpvNode>(StringComparer.Ordinal);
        for (var i = 0; i < map.Count; i++)
        {
            var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(map.Keys, i * IntPtr.Size));
            if (name is not null) fields[name] = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(map.Values, i * 16));
        }
        if (!fields.TryGetValue("w", out var widthNode) || !fields.TryGetValue("h", out var heightNode) ||
            !fields.TryGetValue("stride", out var strideNode) || !fields.TryGetValue("data", out var dataNode) || dataNode.Format != 9) return null;
        var width = checked((int)widthNode.Integer);
        var height = checked((int)heightNode.Integer);
        var stride = checked((int)strideNode.Integer);
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || Math.Abs((long)stride) < width * 4L) return null;
        var data = Marshal.PtrToStructure<MpvByteArray>(dataNode.Pointer);
        var pixels = new byte[checked(width * height * 4)];
        for (var y = 0; y < height; y++) Marshal.Copy(IntPtr.Add(data.Data, checked(y * stride)), pixels, y * width * 4, width * 4);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        // In-flight work owns its native instance and releases it in finally.
    }

    private sealed class NativeArguments : IDisposable
    {
        private readonly IntPtr[] _strings;
        internal IntPtr Pointer { get; }
        internal NativeArguments(params string[] values)
        {
            _strings = values.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
            Pointer = Marshal.AllocHGlobal((values.Length + 1) * IntPtr.Size);
            for (var i = 0; i < _strings.Length; i++) Marshal.WriteIntPtr(Pointer, i * IntPtr.Size, _strings[i]);
            Marshal.WriteIntPtr(Pointer, values.Length * IntPtr.Size, IntPtr.Zero);
        }
        public void Dispose()
        {
            foreach (var value in _strings) Marshal.FreeCoTaskMem(value);
            Marshal.FreeHGlobal(Pointer);
        }
    }
}
