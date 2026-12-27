using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using GameCloudSync.App.ViewModels;
using GameCloudSync.Core;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;
using GameCloudSync.Core.Util;
using Microsoft.Win32;
using Localization = GameCloudSync.Core.Services.Localization;

namespace GameCloudSync.App.Views;

public partial class HistoryWindow : Window, INotifyPropertyChanged
{
    private readonly MainViewModel _vm;
    private readonly GameItemViewModel _game;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly (string Name, string Save, string Root, string Url, string User) _openedFor;
    private (string, string, string, string, string) CurrentLocation =>
        (_game.Name, _game.Game.Save, _vm.Config.CloudRoot, _vm.Config.WebDavUrl, _vm.Config.WebDavUsername);
    private List<HistoryItem> _oneDrive = new();
    private List<HistoryItem> _webDav = new();

    public HistoryWindow(MainViewModel vm, GameItemViewModel game)
    {
        InitializeComponent();
        _vm = vm;
        _game = game;
        _openedFor = CurrentLocation;
        HeaderText = Localization.T("Hist.Title", game.Name);
        DataContext = this;
        if (!game.IsOneDrive && game.IsWebDav)
            Sources.SelectedIndex = 1;
        Sources.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Sources) return;
            OneDriveList.UnselectAll();
            WebDavList.UnselectAll();
        };
        Closed += (_, _) => _lifetime.Cancel();
        // Restore and delete work on one source; a selection left behind on the hidden tab used to win silently.
        OneDriveList.SelectionChanged += (_, e) =>
        {
            if (e.AddedItems.Count > 0)
                WebDavList.UnselectAll();
        };
        WebDavList.SelectionChanged += (_, e) =>
        {
            if (e.AddedItems.Count > 0)
                OneDriveList.UnselectAll();
        };
        Loaded += async (_, _) => await LoadAsync();
    }

    public string HeaderText { get; }
    public int OneDriveCount => _oneDrive.Count;
    public int WebDavCount => _webDav.Count;
    public string OneDriveHeader => $"OneDrive  ·  {OneDriveCount}";
    public string WebDavHeader => $"WebDAV  ·  {WebDavCount}";

    private bool LocationIsCurrent()
    {
        if (CurrentLocation == _openedFor && _vm.Games.Contains(_game))
            return true;
        MessageBox.Show(this, Localization.T("Hist.Changed"), Localization.T("Common.Warning"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (_lifetime.IsCancellationRequested || !LocationIsCurrent()) return;
        RefreshButton.IsEnabled = false;
        try { await Task.WhenAll(LoadSourceAsync(false), LoadSourceAsync(true)); }
        finally { RefreshButton.IsEnabled = true; }
    }

    private async Task LoadSourceAsync(bool webDav)
    {
        var hint = webDav ? WebDavHint : OneDriveHint;
        var list = webDav ? WebDavList : OneDriveList;
        var enabled = webDav ? _game.IsWebDav && _vm.Config.WebDavUrl.Length > 0 :
            _game.IsOneDrive && _vm.Config.CloudRoot.Length > 0;
        void Show(List<HistoryItem> values)
        {
            if (webDav) _webDav = values;
            else _oneDrive = values;
            list.ItemsSource = values;
            OnPropertyChanged(webDav ? nameof(WebDavCount) : nameof(OneDriveCount));
            OnPropertyChanged(webDav ? nameof(WebDavHeader) : nameof(OneDriveHeader));
        }
        Show([]);
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecBrush");
        try
        {
            if (enabled)
            {
                hint.Text = Localization.T("Hist.Loading");
                var entries = webDav ? await _vm.GetWebDavHistoryAsync(_game, _lifetime.Token)
                    : await _vm.GetOneDriveHistoryAsync(_game, _lifetime.Token);
                Show(entries.Select(e => new HistoryItem(e.Name, e.DateText,
                    webDav ? "" : FileUtil.FormatSize(e.SizeBytes))).ToList());
            }
            hint.Text = Localization.T(webDav ? "Hist.EmptyWd" : "Hist.EmptyOd");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            hint.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            hint.Text = Localization.T("Hist.ReadFailed", webDav ? "WebDAV" : "OneDrive") +
                        "\n" + WebDavClient.DescribeException(ex);
            _vm.AppendLog(hint.Text);
        }
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (!LocationIsCurrent()) return;
        // This window stays open beside the main one; two restores of one save must never run at once.
        if (!_vm.CanAct)
        {
            MessageBox.Show(this, Localization.T("Main.Busy"), Localization.T("Common.Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var webDav = Sources.SelectedIndex == 1;
        var selected = (webDav ? WebDavList : OneDriveList).SelectedItems;
        if (selected.Count != 1 || selected[0] is not HistoryItem item)
        {
            MessageBox.Show(this, Localization.T(selected.Count > 1 ? "Hist.SelectOne" : "Hist.SelectFirst"), Localization.T("Common.Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // The same question as a download from the main window: both times, and which one is newer.
        var source = webDav
            ? new BackupSource($"WebDAV · {item.Name}", Constants.MethodWebDav, item.Name)
            : new BackupSource($"OneDrive · {item.Name}", Constants.MethodOneDrive,
                Path.Combine(_vm.Config.CloudRoot, _game.Game.Name, item.Name));
        try
        {
            var review = await _vm.ReviewRestoreAsync(_game, source);
            if (review == null || _lifetime.IsCancellationRequested ||
                MessageBox.Show(this, _vm.RestoreConfirmMessage(_game, source, review) + "\n\n" +
                    Localization.T("Status.RollbackHint"), Localization.T("Msg.RestoreConfirmTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            if (!LocationIsCurrent() || !_vm.CanAct || !await _vm.RestoreFromHistoryAsync(_game, item.Name, webDav, review) ||
                _lifetime.IsCancellationRequested)
                return;
            MessageBox.Show(this, Localization.T("Hist.RestoreSuccess", _game.Name, item.Name) + "\n\n" +
                Localization.T("Status.RollbackDetail"), Localization.T("Common.Success"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        }
        catch (Exception ex)
        {
            if (_lifetime.IsCancellationRequested) return;
            MessageBox.Show(this, Localization.T("Msg.RestoreFailed", ex.Message), Localization.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnDelete(object sender, RoutedEventArgs e) => await RunSelectionAsync(delete: true);

    private async void OnDownload(object sender, RoutedEventArgs e) => await RunSelectionAsync(delete: false);

    private async Task RunSelectionAsync(bool delete)
    {
        if (!LocationIsCurrent()) return;
        if (!_vm.CanAct)
        {
            MessageBox.Show(this, Localization.T("Main.Busy"), Localization.T("Common.Info"));
            return;
        }
        var webDav = Sources.SelectedIndex == 1;
        var selected = (webDav ? WebDavList : OneDriveList).SelectedItems.Cast<HistoryItem>().ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, Localization.T(delete ? "Hist.SelectDelete" : "Hist.SelectDownload"),
                Localization.T("Common.Info"));
            return;
        }
        var destination = "";
        if (delete)
        {
            var prompt = Localization.T(webDav ? "Hist.DeleteConfirmWd" : "Hist.DeleteConfirmOd", selected.Length);
            if (MessageBox.Show(this, prompt, Localization.T("Common.Confirm"), MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        else
        {
            var dialog = new OpenFolderDialog { Title = Localization.T("Hist.PickDownloadDir") };
            if (dialog.ShowDialog(this) != true) return;
            destination = dialog.FolderName;
        }
        if (!_vm.CanAct || !LocationIsCurrent()) return;
        var failures = new List<string>();
        var downloads = new List<string>();
        Actions.IsEnabled = RefreshButton.IsEnabled = false;
        try
        {
            await _vm.RunBusyAsync(Localization.T(delete ? "Hist.Deleting" : "Hist.Downloading", selected.Length),
                async token =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
                    foreach (var item in selected)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (!LocationIsCurrent()) return;
                        try
                        {
                            if (delete)
                                await _vm.DeleteBackupAsync(_game, item.Name, webDav, linked.Token);
                            else
                                downloads.Add(await _vm.DownloadBackupAsync(_game, item.Name, webDav, destination, linked.Token));
                        }
                        catch (Exception ex) when (!linked.IsCancellationRequested)
                        {
                            var reason = $"{item.Name} · {WebDavClient.DescribeException(ex)}";
                            failures.Add(reason);
                            _vm.AppendLog(reason);
                        }
                    }
                });
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { failures.Add(ex.Message); }
        finally
        {
            Actions.IsEnabled = RefreshButton.IsEnabled = true;
            if (delete)
            {
                _ = _vm.RefreshGamesAsync();
                await LoadAsync();
            }
        }
        if (_lifetime.IsCancellationRequested) return;
        if (failures.Count > 0)
            MessageBox.Show(this, Localization.T("Hist.Failures", failures.Count, string.Join("\n", failures.Take(6))),
                Localization.T("Common.Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (downloads.Count > 0)
            MessageBox.Show(this, Localization.T("Hist.DownloadDone", downloads.Count,
                downloads.Count == 1 ? downloads[0] : destination), Localization.T("Common.Done"));
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnPropertyChanged(string name)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class HistoryItem
{
    public HistoryItem(string name, string dateText, string sizeText)
    {
        Name = name;
        DateText = dateText;
        SizeText = sizeText;
    }

    public string Name { get; }
    public string DateText { get; }
    public string SizeText { get; }
}
