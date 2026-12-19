using System.IO;

namespace LocalPlayer.Infrastructure;

internal enum LogLevel { Warning, Error }

/// <summary>One bounded background writer per player. No file I/O on the dispatcher.</summary>
internal sealed class SessionLog(string directory)
{
    private const int Capacity = 256;
    internal const int MaxBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly Queue<string> _messages = new();
    private readonly string _path = Path.Combine(directory, "session.log");
    private Task? _writer;

    public void Write(LogLevel level, string module, string message)
    {
        lock (_gate)
        {
            if (_messages.Count == Capacity) _messages.Dequeue();
            _messages.Enqueue($"{DateTimeOffset.Now:O} [{level}] [{module}] {message}{Environment.NewLine}");
            _writer ??= Task.Run(Drain);
        }
    }

    public Task FlushAsync()
    {
        lock (_gate) return _writer ?? Task.CompletedTask;
    }

    private void Drain()
    {
        while (true)
        {
            string text;
            lock (_gate)
            {
                if (_messages.Count == 0) { _writer = null; return; }
                text = string.Concat(_messages);
                _messages.Clear();
            }
            try
            {
                Directory.CreateDirectory(directory);
                if (new FileInfo(_path) is { Exists: true, Length: >= MaxBytes })
                    File.Move(_path, _path + ".1", overwrite: true);
                File.AppendAllText(_path, text);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
        }
    }
}
