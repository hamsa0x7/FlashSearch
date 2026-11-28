using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlashSearch.Core.Services;

namespace FlashSearch.App;

public partial class ToolsActionDialog : Window
{
    private readonly IReadOnlyList<string> _targetFiles;
    private readonly DispatcherTimer _clockTimer;
    private readonly string _scratchpadPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FlashSearch",
        "scratchpad.txt");
    private bool _loadingScratchpad;

    public ToolsActionDialog(IReadOnlyList<string> targetFiles, int initialTabIndex = 0)
    {
        _targetFiles = targetFiles;
        InitializeComponent();
        TargetSummaryText.Text = $"{targetFiles.Count} target file{(targetFiles.Count == 1 ? string.Empty : "s")} selected";
        ToolsTabControl.SelectedIndex = Math.Clamp(initialTabIndex, 0, ToolsTabControl.Items.Count - 1);

        LoadScratchpad();
        UpdateClock();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
        Closed += (_, _) => _clockTimer.Stop();
    }

    private void UpdateClock()
    {
        var local = DateTime.Now;
        var utc = DateTime.UtcNow;
        DualClockText.Text = $"Local: {local:yyyy-MM-dd HH:mm:ss}   |   UTC: {utc:yyyy-MM-dd HH:mm:ss}";
    }

    private void LoadScratchpad()
    {
        _loadingScratchpad = true;
        try
        {
            if (File.Exists(_scratchpadPath))
            {
                ScratchpadBox.Text = File.ReadAllText(_scratchpadPath);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to load scratchpad: {ex.Message}");
        }
        finally
        {
            _loadingScratchpad = false;
        }
    }

    private void OnScratchpadTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingScratchpad) return;
        try
        {
            var dir = Path.GetDirectoryName(_scratchpadPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(_scratchpadPath, ScratchpadBox.Text);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to save scratchpad: {ex.Message}");
        }
    }

    private void OnComputeHashesClick(object sender, RoutedEventArgs e)
    {
        if (_targetFiles.Count == 0)
        {
            HashOutputBox.Text = "No files selected or stashed.";
            return;
        }

        var algoName = (HashAlgorithmBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "SHA256";
        var algo = algoName switch
        {
            "MD5" => HashAlgorithmName.MD5,
            "SHA1" => HashAlgorithmName.SHA1,
            _ => HashAlgorithmName.SHA256
        };

        var sb = new StringBuilder();
        foreach (var file in _targetFiles.Where(File.Exists))
        {
            try
            {
                var hash = FileActionUtilities.ComputeChecksum(file, algo);
                sb.AppendLine($"{Path.GetFileName(file)}: {hash}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"{Path.GetFileName(file)}: ERROR ({ex.Message})");
            }
        }

        HashOutputBox.Text = sb.ToString();
    }

    private void OnCopyHashOutputClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(HashOutputBox.Text))
        {
            try
            {
                Clipboard.SetText(HashOutputBox.Text);
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                HashOutputBox.Text = $"Clipboard is busy: {ex.Message}{Environment.NewLine}{HashOutputBox.Text}";
            }
        }
    }

    private void OnBulkRenameClick(object sender, RoutedEventArgs e)
    {
        if (_targetFiles.Count == 0)
        {
            RenameStatusText.Text = "No files selected or stashed.";
            return;
        }

        var (renamed, errors) = FileActionUtilities.BulkRename(
            _targetFiles,
            RenameFindBox.Text,
            RenameReplaceBox.Text,
            RenamePrefixBox.Text,
            RenameSuffixBox.Text);

        RenameStatusText.Text = errors.Count == 0
            ? $"Renamed {renamed} file{(renamed == 1 ? string.Empty : "s")}."
            : $"Renamed {renamed} file(s); {errors.Count} error(s): {errors[0]}";
    }

    private void OnConvertImagesClick(object sender, RoutedEventArgs e)
    {
        var format = (ConvertFormatBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "PNG";
        int converted = 0;
        int failed = 0;

        foreach (var file in _targetFiles.Where(File.Exists))
        {
            try
            {
                var decoder = BitmapDecoder.Create(new Uri(file), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapEncoder encoder = format switch
                {
                    "JPG" => new JpegBitmapEncoder { QualityLevel = 92 },
                    "BMP" => new BmpBitmapEncoder(),
                    _ => new PngBitmapEncoder()
                };
                encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));

                var outExt = format.ToLowerInvariant();
                var outPath = Path.Combine(
                    Path.GetDirectoryName(file) ?? string.Empty,
                    $"{Path.GetFileNameWithoutExtension(file)}_converted.{outExt}");

                using var outStream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
                encoder.Save(outStream);
                converted++;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        ConvertStatusText.Text = $"Converted {converted} image(s) to {format}" + (failed > 0 ? $" ({failed} skipped/failed)." : ".");
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
