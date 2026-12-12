using System.Text;
using LocalPlayer.Subtitles;

internal static class WatcherChecks
{
    // Optional filesystem integration check: dotnet run --project ... -- --watcher
    public static async Task<int> RunAsync()
    {
        string folder = TestWorkspace.CreateFolder();
        try
        {
            using SemaphoreSlim changes = new(0);
            using SubtitleDirectoryWatcher watcher = new();
            watcher.Changed += () => changes.Release();
            watcher.Watch(Path.Combine(folder, "Film.mkv"));

            await File.WriteAllTextAsync(Path.Combine(folder, "Other.srt"), "Unrelated subtitle");
            Require(!await changes.WaitAsync(TimeSpan.FromMilliseconds(900)), "An unrelated subtitle caused a rescan.");

            string subtitle = Path.Combine(folder, "Film.zh-CN.srt");
            await using (FileStream writer = new(subtitle, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes("Incomplete"));
                await writer.FlushAsync();
                Require(!await changes.WaitAsync(TimeSpan.FromMilliseconds(1100)), "A subtitle was announced while its writer still held the file.");
                await writer.WriteAsync(Encoding.UTF8.GetBytes(" complete"));
            }
            await ExpectChange(changes, "A completed subtitle did not trigger a rescan.");
            Require((await File.ReadAllTextAsync(subtitle)) == "Incomplete complete", "The subtitle was not completely written.");

            string temporary = Path.Combine(folder, "download.tmp");
            await File.WriteAllTextAsync(temporary, "Completed ASS subtitle");
            File.Move(temporary, Path.Combine(folder, "Film.chs.ass"));
            await ExpectChange(changes, "Renaming a completed download to a matching subtitle was missed.");

            File.Delete(subtitle);
            await ExpectChange(changes, "Deleting a matching subtitle did not trigger a rescan.");

            // Replacing the watch cancels pending work and detaches the old directory.
            await File.WriteAllTextAsync(Path.Combine(folder, "Film.en.srt"), "Pending old track");
            string nextDirectory = Path.Combine(folder, "next");
            Directory.CreateDirectory(nextDirectory);
            watcher.Watch(Path.Combine(nextDirectory, "NextFilm.mkv"));
            await File.AppendAllTextAsync(Path.Combine(folder, "Film.chs.ass"), " Old video");
            Require(!await changes.WaitAsync(TimeSpan.FromMilliseconds(900)), "Changes for the previous video were not detached.");
            await File.WriteAllTextAsync(Path.Combine(nextDirectory, "NextFilm.srt"), "New directory");
            await ExpectChange(changes, "The replacement directory was not watched.");

            watcher.Dispose();
            await File.AppendAllTextAsync(Path.Combine(nextDirectory, "NextFilm.srt"), " After disposal");
            Require(!await changes.WaitAsync(TimeSpan.FromMilliseconds(900)), "A disposed watcher still delivered a new notification.");

            await VerifyIndependentSubtitles(folder);
            Console.WriteLine("PASS Watcher ignores unrelated files, waits for writers, handles rename/delete, switches videos and disposes.");
            Console.WriteLine("PASS Ready SRT and IDX/SUB files are announced independently while another writer is still active.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"FAIL Subtitle watcher integration: {exception.Message}");
            return 1;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task VerifyIndependentSubtitles(string folder)
    {
        string video = Path.Combine(folder, "Separate.mkv");
        string slow = Path.Combine(folder, "Separate.en.srt");
        string ready = Path.Combine(folder, "Separate.zh-CN.srt");
        string index = Path.Combine(folder, "Separate.idx");
        string data = Path.ChangeExtension(index, ".sub");
        using var watcher = new SubtitleDirectoryWatcher();
        using var signal = new SemaphoreSlim(0);
        watcher.ScanUpdated += _ => signal.Release();
        bool Ready(string path) => watcher.LatestScan?.Entries.Any(entry =>
            entry.Candidate.Path == path && entry.ReadyStamp.HasValue) == true;
        async Task WaitFor(Func<bool> match)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!match()) await signal.WaitAsync(deadline.Token);
        }

        // Include one incomplete subtitle already on disk when playback starts.
        await using (var writer = new FileStream(slow, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await writer.WriteAsync("partial"u8.ToArray());
            await writer.FlushAsync();
            watcher.Watch(video);
            await File.WriteAllTextAsync(ready, "ready now");
            await File.WriteAllTextAsync(index, "index");
            await using (var pairWriter = new FileStream(data, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await pairWriter.WriteAsync("picture data"u8.ToArray());
                await pairWriter.FlushAsync();
                await WaitFor(() => Ready(ready));
                Require(!Ready(slow) && !Ready(index), "A busy subtitle or incomplete VobSub pair was marked ready.");
            }
            await WaitFor(() => Ready(index));
            Require(!Ready(slow), "Completing one VobSub pair released an unrelated unfinished subtitle.");
            File.Delete(ready);
            await WaitFor(() => watcher.LatestScan?.Entries.All(x => x.Candidate.Path != ready) == true);
        }
        await WaitFor(() => Ready(slow));
        watcher.Stop();
    }

    private static async Task ExpectChange(SemaphoreSlim changes, string message) =>
        Require(await changes.WaitAsync(TimeSpan.FromSeconds(6)), message);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
