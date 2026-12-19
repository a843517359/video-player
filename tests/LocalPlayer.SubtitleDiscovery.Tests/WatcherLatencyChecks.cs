using LocalPlayer.Subtitles;

internal static class WatcherLatencyChecks
{
    internal static async Task RunAsync()
    {
        var folder = TestWorkspace.CreateFolder();
        try
        {
            await SwitchWhileProbingAsync(folder);
            await RetryEmptyFileAsync(folder);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task SwitchWhileProbingAsync(string folder)
    {
        var slow = Path.Combine(folder, "remote");
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Exists(string path)
        {
            if (path == slow)
            {
                probing.TrySetResult();
                release.Task.Wait(TimeSpan.FromSeconds(6));
            }
            return Directory.Exists(path);
        }
        using var watcher = new SubtitleDirectoryWatcher(Exists, SubtitleDirectoryWatcher.ReadStamp);
        var ready = new TaskCompletionSource<SubtitleScan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = Path.Combine(folder, "Old.mkv");
        File.WriteAllText(Path.ChangeExtension(old, ".srt"), "opening");
        watcher.ScanUpdated += scan =>
        {
            if (scan.VideoPath != old && scan.Entries.Any(item => item.ReadyStamp.HasValue)) ready.TrySetResult(scan);
        };
        var video = Path.Combine(folder, "Next.mkv");
        var timeout = TimeSpan.FromSeconds(3);
        try
        {
            var first = Task.Run(() => watcher.Watch(old,
                new SubtitleDiscoverySettings { AdditionalDirectories = [slow] }, immediate: true, initialPlayback: true));
            await probing.Task.WaitAsync(timeout);
            await first.WaitAsync(timeout);
            await Task.Run(() =>
            {
                if (watcher.LatestScan is not { Entries: [{ ReadyStamp: not null }] } local || local.VideoPath != old)
                    throw new Exception("A stalled optional directory delayed a local subtitle.");
                watcher.Stop();
                watcher.Watch(video, new(), immediate: true, initialPlayback: true);
                File.WriteAllText(Path.ChangeExtension(video, ".srt"), "ready");
            }).WaitAsync(timeout);
            if ((await ready.Task.WaitAsync(timeout)).VideoPath != video)
                throw new Exception("An obsolete scan was published.");
        }
        finally { release.TrySetResult(); }
    }

    private static async Task RetryEmptyFileAsync(string folder)
    {
        var subtitle = Path.Combine(folder, "Empty.srt");
        File.WriteAllText(subtitle, "");
        var attempts = 0;
        var fourth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SubtitleFileStamp? Sample(string path)
        {
            if (Interlocked.Increment(ref attempts) == 4) fourth.TrySetResult();
            return SubtitleDirectoryWatcher.ReadStamp(path);
        }
        using var watcher = new SubtitleDirectoryWatcher(Directory.Exists, Sample);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += () => ready.TrySetResult();
        watcher.Watch(Path.ChangeExtension(subtitle, ".mkv"), new(), immediate: true);
        await fourth.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(450);
        if (Volatile.Read(ref attempts) != 4 || ready.Task.IsCompleted)
            throw new Exception("An empty file was polled continuously or treated as ready.");
        File.WriteAllText(subtitle, "complete");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
