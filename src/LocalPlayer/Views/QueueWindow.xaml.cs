using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Runtime.InteropServices;

namespace LocalPlayer.Views;

public partial class QueueWindow : Window
{
    private readonly ListCollectionView _view;
    public ListBox ItemsList => QueueItems;
    public QueueTools Tools => WindowTools;
    public bool IsDrawer { get; private set; }
    public event Action<string>? PlayRequested;
    public event EventHandler<QueueCommandEventArgs>? CommandRequested;

    public QueueWindow(ObservableCollection<QueueEntry> entries, bool restoreQueue)
    {
        InitializeComponent();
        _view = new ListCollectionView(entries) { Filter = MatchSearch };
        QueueItems.ItemsSource = _view;
        WindowTools.SetRestoreQueueState(restoreQueue);
        WindowTools.CommandRequested += (_, e) => CommandRequested?.Invoke(this, e);
        ((INotifyCollectionChanged)_view).CollectionChanged += (_, _) => UpdateCount();
        UpdateCount();
    }

    public void ShowStatus(string text) => Status.Text = text;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !e.Handled) { e.Handled = true; Close(); }
    }

    // Use a modeless owned window above the native video HWND. A sibling
    // in the main WPF tree would be hidden underneath the video surface.
    public void ShowDrawer()
    {
        IsDrawer = true;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/LocalPlayer;component/Themes/Fullscreen.xaml", UriKind.Relative)
        });
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        MinWidth = MinHeight = 0;
        Width = Math.Min(400, Owner.ActualWidth);
        Height = Owner.ActualHeight;
        DrawerPanel.Padding = new Thickness(16);
        DrawerPanel.BorderThickness = new Thickness(1, 0, 0, 0);
        DrawerPanel.BorderBrush = (Brush)FindResource("BorderColor");
        SourceInitialized += (_, _) => DockToOwner();
        Loaded += (_, _) =>
        {
            DockToOwner();
            if (SystemParameters.ClientAreaAnimation)
            {
                var shift = new TranslateTransform();
                DrawerPanel.RenderTransform = shift;
                shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(Width, 0,
                    TimeSpan.FromMilliseconds(160)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            }
            QueueItems.Focus();
            if (QueueItems.SelectedItem is { } item) QueueItems.ScrollIntoView(item);
        };
        var main = Owner;
        main.LocationChanged += OwnerMoved;
        main.SizeChanged += OwnerMoved;
        main.Activated += OwnerActivated;
        Closed += (_, _) =>
        {
            main.LocationChanged -= OwnerMoved;
            main.SizeChanged -= OwnerMoved;
            main.Activated -= OwnerActivated;
        };
        Show();
    }

    private void OwnerActivated(object? sender, EventArgs args)
    {
        // Activation can be delivered synchronously during WM_CLOSE. Wait
        // until WPF finishes that transition before trying to dismiss again.
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && !IsActive && Owner is { IsActive: true }) Close();
        });
    }

    private void OwnerMoved(object? sender, EventArgs args) => DockToOwner();

    private void DockToOwner()
    {
        if (Owner is not { IsVisible: true } main || main.WindowState == WindowState.Minimized) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var top = main.PointToScreen(new Point(Math.Max(0, main.ActualWidth - 400), 0));
        var bottom = main.PointToScreen(new Point(main.ActualWidth, main.ActualHeight));
        // Use physical points from the main HWND, including negative monitor origins.
        SetWindowPos(handle, 0, (int)Math.Round(top.X), (int)Math.Round(top.Y),
            (int)Math.Round(bottom.X - top.X), (int)Math.Round(bottom.Y - top.Y), 0x0004 | 0x0010);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    private bool MatchSearch(object item) => item is QueueEntry entry && entry.Path.Contains(WindowTools.SearchText, StringComparison.OrdinalIgnoreCase);
    private void WindowTools_SearchChanged(object? sender, EventArgs e) { if (_view is not null) { _view.Refresh(); UpdateCount(); } }
    private void UpdateCount()
    {
        CountText.Text = $"{_view.Count} 个视频";
        EmptyText.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = WindowTools.SearchText.Length > 0 ? "没有匹配的视频。" : "队列为空，点击“追加”添加视频。";
    }
    private void QueueItems_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(QueueItems, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: QueueEntry entry }) PlayRequested?.Invoke(entry.Path);
    }
    private void QueueItems_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && QueueItems.SelectedItem is QueueEntry entry) { PlayRequested?.Invoke(entry.Path); e.Handled = true; }
        else if (e.Key == Key.Delete) { CommandRequested?.Invoke(this, new("remove")); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
        { CommandRequested?.Invoke(this, new(e.Key == Key.Up ? "up" : "down")); e.Handled = true; }
    }
}
