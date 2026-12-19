using System.IO;
using System.Windows.Threading;
using LocalPlayer.Infrastructure;

namespace LocalPlayer;

public partial class MainWindow
{
    private const int QueueProbeBatchSize = 64;
    private readonly QueueNavigator _navigator = new();
    private QueueTarget? _pendingQueueTarget;
    private CancellationTokenSource? _navigation;
    private CancellationTokenSource? _queueAvailability;

    // Keep immediate feedback for small local selections. In particular,
    // never synchronously walk UNC paths or mapped/removable drives at startup.
    private static bool NeedsBackgroundProbe(IReadOnlyList<string> paths) =>
        paths.Count > QueueProbeBatchSize || paths.Any(path => !string.Equals(Path.GetPathRoot(path),
            Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));

    private async Task ProbeQueueAsync(List<QueueEntry> entries, CancellationTokenSource pending)
    {
        var token = pending.Token;
        try
        {
            foreach (var batch in entries.Chunk(QueueProbeBatchSize))
            {
                var states = await Task.Run(() => batch.Select(entry =>
                {
                    token.ThrowIfCancellationRequested();
                    return File.Exists(entry.Path);
                }).ToArray(), token).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_closing || !ReferenceEquals(pending, _queueAvailability)) return;
                    for (int i = 0; i < batch.Length; i++)
                        if (!batch[i].HasBeenRechecked) batch[i].UpdateAvailability(states[i]);
                }, DispatcherPriority.Background, token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!ReferenceEquals(pending, _queueAvailability)) return;
                        _queueAvailability = null;
                        if (!_closing && StatusText.Text.Contains("正在后台检查文件", StringComparison.Ordinal))
                        {
                            int offline = _queue.Count(item => !item.IsAvailable);
                            ShowQueueStatus(offline == 0 ? $"队列已就绪 · {_queue.Count} 个视频"
                                : $"队列检查完成 · {offline} 条暂不可用，记录已保留");
                        }
                    });
                }
                catch (OperationCanceledException) { }
            }
            pending.Dispose();
        }
    }

    private void CancelQueueNavigation()
    {
        var pending = _navigation;
        _navigation = null;
        pending?.Cancel();
        _pendingQueueTarget = null;
    }

    private static (QueueTarget? Target, int Skipped) FindAvailable(
        string[] paths, List<QueueTarget> candidates, CancellationToken token)
    {
        int skipped = 0;
        foreach (var target in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(paths[target.Index])) return (target, skipped);
            skipped++;
        }
        return (null, skipped);
    }

    private async Task NavigateQueueAsync(int direction, bool automatic)
    {
        if (!automatic) _mediaOpen.CancelPending();
        CancelQueueNavigation();
        using var pending = new CancellationTokenSource();
        _navigation = pending;
        try
        {
            var paths = _queue.Select(item => item.Path).ToArray();
            var current = Array.FindIndex(paths, path => SamePath(path, _currentPath));
            var order = _preferences.Value.PlaybackOrder;
            var plan = _navigator.Plan(paths, current, direction, order, automatic, _preferences.Value.AutoNext);
            if (plan.Count == 0)
            {
                StatusText.Text = automatic ? "播放完成 · 点击播放可重新开始" :
                    direction > 0 ? "已经是队列中的最后一个视频。" :
                    order == PlaybackOrder.Shuffle ? "没有更早的随机播放记录。" : "已经是队列中的第一个视频。";
                return;
            }
            var token = pending.Token;
            if (NeedsBackgroundProbe(paths))
            {
                var result = await Task.Run(() => FindAvailable(paths, plan, token), token).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() => Apply(result), DispatcherPriority.Normal, token);
            }
            else Apply(FindAvailable(paths, plan, token));

            void Apply((QueueTarget? Target, int Skipped) result)
            {
                if (_closing || token.IsCancellationRequested || !ReferenceEquals(pending, _navigation)) return;
                _navigation = null;
                for (int i = 0; i < result.Skipped; i++) _queue[plan[i].Index].UpdateAvailability(false);
                if (result.Target is not { } target)
                {
                    StatusText.Text = $"已跳过 {result.Skipped} 个暂不可用的视频，没有其他可播放项。";
                    ShowOsd(StatusText.Text);
                    return;
                }
                var path = paths[target.Index];
                _queue[target.Index].UpdateAvailability(true);
                PlayAvailableFile(path, resume: !automatic || order != PlaybackOrder.RepeatOne);
                if (!_opening || !SamePath(_currentPath, path)) return;
                if (order == PlaybackOrder.Shuffle) _pendingQueueTarget = target;
                if (result.Skipped > 0) ShowOsd($"已跳过 {result.Skipped} 个暂不可用的视频");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { OnUi(() => { StatusText.Text = "无法切换视频：" + error.Message; Log(error.ToString()); }); }
        finally
        {
            // Cancellation and disposal must not race. Release ownership on
            // the dispatcher even if the file probe failed on a worker.
            if (ReferenceEquals(_navigation, pending) && !Dispatcher.HasShutdownStarted)
            {
                if (Dispatcher.CheckAccess()) _navigation = null;
                else
                {
                    try { await Dispatcher.InvokeAsync(() => { if (ReferenceEquals(_navigation, pending)) _navigation = null; }); }
                    catch (OperationCanceledException) { }
                }
            }
        }
    }
}
