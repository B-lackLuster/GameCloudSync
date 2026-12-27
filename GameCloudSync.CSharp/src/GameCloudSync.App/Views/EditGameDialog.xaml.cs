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

public partial class EditGameDialog : Window
{
    private readonly GameConfig _game;
    private readonly IReadOnlyList<GameConfig> _games;
    private readonly AppConfig _config;

    public EditGameDialog(MainViewModel vm, GameConfig game)
    {
        InitializeComponent();
        _game = game;
        _games = vm.Config.Games;
        _config = vm.Config;
        NameBox.Text = game.Name;
        SaveBox.Text = game.Save;
        MaxBox.Text = game.MaxBackups.ToString();
        OneDriveCheck.IsChecked = game.HasMethod(Constants.MethodOneDrive);
        WebDavCheck.IsChecked = game.HasMethod(Constants.MethodWebDav);
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Localization.T("Set.PickFolder") };
        if (dialog.ShowDialog(this) == true)
            SaveBox.Text = dialog.FolderName;
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e) =>
        GameNameFeedback.Show(NameError, NameBox.Text, _games, self: _game);

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        // "%APPDATA%\Game\Saves" works as well as the full path.
        var save = FileUtil.ExpandSavePath(SaveBox.Text.Trim());
        if (name.Length == 0 || save.Length == 0)
        {
            MessageBox.Show(this, Localization.T("Edit.FillRequired"), Localization.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var nameError = GameNames.Validate(name, _games, self: _game);
        if (nameError != GameNameError.None)
        {
            MessageBox.Show(this, GameNames.Describe(nameError, name), Localization.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            NameBox.Focus();
            NameBox.SelectAll();
            return;
        }
        // Backups and restores act on the whole folder, so it has to be a game's own save folder.
        var pathError = SavePathPolicy.Validate(save, name, OneDriveCheck.IsChecked == true ? _config.CloudRoot : "");
        if (pathError != SavePathError.None)
        {
            MessageBox.Show(this, SavePathPolicy.Describe(pathError), Localization.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            SaveBox.Focus();
            SaveBox.SelectAll();
            return;
        }
        if (SavePathPolicy.OverlapProblem(save, name, _config.CloudRoot,
                _games.Where(g => !ReferenceEquals(g, _game))) is { } overlap)
        {
            MessageBox.Show(this, overlap, Localization.T("Common.Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
            SaveBox.Focus();
            return;
        }
        var methods = new List<string>();
        if (OneDriveCheck.IsChecked == true)
            methods.Add(Constants.MethodOneDrive);
        if (WebDavCheck.IsChecked == true)
            methods.Add(Constants.MethodWebDav);
        if (methods.Count == 0)
        {
            MessageBox.Show(this, Localization.T("Add.NoMethod"), Localization.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(MaxBox.Text, out var max) || max < 1 || max > 99)
        {
            MessageBox.Show(this, Localization.T("Edit.InvalidMax"), Localization.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _game.Name = name;
        _game.Save = save;
        _game.BackupMethods = methods;
        _game.MaxBackups = max;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
