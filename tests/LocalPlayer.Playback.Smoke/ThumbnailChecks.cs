using System.IO;
using System.Reflection;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static async Task VerifyThumbnailLifetimeAsync(string video, string h264)
    {
        await Check("slow thumbnail metadata runs off the caller and shutdown waits for cancellation", async () =>
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var service = new ThumbnailService(path =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                return new FileInfo(path);
            });
            var request = service.GetThumbnailAsync(video, 1);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
                var shutdown = service.DisposeAsync().AsTask();
                await Task.Delay(50);
                Require(!request.IsCompleted && !shutdown.IsCompleted, "Disk I/O blocked the caller or outlived shutdown.");
                release.Set();
                try { await request; }
                catch (OperationCanceledException) { }
                await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
                Require(request.IsCanceled, "Shutdown did not cancel the pending read.");
            }
            finally { release.Set(); }
        });
        await Check("thumbnail seeks reuse only the same source, validate frames and retire interrupted decoders", async () =>
        {
            await using var service = new ThumbnailService();
            ThumbnailDecoder? Decoder() => (ThumbnailDecoder?)typeof(ThumbnailService)
                .GetField("_decoder", NonPublicInstance)!.GetValue(service);
            MpvNative Native() => (MpvNative)typeof(ThumbnailDecoder).GetField("_native", NonPublicInstance)!.GetValue(Decoder())!;
            async Task<byte[]> Frame(string file, double position)
            {
                var image = await service.GetThumbnailAsync(file, position);
                Require(image is { Length: > 100 }, $"Missing preview at {position}.");
                return image!;
            }
            var first = await Frame(video, 4.2);
            var original = Decoder();
            var previous = await Frame(video, 1.2);
            Require(original is not null && original == Decoder() && !first.SequenceEqual(previous),
                "Backward seek kept a stale frame or recreated the decoder.");
            var other = await Frame(h264, 1.2);
            Require(Decoder() != original && !other.SequenceEqual(previous), "Cache crossed source boundaries.");
            var next = await Frame(h264, 3.8);
            await using (var fresh = new ThumbnailService())
            {
                var expected = await fresh.GetThumbnailAsync(h264, 3.8);
                Require(expected is not null && next.SequenceEqual(expected), "Reused decoder returned the wrong frame.");
            }
            var native = Native();
            var get = native.GetPropertyString;
            MpvNative.GetPropertyStringDelegate wrongTime = (ptr, name) => get(ptr, name == "time-pos" ? "duration" : name);
            ReplaceNative(native, "GetPropertyString", wrongTime);
            Require(await service.GetThumbnailAsync(h264, 5.1) is null && Decoder() is null,
                "A mismatched seek time was accepted or the decoder was kept.");
            await Frame(h264, 5.1);
            native = Native();
            var command = native.Command;
            using var cancel = new CancellationTokenSource();
            MpvNative.CommandDelegate interrupt = (ptr, args) =>
            {
                var result = command(ptr, args);
                cancel.Cancel();
                return result;
            };
            ReplaceNative(native, "Command", interrupt);
            var pending = service.GetThumbnailAsync(h264, 2.7, cancel.Token);
            try { await pending; } catch (OperationCanceledException) { }
            Require(pending.IsCanceled && Decoder() is null, "Interrupted seek retained pending native events.");
            await Frame(h264, 2.7);
            service.ReleaseSource();
            Require((await Frame(video, 4.2)).SequenceEqual(first) && Decoder() is null,
                "Closing the preview retained the decoder or discarded valid cached frames.");
        });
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
