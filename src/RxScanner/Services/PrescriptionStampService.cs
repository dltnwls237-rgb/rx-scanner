using RxScanner.Models;
using SkiaSharp;

namespace RxScanner.Services;

/// <summary>
/// 100% offline pharmacy dispensing stamp (조제확인 도장) overlay &amp; preview/print service.
/// - Stores the pharmacist's uploaded stamp image (JPG/PNG) locally ONLY at local_stamp.png (gitignored).
/// - Removes near-white background tint and blends with SKBlendMode.Multiply so prescription table lines stay crisp.
/// - Draws the dispensing date (e.g. "2026. 12. 10") dynamically into the middle band of the stamp.
/// - Keeps only the latest scanned prescription image in RAM (never logged, never transmitted externally)
///   for instant live preview and A4 printing.
/// </summary>
public sealed class PrescriptionStampService
{
    private readonly object _lock = new();
    private byte[]? _latestScanImageBytes;
    private string _latestScanId = string.Empty;
    private byte[]? _cachedCleanedStampPng;
    private SKColor _sampledInkColor = new(58, 86, 178); // classic Korean pharmacy stamp blue

    public string StampFilePath => Path.Combine(AppContext.BaseDirectory, "local_stamp.png");
    public bool HasStamp => File.Exists(StampFilePath);

    public bool HasLatestScan
    {
        get
        {
            lock (_lock) return _latestScanImageBytes is { Length: > 0 };
        }
    }

    public string LatestScanId
    {
        get
        {
            lock (_lock) return _latestScanId;
        }
    }

