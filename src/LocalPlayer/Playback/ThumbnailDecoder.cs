using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LocalPlayer.Playback;

// Single owner: ThumbnailService holds its serial lease through every native call.
internal sealed class ThumbnailDecoder : IDisposable
{
    private readonly MpvNative _native = MpvNative.Load();
    private IntPtr _handle;
    private bool _loaded;
    internal string Source { get; }

    internal ThumbnailDecoder(string source)
    {
        Source = source;
        try
        {
            _handle = _native.Create();
            if (_handle == IntPtr.Zero) throw new InvalidOperationException("创建预览播放实例失败。");
            void Option(string name, string value)
            {
                var error = _native.SetOptionString(_handle, name, value);
                if (error < 0) throw new InvalidOperationException(_native.DescribeError(error));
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
            Option("resume-playback", "no");
            Option("vf", "lavfi=[scale=320:180:force_original_aspect_ratio=decrease]");
            if (_native.Initialize(_handle) < 0) throw new InvalidOperationException("初始化预览播放实例失败。");
        }
        catch { Dispose(); throw; }
    }

    internal byte[]? Extract(string path, double seconds, CancellationToken cancellation)
    {
        var time = seconds.ToString("R", CultureInfo.InvariantCulture);
        var timeout = Stopwatch.StartNew();
        if (!_loaded)
        {
            if (_native.SetPropertyString(_handle, "start", time) < 0) return null;
            using var load = new MpvCommandArguments("loadfile", path, "replace");
            if (_native.Command(_handle, load.Pointer) < 0) return null;
        }
        else
        {
            // Drop any notifications left by the last completed screenshot.
            while (WaitEvent(0) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                if (timeout.Elapsed.TotalSeconds >= 8) return null;
            }
            using var seek = new MpvCommandArguments("seek", time, "absolute+exact");
            if (_native.Command(_handle, seek.Pointer) < 0) return null;
        }

        var started = false;
        while (timeout.Elapsed.TotalSeconds < 8)
        {
            cancellation.ThrowIfCancellationRequested();
            var message = WaitEvent(0.05);
            if (message is 1 or 7 or 24) return null; // Shutdown, EOF or queue overflow.
            if (message == (_loaded ? 20 : 8)) started = true; // SEEK or FILE_LOADED.
            if (message != 21 || !started) continue; // PLAYBACK_RESTART after this request.
            if (!TryReadNumber("time-pos", out var position)) return null;
            var tolerance = TryReadNumber("container-fps", out var fps) && fps > 0 ? Math.Max(.1, 1 / fps) : .1;
            if (Math.Abs(position - seconds) > tolerance) return null;
            using var shot = new MpvCommandArguments("screenshot-raw", "video", "bgra");
            if (_native.CommandResult(_handle, shot.Pointer, out var result) < 0) return null;
            try
            {
                _loaded = true;
                return EncodePng(result);
            }
            finally { _native.FreeNode(ref result); }
        }
        return null;
    }

    private int WaitEvent(double seconds) => Marshal.PtrToStructure<MpvEvent>(_native.WaitEvent(_handle, seconds)).EventId;

    private bool TryReadNumber(string name, out double value)
    {
        var data = _native.GetPropertyString(_handle, name);
        try { return double.TryParse(Marshal.PtrToStringUTF8(data), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value); }
        finally { if (data != IntPtr.Zero) _native.Free(data); }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero) _native.TerminateDestroy(handle);
        _native.Dispose();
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
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || stride < width * 4 || dataNode.Pointer == IntPtr.Zero) return null;
        var data = Marshal.PtrToStructure<MpvByteArray>(dataNode.Pointer);
        if (data.Data == IntPtr.Zero || data.Size.ToUInt64() < (ulong)((height - 1L) * stride + width * 4L)) return null;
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
}
