using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using SkiaSharp;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace RxScanner.Services;

/// <summary>
/// 100% offline image and PDF preprocessor optimized for Windows.Media.Ocr on Korean prescriptions.
/// Handles both crisp scanned PDFs and handheld smartphone photos (auto paper-crop, shadow removal, sharpening).
/// </summary>
public sealed class ImagePreprocessor
{
    public const int TargetLongEdge = 2200;
    public const int MaxOcrDimension = 2560; // Safe margin below Windows.Media.Ocr.MaxImageDimension (2600)

    /// <summary>
    /// Converts PDF (page 1) or TIFF/BMP/JPG/PNG/WEBP bytes into clean full-color PNG/JPEG bytes for stamp preview &amp; printing.
    /// </summary>
    public async Task<byte[]> RenderColorPreviewBytesAsync(byte[] inputBytes, CancellationToken ct = default)
    {
        if (IsPdf(inputBytes))
        {
            return await RenderPdfFirstPageToPngAsync(inputBytes, ct);
        }

        using var bmp = DecodeBytesToBitmap(inputBytes);
        using var img = SKImage.FromBitmap(bmp);
        using var enc = img.Encode(SKEncodedImageFormat.Jpeg, 94);
        return enc.ToArray();
    }

    /// <summary>
    /// Accepts JPEG/PNG/BMP/WEBP or PDF bytes and produces a cropped, evenly-lit, sharpened PNG
    /// sized cleanly for Windows.Media.Ocr.
    /// </summary>
    public async Task<byte[]> PrepareForOcrAsync(byte[] inputBytes, CancellationToken ct = default)
    {
        bool isPdf = IsPdf(inputBytes);
        byte[] imageBytes = isPdf
            ? await RenderPdfFirstPageToPngAsync(inputBytes, ct)
            : inputBytes;

        using var original = DecodeBytesToBitmap(imageBytes);
        using var cropped = isPdf ? original.Copy() : AutoCropPaperRegion(original);
        using var resized = ResizeForOcr(cropped);
        using var enhanced = isPdf
            ? EnhanceScannedContrast(resized)
            : EnhanceCameraPhoto(resized);

        using var image = SKImage.FromBitmap(enhanced);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    /// <summary>
    /// Prepares both the standard OCR image and — if the prescription uses a blue/cyan pre-printed form
    /// (e.g. 이지스/E-Health EMR) — a second "black-ink-only" PNG with blue grid lines & blue shading erased to pure white.
    /// Zero overhead on black-and-white prescriptions.
    /// </summary>
    public async Task<(byte[] StandardPng, byte[]? BlackInkOnlyPng)> PrepareForOcrDualAsync(
        byte[] inputBytes,
        CancellationToken ct = default,
        bool isCleanScan = false)
    {
        bool isPdf = IsPdf(inputBytes);
        bool treatAsFlatScan = isPdf || isCleanScan;
        byte[] imageBytes = isPdf
            ? await RenderPdfFirstPageToPngAsync(inputBytes, ct)
            : inputBytes;

        using var original = DecodeBytesToBitmap(imageBytes);
        using var cropped = treatAsFlatScan ? original.Copy() : AutoCropPaperRegion(original);
        using var resized = ResizeForOcr(cropped);

        byte[] standardPng;
        // Flatbed/ADF physical scans (and PDFs) must NEVER run through smartphone Gaussian blur —
        // keeping razor-sharp crisp strokes prevents subtle Korean vowel confusions (e.g. 환 vs 한)!
        using (var enhanced = treatAsFlatScan ? EnhanceScannedContrast(resized) : EnhanceCameraPhoto(resized))
        using (var img = SKImage.FromBitmap(enhanced))
        using (var enc = img.Encode(SKEncodedImageFormat.Png, 100))
        {
            standardPng = enc.ToArray();
        }

        byte[]? blackInkPng = null;
        if (HasBluePreprintedForm(resized))
        {
            using var blackOnly = ExtractBlackInkRemoveBlueForm(resized);
            using var imgB = SKImage.FromBitmap(blackOnly);
            using (var encB = imgB.Encode(SKEncodedImageFormat.Png, 100))
            {
                blackInkPng = encB.ToArray();
            }
        }

        return (standardPng, blackInkPng);
    }

    private static bool HasBluePreprintedForm(SKBitmap bmp)
    {
        var px = bmp.GetPixelSpan();
        int total = bmp.Width * bmp.Height;
        int blueHits = 0;
        // Sample every 8th pixel for speed (<2ms).
        // Require genuine cyan/blue excess over BOTH red and green so cool-white LED shadows on white paper don't false-trigger.
        for (int i = 0; i < total; i += 8)
        {
            int p = i * 4;
            byte b = px[p], g = px[p + 1], r = px[p + 2];
            if (b >= 115 && (b - r) >= 34 && (b - g) >= 10 && r < 205)
                blueHits++;
        }
        double ratio = blueHits / (total / 8.0);
        return ratio >= 0.012;
    }

    /// <summary>
    /// Removes blue/cyan pre-printed form lines and shaded headers (turning them pure white)
    /// while preserving pure black hospital-printed ink cleanly!
    /// </summary>
    private static SKBitmap ExtractBlackInkRemoveBlueForm(SKBitmap source)
    {
        int w = source.Width;
        int h = source.Height;
        int pixelCount = w * h;
        var srcPx = source.GetPixelSpan();
        var dstBytes = new byte[pixelCount * 4];

        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            byte b = srcPx[p], g = srcPx[p + 1], r = srcPx[p + 2];
            int blueExcess = b - r;
            int maxC = Math.Max(r, Math.Max(g, b));

            byte outVal;
            if (blueExcess >= 18 && b >= 95)
            {
                // Blue/cyan pre-printed line, shading, or blue form label -> erase to white!
                outVal = 255;
            }
            else if (maxC >= 185)
            {
                outVal = 255;
            }
            else
            {
                // Black/neutral ink -> crisp dark grayscale boosted for OCR
                int lum = (r * 77 + g * 150 + b * 29) >> 8;
                double norm = Math.Clamp(lum / 185.0, 0.0, 1.0);
                outVal = (byte)Math.Clamp((int)Math.Round(Math.Pow(norm, 1.3) * 255.0), 0, 255);
            }

            dstBytes[p] = outVal;
            dstBytes[p + 1] = outVal;
            dstBytes[p + 2] = outVal;
            dstBytes[p + 3] = 255;
        }

        var output = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        Marshal.Copy(dstBytes, 0, output.GetPixels(), dstBytes.Length);
        return output;
    }

