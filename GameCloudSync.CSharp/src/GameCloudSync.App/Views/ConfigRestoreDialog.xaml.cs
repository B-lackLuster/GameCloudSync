using System.Windows;
using GameCloudSync.App.ViewModels;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;
using GameCloudSync.Core.Util;
using Localization = GameCloudSync.Core.Services.Localization;

namespace GameCloudSync.App.Views;

public partial class ConfigRestoreDialog : Window
{
    private readonly MainViewModel _vm;
    private readonly CancellationTokenSource _lifetime = new();

    public ConfigRestoreDialog(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Closed += (_, _) => _lifetime.Cancel();
        Loaded += async (_, _) =>
        {
            foreach (var name in new[] { "OneDrive", "WebDAV" })
                SourceList.Items.Add(new ConfigSourceItem(name, "", Localization.T("Hist.Loading"), null));
            await Task.WhenAll(LoadAsync(0), LoadAsync(1));
        };
    }

    public (string Source, string Filename, IReadOnlyList<GameConfig> Games)? Result { get; private set; }

    private async Task LoadAsync(int index)
    {
        try
        {
            var summary = await _vm.LoadConfigSourceAsync(index == 1, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            var text = summary.Filename.Length == 0 ? "" : Localization.T("CfgRestore.Summary",
                BackupName.FormatConfigTime(summary.Filename), summary.Games.Count);
            SourceList.Items[index] = new ConfigSourceItem(summary.Source, text, summary.Status, summary);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private void OnSourceChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RestoreButton.IsEnabled = SourceList.SelectedItem is ConfigSourceItem { CloudSummary.Games.Count: > 0 };
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        if (SourceList.SelectedItem is not ConfigSourceItem { CloudSummary.Games.Count: > 0 } item)
        {
            MessageBox.Show(this, Localization.T("CfgRestore.SelectFirst"), Localization.T("Common.Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Result = (item.CloudSummary.Source, item.CloudSummary.Filename, item.CloudSummary.Games);
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}

public sealed class ConfigSourceItem
{
    public ConfigSourceItem(string source, string summary, string status, CloudConfigSummary? cloudSummary)
    {
        Source = source;
        Summary = summary;
        Status = status;
        CloudSummary = cloudSummary;
    }

    public string Source { get; }
    public string Summary { get; }
    public string Status { get; }
    public CloudConfigSummary? CloudSummary { get; }
}
