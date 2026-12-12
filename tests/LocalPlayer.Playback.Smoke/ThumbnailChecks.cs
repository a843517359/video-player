using System.Reflection;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static async Task VerifyThumbnailLifetimeAsync(string video)
    {
        await Check("thumbnail API preserves precise positions and cancels queued or disposed work safely", async () =>
        {
            using (var thumbnails = new ThumbnailService())
            {
                var first = await thumbnails.GetThumbnailAsync(video, 1.1);
                var second = await thumbnails.GetThumbnailAsync(video, 1.9);
                Require(first is { Length: > 100 } && second is { Length: > 100 } && !first.SequenceEqual(second),
                    "The thumbnail API unexpectedly quantized precise requests into a three-second UI bucket.");
                var serial = (SemaphoreSlim)typeof(ThumbnailService).GetField("_serial", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(thumbnails)!;
                await serial.WaitAsync();
                try
                {
                    using var cancellation = new CancellationTokenSource();
                    var queued = thumbnails.GetThumbnailAsync(video, 5.1, cancellation.Token);
                    cancellation.Cancel();
                    var cancelled = false;
                    try { await queued.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (OperationCanceledException) { cancelled = true; }
                    Require(cancelled, "A queued thumbnail ignored its cancellation token.");
                }
                finally { serial.Release(); }
            }
            var service = new ThumbnailService();
            var active = service.GetThumbnailAsync(video, 6.1);
            service.Dispose();
            try { await active.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
            var refused = false;
            try { await service.GetThumbnailAsync(video, 7.1); }
            catch (ObjectDisposedException) { refused = true; }
            Require(refused, "A disposed thumbnail service accepted new work.");
            Diagnostics["thumbnail/lifetime-and-precision"] = "1.1s/1.9s return different decoded frames; queued cancellation and dispose during extraction complete; new work after Dispose rejected.";
        });
    }
}
