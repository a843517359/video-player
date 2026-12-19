using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

internal static partial class Program
{
    private static void VerifySingleInstance() => WithQueueRegressionState(folder =>
    {
        string root = RepositoryRoot();
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string exe = Path.Combine(root, "src", "LocalPlayer", "bin", configuration, "net10.0-windows", "LocalPlayer.exe");
        string other = Directory.CreateDirectory(Path.Combine(folder, "目录 (A & B)!")).FullName;
        string first = Path.Combine(folder, "01.avi");
        const string second = "02 中文 (A & B)!.avi", third = "03.avi";
        foreach (var path in new[] { first, Path.Combine(other, second), Path.Combine(other, third) })
            File.Copy(Path.Combine(root, "artifacts", "smoke", "同名字幕演示.avi"), path);

        List<Process> children = [];
        Process Launch(string workingDirectory, params string[] files)
        {
            ProcessStartInfo start = new(exe)
            {
                WorkingDirectory = workingDirectory, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden
            };
            start.Environment["DOTNET_ROOT_X64"] = Path.GetFullPath("../../..", RuntimeEnvironment.GetRuntimeDirectory());
            foreach (string file in files) start.ArgumentList.Add(file);
            var child = Process.Start(start)!;
            children.Add(child);
            return child;
        }

        try
        {
            var primary = Launch(folder, first);
            void WaitForVideo(string name) => True(SpinWait.SpinUntil(() =>
            {
                primary.Refresh();
                return !primary.HasExited && primary.MainWindowHandle != 0 &&
                       primary.MainWindowTitle.StartsWith(name + " ", StringComparison.Ordinal);
            }, 10000), $"Original process did not play {name}.");

            WaitForVideo(Path.GetFileName(first));
            nint handle = primary.MainWindowHandle;
            ShowWindow(handle, 6 /* SW_MINIMIZE */);
            True(IsIconic(handle), "Could not minimize the test window.");
            void Forward(string expected, params string[] paths)
            {
                var client = Launch(other, paths);
                True(client.WaitForExit(12000) && client.ExitCode == 0, "Second process failed to forward its request.");
                WaitForVideo(expected);
                Equal(handle, primary.MainWindowHandle, "Original window was replaced.");
                True(!IsIconic(handle), "Original window is still minimized.");
            }

            Forward(second, second);
            Forward(second);
            Forward(third, third, second);
            Forward(second, other);
        }
        finally
        {
            foreach (var child in children)
            {
                if (!child.HasExited && child.CloseMainWindow()) child.WaitForExit(5000);
                child.Dispose();
            }
        }
    });

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
}
