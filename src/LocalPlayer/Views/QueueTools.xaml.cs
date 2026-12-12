using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LocalPlayer.Views;

public sealed class QueueCommandEventArgs(string command, bool value = false) : EventArgs
{
    public string Command { get; } = command;
    public bool Value { get; } = value;
}

public partial class QueueTools : UserControl
{
    public event EventHandler<QueueCommandEventArgs>? CommandRequested;
    public event EventHandler? SearchChanged;
    public string SearchText => SearchBox.Text.Trim();

    public QueueTools() => InitializeComponent();
    public void SetRestoreQueueState(bool value) => RestoreItem.IsChecked = value;
    public void ClearSearch() => SearchBox.Clear();
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint is not null) SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchChanged?.Invoke(this, EventArgs.Empty);
    }
    private void ClearSearch_Click(object sender, RoutedEventArgs e) => ClearSearch();
    private void More_Click(object sender, RoutedEventArgs e)
    {
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.Placement = PlacementMode.Bottom;
        MoreButton.ContextMenu.IsOpen = true;
    }
    private void Command_Click(object sender, RoutedEventArgs e)
    {
        var command = (sender as FrameworkElement)?.Tag as string;
        if (command is null) return;
        CommandRequested?.Invoke(this, new(command, sender is MenuItem { IsChecked: true }));
    }
}