    /// <summary>
    /// Rotates a preprocessed PNG by the given degrees (counter-clockwise negative / clockwise positive)
    /// to deskew tilted handheld smartphone photos based on Windows.Media.Ocr's detected TextAngle.
    /// </summary>
    public byte[] DeskewPng(byte[] pngBytes, double textAngleDegrees)
    {
        if (Math.Abs(textAngleDegrees) < 0.8) return pngBytes;

        using var src = SKBitmap.Decode(pngBytes);
        if (src is null) return pngBytes;

        using var rotated = new SKBitmap(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(rotated))
        {
            canvas.Clear(SKColors.White);
            canvas.Translate(src.Width / 2f, src.Height / 2f);
            canvas.RotateDegrees((float)(-textAngleDegrees));
            canvas.Translate(-src.Width / 2f, -src.Height / 2f);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            canvas.DrawBitmap(src, 0, 0, paint);
        }

        using var img = SKImage.FromBitmap(rotated);
        using var enc = img.Encode(SKEncodedImageFormat.Png, 100);
        return enc.ToArray();
    }

    /// <summary>
    /// Prepares a clean, strongly denoised grayscale PNG (downsamples noisy 4K phone frames to wipe out
    /// high-frequency ISO grain & ISP sharpening halos, then smoothly upscales to OCR resolution).
    /// Used as a fallback pass whenever a smartphone photo has missing fields or codes.
    /// </summary>
    public async Task<byte[]> PrepareGentleGrayscaleAsync(
        byte[] inputBytes,
        CancellationToken ct = default,
        int denoiseLongEdge = 920)
    {
        bool isPdf = IsPdf(inputBytes);
        byte[] imageBytes = isPdf ? await RenderPdfFirstPageToPngAsync(inputBytes, ct) : inputBytes;

        using var original = DecodeBytesToBitmap(imageBytes);
        using var cropped = isPdf ? original.Copy() : AutoCropPaperRegion(original);
        using var denoised = (!isPdf && Math.Max(cropped.Width, cropped.Height) > denoiseLongEdge)
            ? ResampleToLongEdge(cropped, denoiseLongEdge)
            : cropped.Copy();
        using var resized = ResizeForOcr(denoised);
        using var enhanced = EnhanceScannedContrast(resized);

        using var img = SKImage.FromBitmap(enhanced);
        using var enc = img.Encode(SKEncodedImageFormat.Png, 100);
        return enc.ToArray();
    }

