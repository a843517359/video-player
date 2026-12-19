using System.IO;
using System.Reflection;
using System.Windows;
using LocalPlayer.Infrastructure;

namespace LocalPlayer;

public partial class App : Application
{
    public const string PlayerName = "本地播放器";
    public static string VersionLabel { get; } = "v" +
        (typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
         ?? typeof(App).Assembly.GetName().Version!.ToString(3));
    public static string PlayerTitle { get; } = $"{PlayerName} {VersionLabel}";

    private PlayerInstance? _instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Resolve relative names in the launching process, before handing them off.
        // Existence checks run in the receiving window's background open service.
        // In particular a disconnected share must not delay instance forwarding.
        var paths = e.Args.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path =>
            {
                try { return Path.GetFullPath(path); }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
            }).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            _instance = new PlayerInstance();
            if (!await _instance.StartOrForwardAsync(paths))
            {
                Shutdown();
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            MessageBox.Show("无法联系已有的播放器窗口，请稍后重试。", "本地播放器", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Loaded += OnFirstLoad;
        window.Show();

        void OnFirstLoad(object sender, RoutedEventArgs args)
        {
            window.Loaded -= OnFirstLoad;
            window.OpenLaunchPaths(paths);
            _ = _instance.ListenAsync(window.ReceiveLaunch);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
