using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace FlashSearch.App;

public partial class PreviewWindow : Window
{
    private const int TextPreviewLimit = 1024 * 1024;
    private const int HexPreviewLimit = 128 * 1024;
    private const int ImagePreviewLimit = 16 * 1024 * 1024;
    private const int PdfPreviewLimit = 32 * 1024 * 1024;
    private const int MaxPdfPages = 10;

    private readonly string _path;
    private readonly IReadOnlyList<ContentMatchOccurrence>? _occurrences;

    public PreviewWindow(string path, IReadOnlyList<ContentMatchOccurrence>? occurrences = null)
    {
        _path = path;
        _occurrences = occurrences;
        InitializeComponent();
        Title = $"Preview — {System.IO.Path.GetFileName(path)}";
        PreviewPath.Text = path;
        Loaded += async (_, _) => await LoadPreviewAsync();
        Closed += (_, _) =>
        {
            try
            {
                PreviewMedia.Stop();
                PreviewMedia.Source = null;
            }
            catch { }
        };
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

            if (IsMediaExtension(extension))
            {
                PreviewText.Visibility = Visibility.Collapsed;
                PreviewMediaPanel.Visibility = Visibility.Visible;
                PreviewMedia.Source = new Uri(_path, UriKind.Absolute);
                PreviewMedia.Play();
                PreviewStatus.Text = $"Media preview ({extension.ToUpperInvariant().TrimStart('.')})";
                return;
            }

            if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                await LoadPdfPreviewAsync();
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
                string content = await reader.ReadToEndAsync();

                if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase) && (_occurrences is null || _occurrences.Count == 0))
                {
                    PreviewMarkdown.Document = BuildMarkdownDocument(content);
                    PreviewMarkdown.Visibility = Visibility.Visible;
                    PreviewText.Visibility = Visibility.Collapsed;
                    PreviewStatus.Text = truncated ? "Markdown preview (first 1 MB) · source handle closed" : "Markdown preview · source handle closed";
                    return;
                }

                PreviewText.Text = content;
                PreviewStatus.Text = truncated ? "Text preview is limited to the first 1 MB." : $"Text preview ({detectedEncoding}) · source handle closed";
                PopulateOccurrenceJumpBar();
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

    private async Task LoadPdfPreviewAsync()
    {
        try
        {
            var (bytes, truncated) = await FileActionUtilities.ReadPreviewBytesAsync(_path, PdfPreviewLimit);
            using var memStream = new InMemoryRandomAccessStream();
            await memStream.WriteAsync(bytes.AsBuffer());
            memStream.Seek(0);

            var pdf = await PdfDocument.LoadFromStreamAsync(memStream);
            uint pagesToRender = Math.Min(pdf.PageCount, MaxPdfPages);

            PreviewText.Visibility = Visibility.Collapsed;
            PreviewPdfScroll.Visibility = Visibility.Visible;
            PreviewPdfPages.Children.Clear();

            for (uint i = 0; i < pagesToRender; i++)
            {
                using var page = pdf.GetPage(i);
                using var pageStream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(pageStream);
                pageStream.Seek(0);

                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = pageStream.AsStreamForRead();
                bitmap.EndInit();
                bitmap.Freeze();

                PreviewPdfPages.Children.Add(new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    MaxWidth = 780,
                    Margin = new Thickness(0, 0, 0, 12)
                });
            }

            PreviewStatus.Text = pdf.PageCount > MaxPdfPages || truncated
                ? $"PDF preview (showing {pagesToRender} of {pdf.PageCount} pages) · source handle closed"
                : $"PDF preview ({pdf.PageCount} pages) · source handle closed";
        }
        catch (Exception ex)
        {
            PreviewText.Visibility = Visibility.Visible;
            PreviewPdfScroll.Visibility = Visibility.Collapsed;
            PreviewText.Text = $"PDF preview unavailable.\n\n{ex.Message}";
            PreviewStatus.Text = "PDF preview error";
        }
    }

    internal static FlowDocument BuildMarkdownDocument(string markdown)
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(215, 223, 233)),
            PagePadding = new Thickness(8)
        };

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        bool inCodeBlock = false;
        var codeSb = new StringBuilder();

        foreach (string line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeBlock)
                {
                    inCodeBlock = true;
                    codeSb.Clear();
                }
                else
                {
                    inCodeBlock = false;
                    doc.Blocks.Add(new Paragraph(new Run(codeSb.ToString().TrimEnd()))
                    {
                        FontFamily = new FontFamily("Cascadia Code, Consolas"),
                        FontSize = 12,
                        Background = new SolidColorBrush(Color.FromRgb(18, 28, 38)),
                        Padding = new Thickness(10),
                        Margin = new Thickness(0, 4, 0, 8)
                    });
                }
                continue;
            }

            if (inCodeBlock)
            {
                codeSb.AppendLine(line);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                doc.Blocks.Add(new Paragraph(new Run(line[4..])) { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252)), Margin = new Thickness(0, 10, 0, 4) });
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                doc.Blocks.Add(new Paragraph(new Run(line[3..])) { FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)), Margin = new Thickness(0, 12, 0, 4) });
            }
            else if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                doc.Blocks.Add(new Paragraph(new Run(line[2..])) { FontSize = 20, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 6, 0, 8) });
            }
            else if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) || line.TrimStart().StartsWith("* ", StringComparison.Ordinal))
            {
                string trimmed = line.TrimStart()[2..];
                doc.Blocks.Add(new Paragraph(new Run($"• {trimmed}")) { Margin = new Thickness(14, 2, 0, 2) });
            }
            else
            {
                doc.Blocks.Add(new Paragraph(new Run(line)) { Margin = new Thickness(0, 3, 0, 4) });
            }
        }

        return doc;
    }

    private void PopulateOccurrenceJumpBar()
    {
        if (_occurrences is null || _occurrences.Count == 0) return;
        OccurrenceBar.Visibility = Visibility.Visible;
        OccurrenceCombo.ItemsSource = _occurrences
            .Select((o, idx) => new OccurrenceChoice(idx, o, $"#{idx + 1} · L{o.LineNumber}:C{o.ColumnNumber} — {o.Before}{o.MatchText}{o.After}"))
            .ToArray();
        OccurrenceCombo.DisplayMemberPath = nameof(OccurrenceChoice.Label);
        OccurrenceCombo.SelectedIndex = 0;
    }

    private sealed record OccurrenceChoice(int Index, ContentMatchOccurrence Occurrence, string Label);

    private void OnOccurrenceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OccurrenceCombo.SelectedItem is not OccurrenceChoice choice) return;
        JumpToLine(choice.Occurrence.LineNumber, choice.Occurrence.ColumnNumber, choice.Occurrence.MatchText.Length);
    }

    private void JumpToLine(int lineNumber, int columnNumber, int matchLength)
    {
        if (lineNumber <= 0 || string.IsNullOrEmpty(PreviewText.Text)) return;
        int lineIdx = Math.Max(0, lineNumber - 1);
        if (lineIdx >= PreviewText.LineCount) return;

        int lineStart = PreviewText.GetCharacterIndexFromLineIndex(lineIdx);
        int caret = Math.Min(PreviewText.Text.Length, lineStart + Math.Max(0, columnNumber - 1));
        PreviewText.Focus();
        PreviewText.Select(caret, Math.Min(matchLength, Math.Max(0, PreviewText.Text.Length - caret)));
        PreviewText.ScrollToLine(lineIdx);
    }

    private void OnMediaPlayClick(object sender, RoutedEventArgs e) => PreviewMedia.Play();
    private void OnMediaPauseClick(object sender, RoutedEventArgs e) => PreviewMedia.Pause();
    private void OnMediaStopClick(object sender, RoutedEventArgs e) => PreviewMedia.Stop();
    private void OnPreviewMediaFailed(object? sender, ExceptionRoutedEventArgs e) =>
        PreviewStatus.Text = $"Media playback failed: {e.ErrorException?.Message ?? "Unsupported codec"}";

    internal static string ToHexPreview(byte[] bytes)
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

    internal static bool IsArchiveExtension(string extension) => extension.ToLowerInvariant() is
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".tgz" or ".xz" or ".bz2";

    internal static bool IsMediaExtension(string extension) => extension.ToLowerInvariant() is
        ".mp3" or ".wav" or ".wma" or ".m4a" or ".flac" or ".aac" or ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm";

    internal static string BuildArchivePeek(string path)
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

    internal static bool IsImageExtension(string extension) => extension.ToLowerInvariant() is
        ".bmp" or ".gif" or ".jpeg" or ".jpg" or ".png" or ".tif" or ".tiff" or ".webp";

    internal static bool IsTextExtension(string extension) => extension.ToLowerInvariant() is
        ".c" or ".cpp" or ".cs" or ".css" or ".go" or ".html" or ".ini" or ".java" or ".js" or
        ".json" or ".log" or ".md" or ".ps1" or ".py" or ".rs" or ".sql" or ".toml" or ".ts" or
        ".svg" or ".tsx" or ".txt" or ".xml" or ".yaml" or ".yml";
}
