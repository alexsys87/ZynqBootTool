using ZynqBootTool.App.Localization;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace ZynqBootTool.App.Services;

/// <summary>Confirmation dialogs as Fluent ContentDialog shown in MainWindow's ContentDialogHost.</summary>
public sealed class DialogService
{
    private readonly IContentDialogService _contentDialogs;

    public DialogService(IContentDialogService contentDialogs) => _contentDialogs = contentDialogs;

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText, bool destructive = false, string? closeText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new System.Windows.Controls.TextBlock { Text = message, TextWrapping = System.Windows.TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText ?? Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };

        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary;
    }

    /// <summary>Open-file dialog; null when cancelled.</summary>
    public string? OpenFile(string filter, string? title = null, string? initialDirectory = null)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = filter, Title = title ?? "", CheckFileExists = true };
        if (initialDirectory is not null && System.IO.Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }

        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    /// <summary>Save-file dialog; returns the path and the 1-based index of the chosen filter.</summary>
    public (string Path, int FilterIndex)? SaveFile(string filter, string fileName, string? initialDirectory = null)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = filter, FileName = fileName, OverwritePrompt = true };
        if (initialDirectory is not null && System.IO.Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }

        return dlg.ShowDialog() == true ? (dlg.FileName, dlg.FilterIndex) : null;
    }

    /// <summary>Folder picker; null when cancelled.</summary>
    public string? PickFolder(string? title = null)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = title ?? "" };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }
}
