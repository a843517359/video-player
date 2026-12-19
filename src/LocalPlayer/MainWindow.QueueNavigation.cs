using LocalPlayer.Infrastructure;

namespace LocalPlayer;

public partial class MainWindow
{
    private Task NavigateQueueAsync(int direction, bool automatic) =>
        QueueController.NavigateAsync(direction, automatic, step =>
        {
            if (step.Path is null)
            {
                if (step.Skipped > 0)
                {
                    StatusText.Text = $"已跳过 {step.Skipped} 个暂不可用的视频，没有其他可播放项。";
                    ShowOsd(StatusText.Text);
                }
                else
                    StatusText.Text = automatic ? "播放完成 · 点击播放可重新开始" :
                        direction > 0 ? "已经是队列中的最后一个视频。" :
                        step.Order == PlaybackOrder.Shuffle ? "没有更早的随机播放记录。" : "已经是队列中的第一个视频。";
                return false;
            }
            if (!PlayAvailableFile(step.Path, resume: step.Resume)) return false;
            if (step.Skipped > 0) ShowOsd($"已跳过 {step.Skipped} 个暂不可用的视频");
            return true;
        }, error =>
        {
            StatusText.Text = "无法切换视频：" + error.Message;
            Log(error.ToString());
        });
}