    private static SKBitmap ResampleToLongEdge(SKBitmap source, int targetLongEdge)
    {
        int longEdge = Math.Max(source.Width, source.Height);
        double scale = targetLongEdge / (double)longEdge;
        int newW = Math.Max(1, (int)Math.Round(source.Width * scale));
        int newH = Math.Max(1, (int)Math.Round(source.Height * scale));

        var dst = new SKBitmap(newW, newH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(dst);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
        canvas.DrawBitmap(source, new SKRect(0, 0, newW, newH), paint);
        return dst;
    }

    public static bool IsPdf(byte[] data) =>
        data.Length >= 5 &&
        data[0] == (byte)'%' &&
        data[1] == (byte)'P' &&
        data[2] == (byte)'D' &&
        data[3] == (byte)'F' &&
        data[4] == (byte)'-';

    public static string DescribeSourceDimensions(byte[] data)
    {
        if (IsPdf(data)) return "PDF";
        try
        {
            using var ms = new SKMemoryStream(data);
            using var codec = SKCodec.Create(ms);
            if (codec is not null)
            {
                bool rotated = codec.EncodedOrigin is SKEncodedOrigin.RightTop or SKEncodedOrigin.LeftBottom;
                int w = rotated ? codec.Info.Height : codec.Info.Width;
                int h = rotated ? codec.Info.Width : codec.Info.Height;
                return $"{w}x{h}";
            }

            // Fallback for TIFF / WIC-only scanner formats
            using var mem = new MemoryStream(data, writable: false);
            var wic = System.Windows.Media.Imaging.BitmapDecoder.Create(
                mem,
                System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile,
                System.Windows.Media.Imaging.BitmapCacheOption.OnDemand);
            if (wic.Frames.Count > 0)
                return $"{wic.Frames[0].PixelWidth}x{wic.Frames[0].PixelHeight}";
        }
        catch { }
        return string.Empty;
    }

    /// <summary>
    /// Decodes JPG/PNG/BMP/WEBP via SkiaSharp (with EXIF orientation), and transparently falls back
    /// to Windows Imaging Component (WIC) for scanner-native formats such as TIFF (.tif/.tiff).
    /// </summary>
    private static SKBitmap DecodeBytesToBitmap(byte[] imageBytes)
    {
        using (var inputStream = new SKMemoryStream(imageBytes))
        using (var codec = SKCodec.Create(inputStream))
        {
            if (codec is not null)
                return DecodeWithExifOrientation(codec);
        }

        // WIC fallback for TIFF and other Windows-native scanner output formats
        using var mem = new MemoryStream(imageBytes, writable: false);
        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
            mem,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0)
            throw new InvalidDataException("지원되지 않거나 손상된 이미지 파일입니다.");

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(decoder.Frames[0]));
        using var pngMs = new MemoryStream();
        encoder.Save(pngMs);

