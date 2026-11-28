using System.IO;
using FlashSearch.Core.Plugins;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace FlashSearch.App.Plugins;

internal sealed class WindowsMediaOcrExtractor : IOcrTextExtractor
{
    private readonly Lazy<OcrEngine?> _engine = new(() => OcrEngine.TryCreateFromUserProfileLanguages());

    public async Task<string?> ExtractTextAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        var engine = _engine.Value;
        if (engine is null || !File.Exists(imagePath))
        {
            return null;
        }

        await using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var randomAccess = stream.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(randomAccess).AsTask(cancellationToken).ConfigureAwait(false);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
            .AsTask(cancellationToken).ConfigureAwait(false);
        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
        return result?.Text;
    }
}
