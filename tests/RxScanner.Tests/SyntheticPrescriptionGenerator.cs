// SYNTHETIC_TEST_DATA_ONLY — Contains strictly fictional placeholder data for automated testing.
using SkiaSharp;

namespace RxScanner.Tests;

public static class SyntheticPrescriptionGenerator
{
    /// <summary>
    /// Renders a synthetic Korean [별지 제10호서식] prescription image in memory using fictional values
    /// so public GitHub repositories never contain real patient photos or PII.
    /// </summary>
    public static byte[] CreateSyntheticPrescriptionPng()
    {
        const int w = 1654;
        const int h = 2339;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        using var typeface = SKTypeface.FromFamilyName("Malgun Gothic") ?? SKTypeface.Default;
        using var linePaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2, Style = SKPaintStyle.Stroke };
        using var titlePaint = new SKPaint { Color = SKColors.Black, Typeface = typeface, TextSize = 46, IsAntialias = true };
        using var textPaint = new SKPaint { Color = SKColors.Black, Typeface = typeface, TextSize = 28, IsAntialias = true };
        using var smallPaint = new SKPaint { Color = SKColors.Black, Typeface = typeface, TextSize = 22, IsAntialias = true };

        // Header
        canvas.DrawText("[별지 제10호서식]", 130, 175, smallPaint);
        canvas.DrawText("처      방      전", 620, 245, titlePaint);
        canvas.DrawRect(130, 280, 1394, 1650, linePaint);

        // Insurance row + Clinic code
        canvas.DrawText("V 의료보험   의료보호   산재보험   자동차보험   기타", 150, 355, smallPaint);
        canvas.DrawText("요양기관기호: 12345678", 1070, 355, textPaint);
        canvas.DrawLine(130, 380, 1524, 380, linePaint);

        // Issue number + Clinic name
        canvas.DrawText("교부번호  2026년 12월 07일 - 제 00123 호", 150, 430, textPaint);
        canvas.DrawText("명칭   가상테스트의원", 900, 430, textPaint);
        canvas.DrawLine(130, 455, 1524, 455, linePaint);

        // Patient Name & Synthetic RRN + Clinic Phone/Fax
        canvas.DrawText("성명", 220, 510, smallPaint);
        canvas.DrawText("홍길동", 420, 510, textPaint);
        canvas.DrawText("전화번호  02-000-0000", 900, 510, textPaint);

        canvas.DrawText("주민등록번호", 200, 575, smallPaint);
        canvas.DrawText("900101-1234567", 420, 575, textPaint);
        canvas.DrawText("팩스번호  02-000-0001", 900, 575, textPaint);
        canvas.DrawLine(130, 605, 1524, 605, linePaint);

        // Disease codes (spaced grid style) + Doctor + License
        canvas.DrawText("질병분류기호", 150, 665, smallPaint);
        canvas.DrawText("J  0  6  9", 310, 655, textPaint);
        canvas.DrawText("R  5  0  9", 310, 700, textPaint);
        canvas.DrawText("처방의료인의 성명", 580, 665, smallPaint);
        canvas.DrawText("이약사", 780, 665, textPaint);
        canvas.DrawText("면허종별  의사", 1070, 655, smallPaint);
        canvas.DrawText("면허번호  제 99999 호", 1070, 700, textPaint);
        canvas.DrawLine(130, 730, 1524, 730, linePaint);

        // Medication table header
        canvas.DrawText("처방 의약품의 명칭", 320, 795, textPaint);
        canvas.DrawText("1회 투약량", 770, 795, smallPaint);
        canvas.DrawText("1일 투여횟수", 890, 795, smallPaint);
        canvas.DrawText("총 투약일수", 1030, 795, smallPaint);
        canvas.DrawText("용 법", 1260, 795, textPaint);
        canvas.DrawLine(130, 825, 1524, 825, linePaint);

        // Synthetic medication rows (fictional 9-digit EDI codes)
        var rows = new (string Code, string Name, string Dose, string Freq, string Days, string Usage)[]
        {
            ("900000001", "가상해열정500mg/1정", "1", "3", "5", "식후30분"),
            ("900000002", "테스트소염캡슐/1캡슐", "1", "2", "5", "식후30분"),
            ("900000003", "샘플위장정/1정", "0.5", "2", "5", "식후30분")
        };

        int y = 890;
        foreach (var r in rows)
        {
            canvas.DrawText($"{r.Code} {r.Name}", 180, y, textPaint);
            canvas.DrawText(r.Dose, 815, y, textPaint);
            canvas.DrawText(r.Freq, 945, y, textPaint);
            canvas.DrawText(r.Days, 1075, y, textPaint);
            canvas.DrawText(r.Usage, 1210, y, smallPaint);
            y += 65;
        }

        canvas.DrawText("============= 이 하 여 백 =============", 180, y + 30, textPaint);

        // Footer usage period
        canvas.DrawLine(130, 1780, 1524, 1780, linePaint);
        canvas.DrawText("사용기간    교부일로부터 (   7   )일간", 150, 1845, textPaint);

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}
