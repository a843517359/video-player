using System.Globalization;
using System.IO;

namespace LocalPlayer.Playback;

/// <summary>Extracts local video previews in a separate, silent libmpv instance.</summary>
public sealed class ThumbnailService : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private readonly Func<string, FileInfo> _getFile;
    private ThumbnailDecoder? _decoder;
    private Task? _disposal;
    private volatile bool _disposed;

    public ThumbnailService() : this(static path => new FileInfo(path)) { }
    internal ThumbnailService(Func<string, FileInfo> getFile) => _getFile = getFile;

    public async Task<byte[]?> GetThumbnailAsync(string path, double seconds, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        seconds = Math.Max(0, Math.Round(seconds, 1));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _serial.WaitAsync(cancellation.Token).ConfigureAwait(false);
        try
        {
            // WaitAsync may complete inline on the Dispatcher. Even cached frames
            // need a freshness check, which can block on sleeping or remote disks.
            return await Task.Run(() => GetOrExtract(path, seconds, cancellation.Token), cancellation.Token).ConfigureAwait(false);
        }
        finally { _serial.Release(); }
    }

    private byte[]? GetOrExtract(string path, double seconds, CancellationToken cancellation)
    {
        try
        {
            var file = _getFile(path);
            if (!file.Exists)
            {
                CloseDecoder();
                return null;
            }
            var source = file.FullName + "|" + file.LastWriteTimeUtc.Ticks + "|" + file.Length;
            var key = source + "|" + seconds.ToString("F1", CultureInfo.InvariantCulture);
            if (_decoder?.Source != source) CloseDecoder();
            cancellation.ThrowIfCancellationRequested();
            if (_cache.TryGetValue(key, out var cached)) return cached;
            _decoder ??= new ThumbnailDecoder(source);
            var result = _decoder.Extract(file.FullName, seconds, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (result is null)
            {
                CloseDecoder();
                return null;
            }
            if (_cache.Count >= 48) _cache.Remove(_cache.Keys.First());
            _cache[key] = result;
            return result;
        }
        catch
        {
            // A cancelled seek can still have native events in flight. Never
            // give a later request the same instance after an interrupted read.
            CloseDecoder();
            throw;
        }
    }

    private void CloseDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
    }

    // Mouse leave and source changes release the decoder but retain small PNGs.
    // Join the same serial queue as reads so teardown cannot race a native call.
    internal void ReleaseSource() => _ = ReleaseSourceAsync();

    private async Task ReleaseSourceAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_decoder is not null) await Task.Run(CloseDecoder).ConfigureAwait(false);
            if (_disposed) _cache.Clear();
        }
        finally { _serial.Release(); }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        lock (_shutdown)
        {
            if (_disposal is null)
            {
                _disposed = true;
                _shutdown.Cancel();
                _disposal = ReleaseSourceAsync();
            }
            return new(_disposal);
        }
    }
}
