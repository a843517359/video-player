using System.IO;
using System.Windows;

namespace LocalPlayer;

public partial class App : Application
{
    public static string[] StartupPaths { get; private set; } = [];
    protected override void OnStartup(StartupEventArgs e)
    {
        StartupPaths = e.Args.Where(path => File.Exists(path) || Directory.Exists(path))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        base.OnStartup(e);
    }
}
