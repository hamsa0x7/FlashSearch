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

        using var setupMutex = new System.Threading.Mutex(false, @"Local\FlashSearch.Setup.Mutex", out bool createdNew);
        if (!createdNew)
        {
            try
            {
                if (!setupMutex.WaitOne(0))
                {
                    StatusText.Text = "Another FlashSearch Setup instance is already running.";
                    return;
                }
            }
            catch (System.Threading.AbandonedMutexException) { }
        }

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
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = exePath, UseShellExecute = true });
                }
                catch (Exception launchEx)
                {
                    System.Diagnostics.Trace.TraceWarning($"Post-install launch failed: {launchEx.Message}");
                    MessageBox.Show(this,
                        $"FlashSearch was installed, but could not be launched automatically:\n{launchEx.Message}",
                        "FlashSearch Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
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
        string stagingDir = Path.Combine(Path.GetTempPath(), $"FlashSearch_Stage_{Guid.NewGuid():N}");
        var installedFiles = new List<string>();
        var createdShortcuts = new List<string>();

        try
        {
            Directory.CreateDirectory(stagingDir);

            using var payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FlashSearch.Payload.zip")
                ?? throw new InvalidOperationException("Embedded payload not found.");
            using var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read);
            archive.ExtractToDirectory(stagingDir, overwriteFiles: true);

            string stagedExe = Path.Combine(stagingDir, "FlashSearch.exe");
            if (!File.Exists(stagedExe))
            {
                throw new InvalidOperationException("Staged payload validation failed: FlashSearch.exe is missing.");
            }

            Directory.CreateDirectory(installDir);
            foreach (string stagedFile in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(stagingDir, stagedFile);
                string destFile = Path.Combine(installDir, relative);
                string? destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }
                File.Copy(stagedFile, destFile, overwrite: true);
                installedFiles.Add(destFile);
            }

            var exePath = Path.Combine(installDir, "FlashSearch.exe");
            if (createStartMenu)
            {
                var startMenuDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FlashSearch");
                Directory.CreateDirectory(startMenuDir);
                string startLnk = Path.Combine(startMenuDir, "FlashSearch.lnk");
                CreateShortcut(startLnk, exePath, installDir);
                createdShortcuts.Add(startLnk);
            }

            if (createDesktop)
            {
                var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string desktopLnk = Path.Combine(desktopDir, "FlashSearch.lnk");
                CreateShortcut(desktopLnk, exePath, installDir);
                createdShortcuts.Add(desktopLnk);
            }

            var manifestPath = Path.Combine(installDir, "install-manifest.txt");
            var uninstallCmd = Path.Combine(installDir, "Uninstall.cmd");
            installedFiles.Add(manifestPath);
            installedFiles.Add(uninstallCmd);

            File.WriteAllLines(manifestPath, installedFiles.Concat(createdShortcuts));

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("taskkill /F /IM FlashSearch.exe >nul 2>&1");
            sb.AppendLine("timeout /t 1 /nobreak >nul");
            foreach (string sc in createdShortcuts)
            {
                sb.AppendLine($"if exist \"{sc}\" del /F /Q \"{sc}\"");
            }
            foreach (string file in installedFiles)
            {
                if (!string.Equals(file, uninstallCmd, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"if exist \"{file}\" del /F /Q \"{file}\"");
                }
            }
            sb.AppendLine("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\FlashSearch\" /f >nul 2>&1");
            sb.AppendLine($"start /b \"\" cmd /c \"timeout /t 1 /nobreak >nul & del /F /Q \"{uninstallCmd}\" & rmdir \"{installDir}\" >nul 2>&1\"");
            File.WriteAllText(uninstallCmd, sb.ToString());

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
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
            }
            catch (IOException ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to clean staging dir '{stagingDir}': {ex.Message}");
            }
        }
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
