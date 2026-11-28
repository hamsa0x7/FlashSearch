using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace FlashSearch.App;

public partial class DriveSettingsDialog : Window
{
    public string? MountedFolder => string.IsNullOrWhiteSpace(FolderPathInput.Text) ? null : FolderPathInput.Text.Trim();
    public string? OAuthClientPath => string.IsNullOrWhiteSpace(OAuthPathInput.Text) ? null : OAuthPathInput.Text.Trim();

    public DriveSettingsDialog(string? mountedFolder, string? oauthClientPath)
    {
        InitializeComponent();
        FolderPathInput.Text = mountedFolder ?? string.Empty;
        OAuthPathInput.Text = oauthClientPath ?? string.Empty;
    }

    private void OnBrowseFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose your mounted Google Drive folder" };
        if (Directory.Exists(FolderPathInput.Text)) dialog.InitialDirectory = FolderPathInput.Text;
        if (dialog.ShowDialog(this) == true) FolderPathInput.Text = dialog.FolderName;
    }

    private void OnBrowseOAuthClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose your Google Desktop OAuth client JSON",
            Filter = "JSON files (*.json)|*.json",
            CheckFileExists = true
        };
        if (File.Exists(OAuthPathInput.Text)) dialog.InitialDirectory = Path.GetDirectoryName(OAuthPathInput.Text);
        if (dialog.ShowDialog(this) == true) OAuthPathInput.Text = dialog.FileName;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (MountedFolder is { } folder && !Directory.Exists(folder))
        {
            ValidationText.Text = "The mounted Drive folder does not exist.";
            return;
        }

        if (OAuthClientPath is { } oauthPath && !File.Exists(oauthPath))
        {
            ValidationText.Text = "The OAuth client JSON file does not exist.";
            return;
        }

        DialogResult = true;
    }
}