        using var skStream = new SKMemoryStream(pngMs.ToArray());
        using var skCodec = SKCodec.Create(skStream)
            ?? throw new InvalidDataException("스캐너 이미지를 변환할 수 없습니다.");
        return DecodeWithExifOrientation(skCodec);
    }

    private static async Task<byte[]> RenderPdfFirstPageToPngAsync(byte[] pdfBytes, CancellationToken ct)
    {
        using var ras = new InMemoryRandomAccessStream();
        await ras.WriteAsync(pdfBytes.AsBuffer()).AsTask(ct);
        ras.Seek(0);

        var pdfDoc = await PdfDocument.LoadFromStreamAsync(ras).AsTask(ct);
        if (pdfDoc.PageCount == 0)
            throw new InvalidDataException("PDF 파일에 페이지가 없습니다.");

        using var page = pdfDoc.GetPage(0);
        var size = page.Size;
        double scale = TargetLongEdge / Math.Max(size.Width, size.Height);
        uint destW = (uint)Math.Clamp(Math.Round(size.Width * scale), 800, MaxOcrDimension);
        uint destH = (uint)Math.Clamp(Math.Round(size.Height * scale), 800, MaxOcrDimension);

        using var outStream = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destW,
            DestinationHeight = destH,
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
        };
        await page.RenderToStreamAsync(outStream, options).AsTask(ct);

        outStream.Seek(0);
        var result = new byte[outStream.Size];
        await outStream.ReadAsync(result.AsBuffer(), (uint)result.Length, InputStreamOptions.None).AsTask(ct);
        return result;
    }

    private static SKBitmap DecodeWithExifOrientation(SKCodec codec)
    {
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            bitmap.Dispose();
            throw new InvalidDataException($"이미지 디코딩 실패: {result}");
        }

        return codec.EncodedOrigin switch
        {
            SKEncodedOrigin.RightTop => RotateBitmap(bitmap, 90),
            SKEncodedOrigin.BottomRight => RotateBitmap(bitmap, 180),
            SKEncodedOrigin.LeftBottom => RotateBitmap(bitmap, 270),
            _ => bitmap
        };
    }

    private static SKBitmap RotateBitmap(SKBitmap source, float degrees)
    {
        bool swap = degrees is 90 or 270;
        int w = swap ? source.Height : source.Width;
        int h = swap ? source.Width : source.Height;

        var rotated = new SKBitmap(w, h, source.ColorType, source.AlphaType);
        using var canvas = new SKCanvas(rotated);
        canvas.Clear(SKColors.White);
        canvas.Translate(w / 2f, h / 2f);
        canvas.RotateDegrees(degrees);
        canvas.Translate(-source.Width / 2f, -source.Height / 2f);
        canvas.DrawBitmap(source, 0, 0);
        source.Dispose();
        return rotated;
    }

    /// <summary>
    /// Detects the bright white A4 prescription sheet inside a wider smartphone camera frame
    /// (trimming dark desk/keyboard/monitor margins) so the prescription itself gets upscaled to full OCR resolution.
    /// </summary>
    private static SKBitmap AutoCropPaperRegion(SKBitmap source)
    {
        int w = source.Width;
        int h = source.Height;
        if (w < 300 || h < 300) return source.Copy();

        // Downscale for fast paper-mask detection
        int dw = 180;
        int dh = Math.Max(180, (int)Math.Round(h * (dw / (double)w)));
        using var small = new SKBitmap(dw, dh, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(small))
        {
            c.DrawBitmap(source, new SKRect(0, 0, dw, dh));
        }

        var px = small.GetPixelSpan();
        var lum = new byte[dw * dh];
        var sat = new byte[dw * dh];
        var hist = new int[256];

        for (int i = 0, p = 0; i < dw * dh; i++, p += 4)
        {
            byte b = px[p], g = px[p + 1], r = px[p + 2];
            byte y = (byte)((r * 77 + g * 150 + b * 29) >> 8);
            byte maxC = Math.Max(r, Math.Max(g, b));
            byte minC = Math.Min(r, Math.Min(g, b));
            lum[i] = y;
            sat[i] = (byte)(maxC - minC);
            hist[y]++;
        }

        // Estimate paper brightness from the 75th percentile (white paper is bright & low-saturation)
        int target75 = (int)(dw * dh * 0.75);
        int acc = 0, p75 = 200;
        for (int v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (acc >= target75) { p75 = v; break; }
        }

        int paperThresh = Math.Clamp(p75 - 38, 105, 215);

        // Compute row and column white-paper coverage
        var rowPaper = new double[dh];
        var colPaper = new double[dw];
        int totalPaper = 0;

        for (int y = 0; y < dh; y++)
        {
            int rowCnt = 0;
            for (int x = 0; x < dw; x++)
            {
                int idx = y * dw + x;
                // Paper pixel: relatively bright and neutral color (low chroma)
                if (lum[idx] >= paperThresh && sat[idx] <= 55)
                {
                    rowCnt++;
                    colPaper[x]++;
                    totalPaper++;
                }
            }
            rowPaper[y] = rowCnt / (double)dw;
        }
        for (int x = 0; x < dw; x++) colPaper[x] /= dh;

        // If the image is already >88% white paper (e.g. a flatbed scan or tightly framed photo), don't crop
        double overallRatio = totalPaper / (double)(dw * dh);
        if (overallRatio > 0.88 || overallRatio < 0.12)
            return source.Copy();

        // Find the largest contiguous vertical band of paper rows (coverage >= 35% of image width)
        var (yStart, yEnd) = FindLongestContiguousSpan(rowPaper, 0.35);
        if (yEnd - yStart < dh * 0.25)
            return source.Copy();

        // Now measure horizontal coverage strictly inside [yStart..yEnd] to get tight left/right edges!
        var bandColPaper = new double[dw];
        int bandH = Math.Max(1, yEnd - yStart + 1);
        for (int x = 0; x < dw; x++)
        {
            int cnt = 0;
            for (int y = yStart; y <= yEnd; y++)
            {
                int idx = y * dw + x;
                if (lum[idx] >= paperThresh && sat[idx] <= 55) cnt++;
            }
            bandColPaper[x] = cnt / (double)bandH;
        }

        var (xStart, xEnd) = FindLongestContiguousSpan(bandColPaper, 0.45);
        if (xEnd - xStart < dw * 0.25)
            return source.Copy();

        // Map back to original pixels with a tiny 1.5% safety padding
        double sx = w / (double)dw;
        double sy = h / (double)dh;
        int padX = (int)Math.Round(w * 0.015);
        int padY = (int)Math.Round(h * 0.015);

        int rx0 = Math.Clamp((int)Math.Floor(xStart * sx) - padX, 0, w - 1);
        int ry0 = Math.Clamp((int)Math.Floor(yStart * sy) - padY, 0, h - 1);
        int rx1 = Math.Clamp((int)Math.Ceiling((xEnd + 1) * sx) + padX, rx0 + 1, w);
        int ry1 = Math.Clamp((int)Math.Ceiling((yEnd + 1) * sy) + padY, ry0 + 1, h);

        int cw = rx1 - rx0;
        int ch = ry1 - ry0;

        // Only apply crop if it meaningfully trims at least 8% of area
        if ((cw * (double)ch) / (w * (double)h) > 0.92)
            return source.Copy();

        var cropped = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(cropped))
        {
            c.DrawBitmap(source, new SKRect(rx0, ry0, rx1, ry1), new SKRect(0, 0, cw, ch));
        }
        return cropped;
    }

    private static (int Start, int End) FindLongestContiguousSpan(double[] ratios, double threshold)
    {
        int bestStart = 0, bestEnd = -1;
        int curStart = -1;
        for (int i = 0; i < ratios.Length; i++)
        {
            if (ratios[i] >= threshold)
            {
                if (curStart == -1) curStart = i;
                if (i - curStart > bestEnd - bestStart)
                {
                    bestStart = curStart;
                    bestEnd = i;
                }
            }
            else
            {
                curStart = -1;
            }
        }
        return (bestStart, bestEnd);
    }

    private static SKBitmap ResizeForOcr(SKBitmap source)
    {
        int longEdge = Math.Max(source.Width, source.Height);
        if (longEdge >= 2000 && longEdge <= MaxOcrDimension)
            return source.Copy();

        double target = longEdge > MaxOcrDimension ? MaxOcrDimension : TargetLongEdge;
        double scale = target / longEdge;
        int newW = Math.Clamp((int)Math.Round(source.Width * scale), 1, MaxOcrDimension);
        int newH = Math.Clamp((int)Math.Round(source.Height * scale), 1, MaxOcrDimension);

        var resized = new SKBitmap(newW, newH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(resized);
        using var paint = new SKPaint
        {
            FilterQuality = SKFilterQuality.High,
            IsAntialias = true
        };
        canvas.DrawBitmap(source, new SKRect(0, 0, newW, newH), paint);
        return resized;
    }

    /// <summary>
    /// Fast global contrast normalization for clean scanned PDFs.
    /// </summary>
    private static SKBitmap EnhanceScannedContrast(SKBitmap source)
    {
        int width = source.Width;
        int height = source.Height;
        int pixelCount = width * height;

        var output = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var srcPixels = source.GetPixelSpan();
        var dstBytes = new byte[pixelCount * 4];

        var hist = new int[256];
        var lum = new byte[pixelCount];
        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            byte y = (byte)((srcPixels[p + 2] * 77 + srcPixels[p + 1] * 150 + srcPixels[p] * 29) >> 8);
            lum[i] = y;
            hist[y]++;
        }

        int blackPoint = PercentileFromHist(hist, pixelCount, 0.015);
        int whitePoint = PercentileFromHist(hist, pixelCount, 0.82);
        if (whitePoint - blackPoint < 40) { blackPoint = 0; whitePoint = 255; }

        var lut = new byte[256];
        double range = whitePoint - blackPoint;
        for (int v = 0; v < 256; v++)
        {
            double norm = Math.Clamp((v - blackPoint) / range, 0.0, 1.0);
            double adjusted = norm > 0.82 ? 1.0 : Math.Pow(norm, 1.08);
            lut[v] = (byte)Math.Clamp((int)Math.Round(adjusted * 255.0), 0, 255);
        }

        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            byte v = lut[lum[i]];
            dstBytes[p] = v;
            dstBytes[p + 1] = v;
            dstBytes[p + 2] = v;
            dstBytes[p + 3] = 255;
        }

        Marshal.Copy(dstBytes, 0, output.GetPixels(), dstBytes.Length);
        return output;
    }

    /// <summary>
    /// Smartphone photo enhancer:
    /// 1) Gently denoises high-res 4K phone frames (removes ISO sensor grain & mobile ISP oversharpening halos
    ///    that otherwise cause Windows.Media.Ocr to misread clean digits as Hanja/symbols).
    /// 2) Flattens uneven pharmacy lighting/shadows via wide local illumination division.
    /// 3) Stretches contrast cleanly WITHOUT unsharp-mask ringing.
    /// </summary>
    private static SKBitmap EnhanceCameraPhoto(SKBitmap source)
    {
        int w = source.Width;
        int h = source.Height;
        int pixelCount = w * h;

        // 0. Smooth out 1px camera ISO grain & ISP sharpening halos via subtle Gaussian pre-denoise (sigma=0.85)
        using var smoothed = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var sc = new SKCanvas(smoothed))
        using (var denoisePaint = new SKPaint
        {
            FilterQuality = SKFilterQuality.High,
            ImageFilter = SKImageFilter.CreateBlur(0.85f, 0.85f)
        })
        {
            sc.DrawBitmap(source, 0, 0, denoisePaint);
        }

        // 1. Estimate smooth local illumination field using a wide Gaussian blur (~1/16 res, sigma=6)
        // Wide sigma prevents dark headers/stamps from creating bright halos around nearby digits.
        int bgW = Math.Max(32, w / 16);
        int bgH = Math.Max(32, h / 16);
        using var bgSmall = new SKBitmap(bgW, bgH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(bgSmall))
        using (var blurPaint = new SKPaint
        {
            FilterQuality = SKFilterQuality.Medium,
            ImageFilter = SKImageFilter.CreateBlur(6.0f, 6.0f)
        })
        {
            c.DrawBitmap(smoothed, new SKRect(0, 0, bgW, bgH), blurPaint);
        }

        using var bgFull = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(bgFull))
        using (var p = new SKPaint { FilterQuality = SKFilterQuality.High })
        {
            c.DrawBitmap(bgSmall, new SKRect(0, 0, w, h), p);
        }

        var srcSpan = smoothed.GetPixelSpan();
        var bgSpan = bgFull.GetPixelSpan();
        var normGray = new byte[pixelCount];
        var hist = new int[256];

        // 2. Divide pixel luminance by local paper illumination to flatten shadows & desk glare
        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            int y = (srcSpan[p + 2] * 77 + srcSpan[p + 1] * 150 + srcSpan[p] * 29) >> 8;
            int bg = (bgSpan[p + 2] * 77 + bgSpan[p + 1] * 150 + bgSpan[p] * 29) >> 8;
            int denom = Math.Max(bg, 50);
            int flat = Math.Clamp((y * 248) / denom, 0, 255);
            normGray[i] = (byte)flat;
            hist[flat]++;
        }

        // 3. Gentle contrast stretch preserving smooth anti-aliased strokes & pale blue form labels
        int blackPt = PercentileFromHist(hist, pixelCount, 0.012);
        int whitePt = PercentileFromHist(hist, pixelCount, 0.85);
        if (whitePt - blackPt < 35) { blackPt = 0; whitePt = 255; }

        var lut = new byte[256];
        double range = whitePt - blackPt;
        for (int v = 0; v < 256; v++)
        {
            double n = Math.Clamp((v - blackPt) / range, 0.0, 1.0);
            double adj = n > 0.90 ? 1.0 : Math.Pow(n, 1.08);
            lut[v] = (byte)Math.Clamp((int)Math.Round(adj * 255.0), 0, 255);
        }

        var dstBytes = new byte[pixelCount * 4];
        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            byte val = lut[normGray[i]];
            dstBytes[p] = val;
            dstBytes[p + 1] = val;
            dstBytes[p + 2] = val;
            dstBytes[p + 3] = 255;
        }

        var output = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        Marshal.Copy(dstBytes, 0, output.GetPixels(), dstBytes.Length);
        return output;
    }

    private static int PercentileFromHist(int[] hist, int total, double pct)
    {
        int target = (int)(total * pct);
        int cumulative = 0;
        for (int v = 0; v < 256; v++)
        {
            cumulative += hist[v];
            if (cumulative >= target) return v;
        }
        return 255;
    }

    /// <summary>
    /// Crops a small table cell (e.g., an isolated single digit like "1" in Dose/Freq/Days),
    /// erases any border lines, upscales, and pads with white margin so Windows.Media.Ocr reads it cleanly.
    /// Returns null if the cell contains no ink (blank cell).
    /// </summary>
    public byte[]? CropCellForOcr(byte[] preparedPng, int x, int y, int width, int height, int scale = 2)
    {
        using var src = SKBitmap.Decode(preparedPng);
        if (src is null) return null;

        int x0 = Math.Clamp(x, 0, src.Width - 1);
        int y0 = Math.Clamp(y, 0, src.Height - 1);
        int x1 = Math.Clamp(x + width, x0 + 1, src.Width);
        int y1 = Math.Clamp(y + height, y0 + 1, src.Height);
        int cw = x1 - x0;
        int ch = y1 - y0;

        using var clean = ExtractCleanRegion(src, x0, y0, cw, ch, eraseGridLines: true, verticalLineThreshold: 0.92, out int inkPixels);
        if (inkPixels < 6) return null; // Blank cell

        // Tight-crop to ink bounding box so the synthetic "88" anchors sit naturally next to the digit
        var cleanSpan = clean.GetPixelSpan();
        int minIx = cw, maxIx = 0, minIy = ch, maxIy = 0;
        for (int cy = 0; cy < ch; cy++)
        {
            for (int cx = 0; cx < cw; cx++)
            {
                if (cleanSpan[(cy * cw + cx) * 4] < 185)
                {
                    if (cx < minIx) minIx = cx;
                    if (cx > maxIx) maxIx = cx;
                    if (cy < minIy) minIy = cy;
                    if (cy > maxIy) maxIy = cy;
                }
            }
        }
        if (minIx > maxIx || minIy > maxIy) return null;

        int inkW = maxIx - minIx + 1;
        int inkH = maxIy - minIy + 1;

        int pad = 28;
        int gap = 14;
        float fontSize = Math.Clamp(inkH * scale * 1.15f, 26f, 52f);
        int anchorW = (int)Math.Ceiling(fontSize * 1.35f);
        int outW = pad * 2 + anchorW * 2 + gap * 2 + inkW * scale;
        int outH = pad * 2 + Math.Max(inkH * scale, (int)Math.Ceiling(fontSize * 1.25f));

        using var canvasBmp = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(canvasBmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };
            int glyphX = pad + anchorW + gap;
            int glyphY = (outH - inkH * scale) / 2;
            canvas.DrawBitmap(
                clean,
                new SKRect(minIx, minIy, maxIx + 1, maxIy + 1),
                new SKRect(glyphX, glyphY, glyphX + inkW * scale, glyphY + inkH * scale),
                paint);

            using var typeface = SKTypeface.FromFamilyName("Arial") ?? SKTypeface.Default;
            using var textPaint = new SKPaint
            {
                Color = SKColors.Black,
                Typeface = typeface,
                TextSize = fontSize,
                IsAntialias = true
            };
            float baselineY = glyphY + inkH * scale;
            canvas.DrawText("88", pad, baselineY, textPaint);
            canvas.DrawText("88", glyphX + inkW * scale + gap, baselineY, textPaint);
        }

        using var img = SKImage.FromBitmap(canvasBmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    /// <summary>
    /// Crops a multi-character horizontal strip (such as a 9-digit HIRA EDI insurance code),
    /// erases any border lines, upscales cleanly, and pads with white margin WITHOUT synthetic "88" anchors
    /// so parentheses or neighboring drug-name characters never collide with anchor digits.
    /// </summary>
    public byte[]? CropStripForOcr(byte[] preparedPng, int x, int y, int width, int height, int scale = 3)
    {
        using var src = SKBitmap.Decode(preparedPng);
        if (src is null) return null;

        int x0 = Math.Clamp(x, 0, src.Width - 1);
        int y0 = Math.Clamp(y, 0, src.Height - 1);
        int x1 = Math.Clamp(x + width, x0 + 1, src.Width);
        int y1 = Math.Clamp(y + height, y0 + 1, src.Height);
        int cw = x1 - x0;
        int ch = y1 - y0;

        using var clean = ExtractCleanRegion(src, x0, y0, cw, ch, eraseGridLines: true, verticalLineThreshold: 0.90, out int inkPixels);
        if (inkPixels < 15) return null;

        int pad = 32;
        int outW = Math.Clamp(cw * scale + pad * 2, 100, MaxOcrDimension);
        int outH = Math.Clamp(ch * scale + pad * 2, 60, MaxOcrDimension);

        using var canvasBmp = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(canvasBmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            canvas.DrawBitmap(clean, new SKRect(0, 0, cw, ch), new SKRect(pad, pad, outW - pad, outH - pad), paint);
        }

        using var img = SKImage.FromBitmap(canvasBmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    /// <summary>
    /// Extracts a row of spaced single-character grid boxes (like Korean 질병분류기호: [S][2][2][4][6]),
    /// erases grid borders, and compacts the individual character ink blobs side-by-side so OCR reads "S2246".
    /// </summary>
    public byte[]? CompactGridRowForOcr(byte[] preparedPng, int x, int y, int width, int height, int scale = 2)
    {
        using var src = SKBitmap.Decode(preparedPng);
        if (src is null) return null;

        int x0 = Math.Clamp(x, 0, src.Width - 1);
        int y0 = Math.Clamp(y, 0, src.Height - 1);
        int x1 = Math.Clamp(x + width, x0 + 1, src.Width);
        int y1 = Math.Clamp(y + height, y0 + 1, src.Height);
        int cw = x1 - x0;
        int ch = y1 - y0;

        using var clean = ExtractCleanRegion(src, x0, y0, cw, ch, eraseGridLines: true, verticalLineThreshold: 0.68, out int inkPixels);
        if (inkPixels < 15) return null;

        var pixels = clean.GetPixelSpan();
        var colHasInk = new bool[cw];
        for (int cx = 0; cx < cw; cx++)
        {
            int colDark = 0;
            for (int cy = 0; cy < ch; cy++)
            {
                byte lum = pixels[(cy * cw + cx) * 4];
                if (lum < 180) colDark++;
            }
            colHasInk[cx] = colDark >= 2;
        }

        var segments = new List<(int Start, int End)>();
        int idx = 0;
        while (idx < cw)
        {
            while (idx < cw && !colHasInk[idx]) idx++;
            if (idx >= cw) break;
            int start = idx;
            while (idx < cw && colHasInk[idx]) idx++;
            int end = idx;
            if (segments.Count > 0 && start - segments[^1].End <= 2)
                segments[^1] = (segments[^1].Start, end);
            else if (end - start >= 2)
                segments.Add((start, end));
        }

        if (segments.Count == 0) return null;

        int gap = 4 * scale;
        int pad = 32;
        int totalW = pad * 2 + segments.Sum(s => (s.End - s.Start) * scale) + Math.Max(0, segments.Count - 1) * gap;
        int totalH = pad * 2 + ch * scale;

        using var outBmp = new SKBitmap(totalW, totalH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(outBmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };
            int curX = pad;
            foreach (var seg in segments)
            {
                int sw = seg.End - seg.Start;
                var srcRect = new SKRect(seg.Start, 0, seg.End, ch);
                var dstRect = new SKRect(curX, pad, curX + sw * scale, pad + ch * scale);
                canvas.DrawBitmap(clean, srcRect, dstRect, paint);
                curX += sw * scale + gap;
            }
        }

        using var img = SKImage.FromBitmap(outBmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static SKBitmap ExtractCleanRegion(
        SKBitmap src,
        int x0,
        int y0,
        int cw,
        int ch,
        bool eraseGridLines,
        double verticalLineThreshold,
        out int inkPixels)
    {
        var srcPixels = src.GetPixelSpan();
        var dstBytes = new byte[cw * ch * 4];
        var darkMask = new bool[cw * ch];

        for (int cy = 0; cy < ch; cy++)
        {
            int srcRow = (y0 + cy) * src.Width;
            for (int cx = 0; cx < cw; cx++)
            {
                int sp = (srcRow + (x0 + cx)) * 4;
                byte lum = srcPixels[sp];
                int dp = (cy * cw + cx) * 4;
                dstBytes[dp] = lum;
                dstBytes[dp + 1] = lum;
                dstBytes[dp + 2] = lum;
                dstBytes[dp + 3] = 255;
                darkMask[cy * cw + cx] = lum < 185;
            }
        }

        if (eraseGridLines)
        {
            for (int cy = 0; cy < ch; cy++)
            {
                int rowDark = 0;
                for (int cx = 0; cx < cw; cx++)
                    if (darkMask[cy * cw + cx]) rowDark++;
                if (rowDark > cw * 0.65)
                {
                    for (int cx = 0; cx < cw; cx++)
                    {
                        int dp = (cy * cw + cx) * 4;
                        dstBytes[dp] = dstBytes[dp + 1] = dstBytes[dp + 2] = 255;
                        darkMask[cy * cw + cx] = false;
                    }
                }
            }

            for (int cx = 0; cx < cw; cx++)
            {
                int colDark = 0;
                for (int cy = 0; cy < ch; cy++)
                    if (darkMask[cy * cw + cx]) colDark++;
                bool isEdge = cx < 3 || cx >= cw - 3;
                if (colDark >= ch * verticalLineThreshold || (isEdge && colDark >= ch * 0.65))
                {
                    for (int cy = 0; cy < ch; cy++)
                    {
                        int dp = (cy * cw + cx) * 4;
                        dstBytes[dp] = dstBytes[dp + 1] = dstBytes[dp + 2] = 255;
                        darkMask[cy * cw + cx] = false;
                    }
                }
            }
        }

        inkPixels = darkMask.Count(b => b);
        var clean = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
        Marshal.Copy(dstBytes, 0, clean.GetPixels(), dstBytes.Length);
        return clean;
    }
}
