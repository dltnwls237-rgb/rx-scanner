using System.Runtime.InteropServices.WindowsRuntime;
using RxScanner.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace RxScanner.Services;

/// <summary>
/// 100% offline OCR powered by built-in Windows.Media.Ocr (Korean language pack).
/// Zero external API calls or internet dependency.
/// </summary>
public sealed class WindowsOcrService
{
    private readonly OcrEngine _engine;
    private readonly OcrEngine _latinEngine;
    public string LanguageTag { get; }
    public string LatinLanguageTag { get; }

    public WindowsOcrService()
    {
        var koLang = new Language("ko");
        if (OcrEngine.IsLanguageSupported(koLang))
        {
            _engine = OcrEngine.TryCreateFromLanguage(koLang)
                ?? throw new InvalidOperationException("한국어 Windows OCR 엔진을 초기화할 수 없습니다.");
            LanguageTag = koLang.LanguageTag;
        }
        else
        {
            _engine = OcrEngine.TryCreateFromUserProfileLanguages()
                ?? throw new InvalidOperationException(
                    "Windows OCR 언어팩을 찾을 수 없습니다. Windows 설정에서 한국어 언어팩을 설치해 주세요.");
            LanguageTag = _engine.RecognizerLanguage.LanguageTag;
        }

        // Optional English/Latin engine for pure numeric cells (prevents Korean OCR from reading "01" as "이")
        OcrEngine? latin = null;
        foreach (string tag in new[] { "en-US", "en" })
        {
            var lang = new Language(tag);
            if (OcrEngine.IsLanguageSupported(lang))
            {
                latin = OcrEngine.TryCreateFromLanguage(lang);
                if (latin is not null) break;
            }
        }
        _latinEngine = latin ?? _engine;
        LatinLanguageTag = _latinEngine.RecognizerLanguage.LanguageTag;
    }

    public Task<OcrLayoutResult> RecognizeAsync(byte[] imageBytes, CancellationToken ct = default) =>
        RecognizeWithEngineAsync(_engine, LanguageTag, imageBytes, ct);

    /// <summary>
    /// Runs offline OCR using the English/Latin engine when installed (ideal for 9-digit insurance codes and numeric cells
    /// so adjacent digits like "01" are never misread as Korean "이"). Falls back to the primary engine if unavailable.
    /// </summary>
    public Task<OcrLayoutResult> RecognizeLatinAsync(byte[] imageBytes, CancellationToken ct = default) =>
        RecognizeWithEngineAsync(_latinEngine, LatinLanguageTag, imageBytes, ct);

    private static async Task<OcrLayoutResult> RecognizeWithEngineAsync(
        OcrEngine engine,
        string languageTag,
        byte[] imageBytes,
        CancellationToken ct)
    {
        using var ras = new InMemoryRandomAccessStream();
        await ras.WriteAsync(imageBytes.AsBuffer()).AsTask(ct);
        ras.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct);
        using var rawBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied).AsTask(ct);

        var ocrResult = await engine.RecognizeAsync(rawBitmap).AsTask(ct);

        var layout = new OcrLayoutResult
        {
            ImageWidth = rawBitmap.PixelWidth,
            ImageHeight = rawBitmap.PixelHeight,
            TextAngle = ocrResult.TextAngle,
            LanguageTag = languageTag
        };

        foreach (var line in ocrResult.Lines)
        {
            var words = line.Words.Select(w => new OcrWordBox
            {
                Text = w.Text,
                X = w.BoundingRect.X,
                Y = w.BoundingRect.Y,
                Width = w.BoundingRect.Width,
                Height = w.BoundingRect.Height
            }).ToList();

            if (words.Count == 0) continue;

            double minX = words.Min(w => w.X);
            double minY = words.Min(w => w.Y);
            double maxX = words.Max(w => w.Right);
            double maxY = words.Max(w => w.Bottom);

            layout.Lines.Add(new OcrLineBox
            {
                Text = line.Text,
                X = minX,
                Y = minY,
                Width = maxX - minX,
                Height = maxY - minY,
                Words = words
            });
        }

        // Ensure deterministic top-to-bottom, left-to-right ordering
        layout.Lines = layout.Lines
            .OrderBy(l => l.CenterY)
            .ThenBy(l => l.X)
            .ToList();

        return layout;
    }
}
