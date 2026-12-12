using System.ComponentModel;
using System.IO;
using System.Windows.Interop;
using LocalPlayer.Infrastructure;
using LocalPlayer.Playback;

internal static partial class Program
{
    private static void VerifyQueuePlayback() => WithQueueRegressionState(folder =>
    {
        Environment.SetEnvironmentVariable("LOCALPLAYER_MPV_PATH",
            Path.Combine(RepositoryRoot(), "runtimes", "win-x64", "native", "libmpv-2.dll"));
        string[] paths = Enumerable.Range(1, 4).Select(i => Path.Combine(folder, $"Episode-{i}.avi")).ToArray();
        foreach (int index in new[] { 0, 2, 3 })
            File.Copy(Path.Combine(RepositoryRoot(), "artifacts", "smoke", "同名字幕演示.avi"), paths[index]);
        using var host = new HwndSource(new HwndSourceParameters("Isolated queue navigation")
        {
            Width = 320, Height = 180, PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80
        });
        var (window, _) = NewWindow();
        var player = (MpvPlayer)Field(window, "_player")!;
        PlayerSnapshot? State() => Field(window, "_snapshot") as PlayerSnapshot;
        void WaitFor(int index) => PumpUntil(() => State()?.Session?.Path == paths[index] && State()?.Duration > 0,
            $"Playback did not reach episode {index + 1}.");
        int Step(int direction)
        {
            var old = State()?.Session?.Generation;
            Invoke(window, "MoveInQueue", direction);
            PumpUntil(() => State() is { Duration: > 0, Session: { } s } && s.Generation != old,
                "Queue navigation did not produce a loaded playback session.");
            return Array.IndexOf(paths, State()!.Session!.Path);
        }
        try
        {
            player.Initialize(host.Handle);
            Invoke(window, "SetQueue", (object)paths);
            Invoke(window, "PlayFile", paths[0], false, false);
            WaitFor(0);
            Equal(2, Step(1), "Manual next failed to skip the offline row.");
            Equal(0, Step(-1), "Manual previous failed to skip the offline row.");
            player.Seek(State()!.Duration - .35);
            player.SetPause(false);
            WaitFor(2);
            True(QueueRows(window).Select(row => row.Path).SequenceEqual(paths), "Automatic navigation removed a row.");
            Invoke(window, "SetPlaybackOrder", PlaybackOrder.Shuffle);
            int second = Step(1), third = Step(1);
            True(new[] { 2, second, third }.Order().SequenceEqual(new[] { 0, 2, 3 }),
                "Shuffle repeated a playable item or failed to skip an offline row.");
            Equal(second, Step(-1), "Shuffle back went to the physical neighbor.");
            Equal(third, Step(1), "Shuffle forward did not retrace history.");
        }
        finally { Invoke(window, "Window_Closing", window, new CancelEventArgs()); }
    });
}
