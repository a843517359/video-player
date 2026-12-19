using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LocalPlayer.Infrastructure;

// Created and disposed on the application dispatcher, which also owns the mutex.
internal sealed class PlayerInstance : IDisposable
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private const int MaxRequestBytes = 1024 * 1024;
    private readonly string _name;
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();
    private bool _primary;

    public PlayerInstance()
    {
        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var profile = Path.TrimEndingDirectorySeparator(PreferencesStore.ResolveDataDirectory()).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile)));
        _name = $"LocalPlayer.{user.User}.{process.SessionId}.{hash}";
        _mutex = new Mutex(false, @"Local\" + _name);
    }

    public async Task<bool> StartOrForwardAsync(string[] paths)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try { _primary = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { _primary = true; }
            if (_primary) return true;

            using var client = new NamedPipeClientStream(".", _name, PipeDirection.InOut, Options,
                TokenImpersonationLevel.Identification);
            // A first launch may still be loading WPF/mpv, or may be exiting.
            // Recheck ownership between connection attempts in either case.
            try { await client.ConnectAsync(300, timeout.Token); }
            catch (TimeoutException) { continue; }

            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid))
                AllowSetForegroundWindow(pid);
            var request = JsonSerializer.SerializeToUtf8Bytes(paths);
            if (request.Length > MaxRequestBytes) throw new IOException("打开的文件列表过长。");
            await client.WriteAsync(request, timeout.Token);
            byte[] reply = new byte[1];
            await client.ReadExactlyAsync(reply, timeout.Token);
            if (reply[0] == 1) return false;
        }
    }

    // Start only after the initial media has been opened. Keep the dispatcher
    // context so successive requests are applied in order on the window thread.
    public async Task ListenAsync(Func<string[], bool> receive)
    {
        var token = _stop.Token;
        var buffer = new byte[MaxRequestBytes];
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(_name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Message, Options);
                await server.WaitForConnectionAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                int count = await server.ReadAsync(buffer, timeout.Token);
                if (count == 0 || !server.IsMessageComplete) continue;
                var paths = JsonSerializer.Deserialize<string[]>(buffer.AsSpan(0, count));
                if (paths is null || paths.Any(path => string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))) continue;
                byte[] reply = [receive(paths) ? (byte)1 : (byte)0];
                await server.WriteAsync(reply, token);
            }
            catch (OperationCanceledException) { }
            catch (JsonException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A client can disconnect before the response, or briefly keep
                // the last pipe handle open while it reads the acknowledgement.
                await Task.Delay(50);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        if (_primary) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
