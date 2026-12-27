using System.Windows;
using GameCloudSync.Core.Services;
using Localization = GameCloudSync.Core.Services.Localization;

namespace GameCloudSync.App.Views;

public partial class SourcePickerDialog : Window
{
    /// <param name="title">The window title; by default the one for picking a download source.</param>
    /// <param name="cancelText">The label of the button that picks nothing; by default "Cancel".</param>
    public SourcePickerDialog(List<string>? options, string? prompt = null, string? title = null, string? cancelText = null)
    {
        InitializeComponent();
        Options = options ??
                  new List<string> { Localization.T("Pick.OneDriveFirst"), Localization.T("Pick.WebDavFirst") };
        PromptText = prompt ?? (options is null
            ? Localization.T("Pick.BatchPrompt")
            : Localization.T("Pick.SinglePrompt"));
        TitleText = title ?? Localization.T("Pick.Title");
        CancelText = cancelText ?? Localization.T("Common.Cancel");
        DataContext = this;
    }

    public List<string> Options { get; }
    public string PromptText { get; }
    public string TitleText { get; }
    public string CancelText { get; }
    public string? Result { get; private set; }
    public int SelectedIndex { get; private set; } = -1;

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        Result = (string)button.Content;
        // Two snapshots can have the same displayed time and size. Use the clicked row, not the caption.
        var row = System.Windows.Controls.ItemsControl.ContainerFromElement(ChoiceList, button);
        if (row == null) return;
        SelectedIndex = ChoiceList.ItemContainerGenerator.IndexFromContainer(row);
        if (SelectedIndex < 0) return;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
