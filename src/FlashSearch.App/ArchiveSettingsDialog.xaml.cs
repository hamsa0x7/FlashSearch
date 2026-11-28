using System.Windows;
using System.Windows.Controls;

namespace FlashSearch.App;

public partial class ArchiveSettingsDialog : Window
{
    public bool EncryptByDefault => EncryptByDefaultCheckBox.IsChecked == true;
    public int CompressionLevel => int.TryParse((CompressionComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var level)
        ? level
        : 6;

    public ArchiveSettingsDialog(bool encryptByDefault, int compressionLevel)
    {
        InitializeComponent();
        EncryptByDefaultCheckBox.IsChecked = encryptByDefault;
        CompressionComboBox.SelectedIndex = compressionLevel switch
        {
            <= 3 => 0,
            >= 8 => 2,
            _ => 1
        };
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
