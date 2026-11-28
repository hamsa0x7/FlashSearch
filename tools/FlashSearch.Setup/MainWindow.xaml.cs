using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace FlashSearch.Setup;

public partial class MainWindow : Window
{
    private bool _isInstalling;

    public MainWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "FlashSearch");
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose FlashSearch installation folder" };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            InstallPathBox.Text = dialog.FolderName;
        }
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        string installDir;
        try
        {
            installDir = ResolveAppInstallDirectory(InstallPathBox.Text.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Invalid install folder: {ex.Message}";
            return;
        }

        if (string.IsNullOrWhiteSpace(installDir))
        {
            StatusText.Text = "Please choose a valid install folder.";
            return;
        }
        InstallPathBox.Text = installDir;

        _isInstalling = true;
        InstallButton.IsEnabled = false;
        InstallProgress.Visibility = Visibility.Visible;
        InstallProgress.IsIndeterminate = true;
        StatusText.Text = "Installing FlashSearch…";

        try
        {
            foreach (var proc in Process.GetProcessesByName("FlashSearch"))
            {
                try
                {
                    string? procPath = proc.MainModule?.FileName;
                    if (string.IsNullOrEmpty(procPath) ||
                        procPath.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(3000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    System.Diagnostics.Trace.TraceWarning($"Unable to terminate FlashSearch process {proc.Id}: {ex.Message}");
                }
            }

            var createStartMenu = StartMenuCheckBox.IsChecked == true;
            var createDesktop = DesktopCheckBox.IsChecked == true;
            var launchAfter = LaunchCheckBox.IsChecked == true;

            await Task.Run(() => PerformInstall(installDir, createStartMenu, createDesktop));

            _isInstalling = false;
            InstallProgress.IsIndeterminate = false;
            InstallProgress.Value = 100;
            StatusText.Text = "Installation complete.";

            var exePath = Path.Combine(installDir, "FlashSearch.exe");
            if (launchAfter && File.Exists(exePath))
            {
                Process.Start(new ProcessStartInfo { FileName = exePath, UseShellExecute = true });
            }

            Close();
        }
        catch (Exception ex)
        {
            _isInstalling = false;
            InstallProgress.Visibility = Visibility.Collapsed;
            InstallButton.IsEnabled = true;
            StatusText.Text = $"Install failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "FlashSearch Setup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string ResolveAppInstallDirectory(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
        string full = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(full);
        return string.Equals(leaf, "FlashSearch", StringComparison.OrdinalIgnoreCase)
            ? full
            : Path.Combine(full, "FlashSearch");
    }

    private static void PerformInstall(string installDir, bool createStartMenu, bool createDesktop)
    {
        Directory.CreateDirectory(installDir);

        using var payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FlashSearch.Payload.zip")
            ?? throw new InvalidOperationException("Embedded payload not found.");
        using var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read);
        archive.ExtractToDirectory(installDir, overwriteFiles: true);

        var exePath = Path.Combine(installDir, "FlashSearch.exe");
        if (createStartMenu)
        {
            var startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FlashSearch");
            Directory.CreateDirectory(startMenuDir);
            CreateShortcut(Path.Combine(startMenuDir, "FlashSearch.lnk"), exePath, installDir);
        }

        if (createDesktop)
        {
            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateShortcut(Path.Combine(desktopDir, "FlashSearch.lnk"), exePath, installDir);
        }

        var uninstallCmd = Path.Combine(installDir, "Uninstall.cmd");
        var startMenuFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FlashSearch");
        var desktopShortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FlashSearch.lnk");
        File.WriteAllText(uninstallCmd,
            $"@echo off\r\n" +
            $"taskkill /F /IM FlashSearch.exe >nul 2>&1\r\n" +
            $"if exist \"{startMenuFolder}\" rmdir /S /Q \"{startMenuFolder}\"\r\n" +
            $"if exist \"{desktopShortcut}\" del /F /Q \"{desktopShortcut}\"\r\n" +
            $"reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\FlashSearch\" /f >nul 2>&1\r\n" +
            $"start /b \"\" cmd /c \"timeout /t 1 /nobreak >nul & rmdir /S /Q \"{installDir}\"\"\r\n");

        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\FlashSearch");
        key.SetValue("DisplayName", "FlashSearch");
        key.SetValue("DisplayVersion", "1.0.0");
        key.SetValue("Publisher", "FlashSearch");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", exePath);
        key.SetValue("UninstallString", $"cmd.exe /c \"{uninstallCmd}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell COM object is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDir;
        shortcut.Description = "FlashSearch Desktop File Search";
        shortcut.Save();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_isInstalling)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        Close();
    }
}
