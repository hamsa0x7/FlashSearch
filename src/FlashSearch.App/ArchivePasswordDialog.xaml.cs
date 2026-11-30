using System.Windows;

namespace FlashSearch.App;

public partial class ArchivePasswordDialog : Window
{
    public string? ArchivePassword => EncryptCheckBox.IsChecked == true ? PasswordInput.Password : null;

    public ArchivePasswordDialog(bool encryptByDefault = true)
    {
        InitializeComponent();
        EncryptCheckBox.IsChecked = encryptByDefault;
        PasswordInput.Focus();
    }

    private void OnEncryptionChanged(object sender, RoutedEventArgs e)
    {
        PasswordFields.Visibility = EncryptCheckBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ValidationText.Text = string.Empty;
    }

    private void OnCreateClick(object sender, RoutedEventArgs e)
    {
        if (EncryptCheckBox.IsChecked == true)
        {
            if (PasswordInput.Password.Length < 12)
            {
                ValidationText.Text = "Use a password with at least 12 characters.";
                return;
            }

            if (!string.Equals(PasswordInput.Password, ConfirmPasswordInput.Password, System.StringComparison.Ordinal))
            {
                ValidationText.Text = "The passwords do not match.";
                return;
            }
        }

        DialogResult = true;
    }
}