    public (bool Success, string Message, int Width, int Height) SaveUploadedStamp(byte[] rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
            return (false, "업로드된 도장 이미지가 비어 있습니다.", 0, 0);

        using var decoded = SKBitmap.Decode(rawBytes);
        if (decoded is null || decoded.Width < 20 || decoded.Height < 20)
            return (false, "JPG 또는 PNG 이미지 파일만 등록할 수 있습니다.", 0, 0);

        // Normalize to clean RGBA, pushing near-white paper tint to pure white for clean Multiply blending
        using var cleaned = CleanStampBackground(decoded, out SKColor sampledColor);
        using var img = SKImage.FromBitmap(cleaned);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        byte[] pngBytes = data.ToArray();

        lock (_lock)
        {
            string? dir = Path.GetDirectoryName(StampFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(StampFilePath, pngBytes);
            _cachedCleanedStampPng = pngBytes;
            _sampledInkColor = sampledColor;
        }

        return (true, $"도장 이미지 등록 완료 ({decoded.Width}×{decoded.Height}px)", decoded.Width, decoded.Height);
    }

    public void DeleteStamp()
    {
        lock (_lock)
        {
            if (File.Exists(StampFilePath))
            {
                try { File.Delete(StampFilePath); } catch { }
            }
            _cachedCleanedStampPng = null;
        }
    }

    public void SetLatestScanImage(byte[] imageBytes, string scanId)
    {
        if (imageBytes is null || imageBytes.Length == 0) return;
        lock (_lock)
        {
            _latestScanImageBytes = imageBytes;
            _latestScanId = scanId;
        }
    }

    public byte[]? GetLatestScanImageBytes()
    {
        lock (_lock)
        {
            return _latestScanImageBytes;
        }
    }

    public void ClearLatestScan()
    {
        lock (_lock)
        {
            _latestScanImageBytes = null;
            _latestScanId = string.Empty;
        }
    }

    /// <summary>
    /// Renders the uploaded stamp image with the dynamic date drawn in its middle band (for stamp preview thumbnail).
    /// </summary>
    public byte[]? RenderStampOnlyPreviewPng(AppSettings settings, string? overrideDate = null)
    {
        byte[]? stampPng = GetStampPngBytes(out SKColor sampledColor);
        if (stampPng is null) return null;

        using var stampBmp = SKBitmap.Decode(stampPng);
        if (stampBmp is null) return null;

        using var surface = RenderStampWithDateSurface(stampBmp, stampBmp.Width, stampBmp.Height, settings, sampledColor, overrideDate);
        using var img = surface.Snapshot();
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    /// <summary>
    /// Composites the pharmacy dispensing stamp (+ dynamic date) onto the bottom 조제내역 section of a prescription image.
    /// Uses SKBlendMode.Multiply so white stamp background becomes 100% transparent over prescription lines.
    /// </summary>
    public byte[]? CompositeStampOnPrescription(
        byte[] prescriptionImageBytes,
        AppSettings settings,
        string? overrideDate = null,
        bool asPng = false)
    {
        if (prescriptionImageBytes is null || prescriptionImageBytes.Length == 0) return null;

        using var rxBmp = SKBitmap.Decode(prescriptionImageBytes);
        if (rxBmp is null || rxBmp.Width <= 0 || rxBmp.Height <= 0) return null;

        SKColor sampledColor = _sampledInkColor;
        byte[]? stampPng = settings.StampEnabled ? GetStampPngBytes(out sampledColor) : null;
        if (stampPng is null)
        {
            // No stamp uploaded or disabled -> return clean un-stamped prescription image
            using var plainImg = SKImage.FromBitmap(rxBmp);
            using var plainEnc = plainImg.Encode(asPng ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, asPng ? 100 : 92);
            return plainEnc.ToArray();
        }

        using var stampBmp = SKBitmap.Decode(stampPng);
        if (stampBmp is null || stampBmp.Width <= 0 || stampBmp.Height <= 0)
            return prescriptionImageBytes;

        double widthPct = Math.Clamp(settings.StampWidthPercent, 6.0, 60.0);
        double xPct = Math.Clamp(settings.StampXPercent, 0.0, 100.0);
        double yPct = Math.Clamp(settings.StampYPercent, 0.0, 100.0);

        int targetW = Math.Max(48, (int)Math.Round(rxBmp.Width * (widthPct / 100.0)));
        int targetH = Math.Max(48, (int)Math.Round(targetW * ((double)stampBmp.Height / stampBmp.Width)));

        using var stampSurface = RenderStampWithDateSurface(stampBmp, targetW, targetH, settings, sampledColor, overrideDate);
        using var stampedTile = stampSurface.Snapshot();

        var outInfo = new SKImageInfo(rxBmp.Width, rxBmp.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var outSurface = SKSurface.Create(outInfo);
        var canvas = outSurface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(rxBmp, 0, 0);

        float centerX = (float)(rxBmp.Width * (xPct / 100.0));
        float centerY = (float)(rxBmp.Height * (yPct / 100.0));
        float left = Math.Clamp(centerX - targetW / 2f, 0f, Math.Max(0f, rxBmp.Width - targetW));
        float top = Math.Clamp(centerY - targetH / 2f, 0f, Math.Max(0f, rxBmp.Height - targetH));

        using var multiplyPaint = new SKPaint
        {
            BlendMode = SKBlendMode.Multiply,
            IsAntialias = true,
            FilterQuality = SKFilterQuality.High
        };
        canvas.DrawImage(stampedTile, left, top, multiplyPaint);

        using var finalImg = outSurface.Snapshot();
        using var encoded = finalImg.Encode(
            asPng ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg,
            asPng ? 100 : 92);
        return encoded.ToArray();
    }

    private byte[]? GetStampPngBytes(out SKColor sampledColor)
    {
        lock (_lock)
        {
            if (_cachedCleanedStampPng is not null && File.Exists(StampFilePath))
            {
                sampledColor = _sampledInkColor;
                return _cachedCleanedStampPng;
            }

            if (!File.Exists(StampFilePath))
            {
                sampledColor = _sampledInkColor;
                return null;
            }

            try
            {
                byte[] diskBytes = File.ReadAllBytes(StampFilePath);
                using var bmp = SKBitmap.Decode(diskBytes);
                if (bmp is not null)
                {
                    using var cleaned = CleanStampBackground(bmp, out SKColor col);
                    using var img = SKImage.FromBitmap(cleaned);
                    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                    _cachedCleanedStampPng = data.ToArray();
                    _sampledInkColor = col;
                    sampledColor = col;
                    return _cachedCleanedStampPng;
                }
            }
            catch { }

            sampledColor = _sampledInkColor;
            return null;
        }
    }

    private static SKSurface RenderStampWithDateSurface(
        SKBitmap stampBmp,
        int targetW,
        int targetH,
        AppSettings settings,
        SKColor sampledColor,
        string? overrideDate)
    {
        var info = new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul);
        var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);

        using (var imgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.DrawBitmap(stampBmp, new SKRect(0, 0, targetW, targetH), imgPaint);
        }

        string dateText = string.IsNullOrWhiteSpace(overrideDate)
            ? DateTime.Now.ToString("yyyy. MM. dd")
            : overrideDate.Trim();

        if (!string.IsNullOrEmpty(dateText))
        {
            SKColor inkColor = ResolveDateColor(settings.StampDateColorMode, sampledColor);
            double dateYPct = Math.Clamp(settings.StampDateYPercent, 10.0, 90.0);

            using var typeface = SKTypeface.FromFamilyName("Malgun Gothic", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                                 ?? SKTypeface.FromFamilyName("Arial", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                                 ?? SKTypeface.Default;

            float fontSize = Math.Max(11f, targetW * 0.115f);
            using var textPaint = new SKPaint
            {
                Color = inkColor,
                IsAntialias = true,
                Typeface = typeface,
                TextSize = fontSize,
                TextAlign = SKTextAlign.Center
            };

            // Fit nicely within 68% of stamp width so it never touches left/right borders
            float measuredW = textPaint.MeasureText(dateText);
            float maxW = targetW * 0.68f;
            if (measuredW > maxW && measuredW > 1f)
            {
                textPaint.TextSize = fontSize * (maxW / measuredW);
            }

            var metrics = textPaint.FontMetrics;
            float baselineY = (float)(targetH * (dateYPct / 100.0)) - (metrics.Ascent + metrics.Descent) / 2f;
            canvas.DrawText(dateText, targetW / 2f, baselineY, textPaint);
        }

        return surface;
    }

    private static SKColor ResolveDateColor(string? mode, SKColor sampled) =>
        (mode ?? "auto").Trim().ToLowerInvariant() switch
        {
            "blue" => new SKColor(52, 82, 182),
            "black" => new SKColor(32, 36, 44),
            "red" => new SKColor(196, 46, 52),
            _ => sampled
        };

    /// <summary>
    /// Cleans faint paper background around a scanned stamp JPG so Multiply blending leaves ZERO gray rectangle edge,
    /// while also sampling the dominant ink color for matching the dynamic date text.
    /// </summary>
    private static SKBitmap CleanStampBackground(SKBitmap source, out SKColor sampledInkColor)
    {
        var result = new SKBitmap(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        long sumR = 0, sumG = 0, sumB = 0, inkCount = 0;

        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                SKColor c = source.GetPixel(x, y);
                if (c.Alpha < 20)
                {
                    result.SetPixel(x, y, SKColors.White);
                    continue;
                }

                // Composite alpha over white if transparent PNG
                byte r = c.Alpha < 255 ? (byte)((c.Red * c.Alpha + 255 * (255 - c.Alpha)) / 255) : c.Red;
                byte g = c.Alpha < 255 ? (byte)((c.Green * c.Alpha + 255 * (255 - c.Alpha)) / 255) : c.Green;
                byte b = c.Alpha < 255 ? (byte)((c.Blue * c.Alpha + 255 * (255 - c.Alpha)) / 255) : c.Blue;

                int lum = (r * 299 + g * 587 + b * 114) / 1000;
                if (lum >= 238)
                {
                    result.SetPixel(x, y, SKColors.White);
                }
                else
                {
                    result.SetPixel(x, y, new SKColor(r, g, b, 255));
                    if (lum < 205)
                    {
                        sumR += r;
                        sumG += g;
                        sumB += b;
                        inkCount++;
                    }
                }
            }
        }

        if (inkCount > 20)
        {
            // Darken sampled ink slightly (0.82x) so crisp date font matches rubber stamp boldness cleanly
            byte avgR = (byte)Math.Clamp((sumR / inkCount) * 0.82, 20, 210);
            byte avgG = (byte)Math.Clamp((sumG / inkCount) * 0.82, 20, 210);
            byte avgB = (byte)Math.Clamp((sumB / inkCount) * 0.82, 20, 210);
            sampledInkColor = new SKColor(avgR, avgG, avgB);
        }
        else
        {
            sampledInkColor = new SKColor(58, 86, 178);
        }

        return result;
    }
}
