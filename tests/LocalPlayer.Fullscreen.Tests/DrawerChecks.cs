using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using LocalPlayer;
using LocalPlayer.Views;

internal static partial class Program
{
    // Opt-in HWND check in a separate process. Both test windows are offscreen,
    // transparent and non-activating. No desktop input or user data is used.
    private static void VerifyDrawer()
    {
        var owner = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -24000, Top = -24000, Width = 960, Height = 540, AllowsTransparency = true, Opacity = 0,
            ShowInTaskbar = false, ShowActivated = false, IsHitTestVisible = false
        };
        var entries = new ObservableCollection<QueueEntry>
        {
            new("第 01 集 · 初次相遇.mp4", true) { IsPlaying = true },
            new("第 02 集 · 晴天.mkv", true),
            new("第 03 集 · 旅行.mkv", false)
        };
        owner.Show();
        try
        {
            var drawer = new QueueWindow(entries, true)
            {
                Owner = owner, ShowActivated = false, Opacity = 0, IsHitTestVisible = false, Left = -24000, Top = -24000
            };
            string? play = null;
            drawer.PlayRequested += path => { play = path; drawer.Close(); };
            drawer.ShowDrawer();
            PumpUntil(() => drawer.IsLoaded && drawer.ActualWidth > 0, "The drawer did not load.");
            True(drawer.IsDrawer && drawer.IsVisible && owner.IsEnabled, "Queue is modal or not visible.");
            var left = drawer.PointToScreen(new Point(0,0));
            var right = drawer.PointToScreen(new Point(drawer.ActualWidth, drawer.ActualHeight));
            var expected = owner.PointToScreen(new Point(owner.ActualWidth, owner.ActualHeight));
            True(Math.Abs(right.X - expected.X) < 2 && Math.Abs(right.Y - expected.Y) < 2 &&
                Math.Abs(left.Y - owner.PointToScreen(new Point(0,0)).Y) < 2, $"Incorrect drawer position {left} to {right}, expected {expected}.");
            var panel = (Border)drawer.FindName("DrawerPanel");
            Render(panel, (int)panel.ActualWidth, (int)panel.ActualHeight, "queue-drawer.png");
            drawer.ItemsList.SelectedIndex = 1;
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(drawer)!, Environment.TickCount, Key.Enter)
                { RoutedEvent = Keyboard.KeyDownEvent };
            Invoke(drawer, "QueueItems_KeyDown", drawer.ItemsList, key);
            True(key.Handled && play == entries[1].Path && !drawer.IsVisible, "Enter did not choose and dismiss the queue.");
        }
        finally { owner.Close(); }
    }
}
