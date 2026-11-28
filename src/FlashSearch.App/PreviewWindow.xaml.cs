using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;

namespace FlashSearch.App;

public partial class PreviewWindow : Window
{
    private const int TextPreviewLimit = 1024 * 1024;
    private const int HexPreviewLimit = 128 * 1024;
    private const int ImagePreviewLimit = 16 * 1024 * 1024;
    private readonly string _path;

    public PreviewWindow(string path)
    {
        _path = path;
        InitializeComponent();
        Title = $"Preview — {System.IO.Path.GetFileName(path)}";
        PreviewPath.Text = path;
        Loaded += async (_, _) => await LoadPreviewAsync();
    }

    private async Task LoadPreviewAsync()
    {
        try
        {
            if (Directory.Exists(_path))
            {
                PreviewText.Text = "Folder preview is not available. Use Open to browse this folder.";
                PreviewStatus.Text = "Directory";
                return;
            }

            var extension = System.IO.Path.GetExtension(_path);
            if (IsArchiveExtension(extension))
            {
                PreviewText.Text = await Task.Run(() => BuildArchivePeek(_path));
                PreviewStatus.Text = "Archive peek · source handle closed";
                return;
            }

            var image = IsImageExtension(extension);
            var textFile = IsTextExtension(extension);
            var limit = image ? ImagePreviewLimit : textFile ? TextPreviewLimit : HexPreviewLimit;
            var (bytes, truncated) = await FileActionUtilities.ReadPreviewBytesAsync(_path, limit);
            if (image)
            {
                try
                {
                    using var stream = new MemoryStream(bytes, writable: false);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    PreviewImage.Source = bitmap;
                    PreviewImage.Visibility = Visibility.Visible;
                    PreviewText.Visibility = Visibility.Collapsed;
                    OcrActionsPanel.Visibility = Visibility.Visible;
                    PreviewStatus.Text = truncated ? "Image preview is limited to the first 16 MB." : "Image preview · source handle closed";
                    return;
                }
                catch (Exception exception) when (exception is NotSupportedException or IOException or InvalidOperationException)
                {
                    var hexSlice = bytes.Length > HexPreviewLimit ? bytes[..HexPreviewLimit] : bytes;
                    PreviewText.Text = ToHexPreview(hexSlice);
                    PreviewStatus.Text = bytes.Length > HexPreviewLimit
                        ? "Image decoder unavailable; showing first 128 KB hexadecimal preview."
                        : "Image decoder unavailable; showing a hexadecimal preview.";
                    return;
                }
            }

            var detectedEncoding = textFile
                ? SimdContentScanner.DetectEncoding(bytes.AsSpan(0, Math.Min(4096, bytes.Length)), out bool isBinary)
                : ContentEncodingMode.Utf8;
            if (textFile && (detectedEncoding != ContentEncodingMode.Utf8 || !bytes.Contains((byte)0)))
            {
                Encoding fallbackEncoding = detectedEncoding switch
                {
                    ContentEncodingMode.Utf16Le => Encoding.Unicode,
                    ContentEncodingMode.Utf16Be => Encoding.BigEndianUnicode,
                    _ => Encoding.UTF8
                };
                using var stream = new MemoryStream(bytes, writable: false);
                using var reader = new StreamReader(stream, fallbackEncoding, detectEncodingFromByteOrderMarks: true);
                PreviewText.Text = await reader.ReadToEndAsync();
                PreviewStatus.Text = truncated ? "Text preview is limited to the first 1 MB." : $"Text preview ({detectedEncoding}) · source handle closed";
            }
            else
            {
                PreviewText.Text = ToHexPreview(bytes);
                PreviewStatus.Text = truncated ? "Hex preview is limited to the first 128 KB." : "Hex preview · source handle closed";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            PreviewText.Text = $"Could not preview this item.\n\n{exception.Message}";
            PreviewStatus.Text = "The file could have moved or access may have changed.";
        }
    }

    private static string ToHexPreview(byte[] bytes)
    {
        var lines = new StringBuilder();
        for (var offset = 0; offset < bytes.Length; offset += 16)
        {
            lines.Append(offset.ToString("X8")).Append("  ");
            for (var index = 0; index < 16; index++)
            {
                if (offset + index < bytes.Length)
                {
                    lines.Append(bytes[offset + index].ToString("X2"));
                }
                else
                {
                    lines.Append("  ");
                }

                if (index < 15) lines.Append(' ');
            }

            lines.Append("  ");
            for (var index = 0; index < 16 && offset + index < bytes.Length; index++)
            {
                var value = bytes[offset + index];
                lines.Append(value is >= 32 and < 127 ? (char)value : '.');
            }
            lines.AppendLine();
        }

        return lines.ToString();
    }

    private async void OnExtractOcrClick(object sender, RoutedEventArgs e)
    {
        ExtractOcrButton.IsEnabled = false;
        PreviewStatus.Text = "Running Windows OCR…";
        try
        {
            var extractor = new FlashSearch.App.Plugins.WindowsMediaOcrExtractor();
            string? text = await extractor.ExtractTextAsync(_path);
            if (string.IsNullOrWhiteSpace(text))
            {
                PreviewStatus.Text = "No readable text detected in this image.";
                return;
            }

            PreviewText.Text = text;
            PreviewText.Visibility = Visibility.Visible;
            PreviewImage.Visibility = Visibility.Collapsed;
            CopyOcrButton.Visibility = Visibility.Visible;
            PreviewStatus.Text = $"OCR extracted {text.Length:N0} characters · select or copy below.";
        }
        catch (Exception ex)
        {
            PreviewStatus.Text = $"OCR failed: {ex.Message}";
        }
        finally
        {
            ExtractOcrButton.IsEnabled = true;
        }
    }

    private void OnCopyOcrClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(PreviewText.Text))
        {
            Clipboard.SetText(PreviewText.Text);
            PreviewStatus.Text = "Copied OCR text to clipboard.";
        }
    }

    private static bool IsArchiveExtension(string extension) => extension.ToLowerInvariant() is
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".tgz" or ".xz" or ".bz2";

    private static string BuildArchivePeek(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var archive = SharpCompress.Archives.ArchiveFactory.Open(stream);
            var sb = new StringBuilder();
            int count = 0;
            long totalSize = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory) continue;
                totalSize += entry.Size;
                if (count < 500)
                {
                    sb.AppendLine($"{entry.Key}  ({SearchResultItem.FormatFileSize(entry.Size)})");
                }
                count++;
            }

            string header = $"Archive entries: {count:N0} · Uncompressed: {SearchResultItem.FormatFileSize(totalSize)}\n" +
                            new string('─', 56) + "\n";
            if (count > 500)
            {
                sb.AppendLine($"\n… and {count - 500:N0} more entries.");
            }
            return count == 0 ? "Archive is empty." : header + sb;
        }
        catch (Exception ex)
        {
            return $"Unable to inspect archive.\n\n{ex.Message}";
        }
    }

    private static bool IsImageExtension(string extension) => extension.ToLowerInvariant() is
        ".bmp" or ".gif" or ".jpeg" or ".jpg" or ".png" or ".tif" or ".tiff" or ".webp";

    private static bool IsTextExtension(string extension) => extension.ToLowerInvariant() is
        ".c" or ".cpp" or ".cs" or ".css" or ".go" or ".html" or ".ini" or ".java" or ".js" or
        ".json" or ".log" or ".md" or ".ps1" or ".py" or ".rs" or ".sql" or ".toml" or ".ts" or
        ".svg" or ".tsx" or ".txt" or ".xml" or ".yaml" or ".yml";
}
