using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using LocalPlayer.Subtitles;
using Microsoft.Win32;

namespace LocalPlayer.Views;

public partial class SubtitlePreferencesWindow : Window
{
    private readonly ObservableCollection<SubtitlePreferenceOption> priorities = [];
    public SubtitleDiscoverySettings Settings { get; private set; }

    public SubtitlePreferencesWindow(SubtitleDiscoverySettings initial)
    {
        Settings = (initial ?? new()).Normalize();
        InitializeComponent();
        PriorityList.ItemsSource = priorities;
        LanguagePicker.ItemsSource = SubtitleDiscoveryOptions.Languages;
        LanguagePicker.SelectedIndex = 0;
        EncodingPicker.ItemsSource = SubtitleDiscoveryOptions.Encodings;
        Populate();
    }

    private void Populate()
    {
        priorities.Clear();
        foreach (string language in Settings.LanguagePriority)
            priorities.Add(SubtitleDiscoveryOptions.Languages.First(option => option.Id == language));
        PriorityList.SelectedIndex = priorities.Count > 0 ? 0 : -1;
        SearchSubsCheck.IsChecked = Settings.SearchSubsDirectory;
        DirectoryPathsText.Text = string.Join(Environment.NewLine, Settings.AdditionalDirectories);
        EncodingPicker.SelectedValue = Settings.TextEncoding;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (MoveUpButton is null) return;
        int index = PriorityList.SelectedIndex;
        MoveUpButton.IsEnabled = index > 0;
        MoveDownButton.IsEnabled = index >= 0 && index < priorities.Count - 1;
        RemoveLanguageButton.IsEnabled = index >= 0 && priorities.Count > 1;
    }

    private void PriorityList_SelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateButtons();

    private void MoveUp_Click(object sender, RoutedEventArgs args)
    {
        int index = PriorityList.SelectedIndex;
        if (index <= 0) return;
        priorities.Move(index, index - 1);
        PriorityList.SelectedIndex = index - 1;
        UpdateButtons();
    }

    private void MoveDown_Click(object sender, RoutedEventArgs args)
    {
        int index = PriorityList.SelectedIndex;
        if (index < 0 || index >= priorities.Count - 1) return;
        priorities.Move(index, index + 1);
        PriorityList.SelectedIndex = index + 1;
        UpdateButtons();
    }

    private void RemoveLanguage_Click(object sender, RoutedEventArgs args)
    {
        int index = PriorityList.SelectedIndex;
        if (index < 0 || priorities.Count <= 1) return;
        priorities.RemoveAt(index);
        PriorityList.SelectedIndex = Math.Min(index, priorities.Count - 1);
        UpdateButtons();
    }

    private void AddLanguage_Click(object sender, RoutedEventArgs args)
    {
        if (LanguagePicker.SelectedItem is not SubtitlePreferenceOption option) return;
        var existing = priorities.FirstOrDefault(value => value.Id == option.Id);
        if (existing is null) { priorities.Add(option); existing = option; }
        PriorityList.SelectedItem = existing;
        PriorityList.ScrollIntoView(existing);
        UpdateButtons();
    }

    private void AddDirectory_Click(object sender, RoutedEventArgs args)
    {
        OpenFolderDialog picker = new() { Title = "选择字幕文件夹", Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        string[] existing = ReadDirectories();
        DirectoryPathsText.Text = string.Join(Environment.NewLine,
            existing.Concat(picker.FolderNames).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private string[] ReadDirectories() => DirectoryPathsText.Text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void RestoreDefaults_Click(object sender, RoutedEventArgs args)
    {
        Settings = new();
        Populate();
    }

    private void Save_Click(object sender, RoutedEventArgs args)
    {
        Settings = new SubtitleDiscoverySettings
        {
            SearchSubsDirectory = SearchSubsCheck.IsChecked == true,
            AdditionalDirectories = ReadDirectories(),
            LanguagePriority = priorities.Select(option => option.Id).ToArray(),
            TextEncoding = EncodingPicker.SelectedValue as string ?? "auto",
        }.Normalize();
        DialogResult = true;
    }
}
