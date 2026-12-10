using System.Text;
using RxScanner.Models;
using SkiaSharp;

namespace RxScanner.Services;

/// <summary>
/// 윈도 글자 읽기로 찾은 환자 성명·의료기관 이름·처방의사 이름 자리만 잘라 kordoc(한글에 강함)으로 다시 읽는다.
/// 이름 전체를 바꾸지 않고, 같은 글자 수에서 한두 글자(ㅁ/ㅇ 등)만 다른 경우에만 kordoc 쪽을 쓴다.
/// 잘라낸 그림은 메모리에서만 오가고 파일로 남지 않는다.
/// </summary>
public static class NameRefiner
{
    /// <summary>세 곳 합쳐 이 시간 안에 못 끝내면 윈도 결과 그대로 둔다.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    /// <returns>기록용 짧은 글 (예: " 1곳 고침"). 환자 정보는 넣지 않는다.</returns>
    public static async Task<string> RefineAsync(
        PrescriptionData rx,
        OcrLayoutResult winLayout,
        byte[] pagePng,
        KordocOcrService kordoc,
        CancellationToken ct)
    {
        if (!kordoc.IsAvailable) return "(kordoc 없음)";

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);

        using var page = SKBitmap.Decode(pagePng);
        if (page is null) return "(그림 못 읽음)";

        int fixedCount = 0;
        var fixedFields = new List<string>();
        try
        {
            string? p = await ReadAsync(rx.PatientName, isPersonName: true);
            if (p is not null) { rx.PatientName = p; fixedCount++; fixedFields.Add("환자 성명"); }

            string? d = await ReadAsync(rx.DoctorName, isPersonName: true);
            if (d is not null) { rx.DoctorName = d; fixedCount++; fixedFields.Add("처방의사 이름"); }

            string? c = await ReadAsync(rx.ClinicName, isPersonName: false);
            if (c is not null) { rx.ClinicName = c; fixedCount++; fixedFields.Add("의료기관 이름"); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return fixedCount > 0 ? $" {fixedCount}곳 고침(시간 초과로 일부만)" : "(시간 초과)";
        }

        if (fixedFields.Count > 0)
            rx.Warnings.Add($"[글자 다시 읽기] {string.Join("·", fixedFields)}을(를) 한글 전용 엔진으로 다시 읽어 고쳤습니다. 확인해 주세요.");
        return fixedCount > 0 ? $" {fixedCount}곳 고침" : " 고칠 것 없음";

        async Task<string?> ReadAsync(string current, bool isPersonName)
        {
            if (string.IsNullOrWhiteSpace(current)) return null;
            var box = FindBox(winLayout, current);
            if (box is null) return null;

            byte[]? crop = Crop(page, box.Value, isPersonName);
            if (crop is null) return null;

            var layout = await kordoc.RecognizeAsync(crop, detLongSide: 960, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            if (layout is null || layout.Lines.Count == 0) return null;

            string kordocText = string.Join(" ", layout.Lines.Select(l => l.Text));
            return PickCorrection(current, kordocText, isPersonName);
        }
    }

    /// <summary>
    /// kordoc이 읽은 글에서 지금 값과 글자 수가 같은 자리를 찾아, 다른 글자가 허용 수 이하이면 그 글로 바꾼다.
    /// 사람 이름은 1글자, 기관 이름은 2글자까지만 다를 수 있다. 바꿀 것이 없으면 null.
    /// </summary>
    public static string? PickCorrection(string current, string kordocText, bool isPersonName)
    {
        string cur = HangulOnly(current);
        string got = HangulOnly(kordocText);
        if (cur.Length < 2 || got.Length < cur.Length) return null;
        if (got.Contains(cur, StringComparison.Ordinal)) return null; // 같게 읽음

        int maxDiff = isPersonName ? 1 : (cur.Length >= 5 ? 2 : 1);
        string? best = null;
        int bestDiff = int.MaxValue;
        bool tie = false;
        for (int i = 0; i + cur.Length <= got.Length; i++)
        {
            string cand = got.Substring(i, cur.Length);
            int diff = 0;
            for (int k = 0; k < cur.Length; k++) if (cand[k] != cur[k]) diff++;
            if (diff < bestDiff) { bestDiff = diff; best = cand; tie = false; }
            else if (diff == bestDiff && cand != best) tie = true;
        }
        if (best is null || bestDiff == 0 || bestDiff > maxDiff || tie) return null;

        if (isPersonName) return best;

        // 기관 이름: 띄어쓰기·숫자·괄호는 원래 값을 살리고 한글 글자만 바꾼다
        var sb = new StringBuilder(current.Length);
        int h = 0;
        foreach (char ch in current)
        {
            if (ch >= '가' && ch <= '힣') sb.Append(best[h++]);
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string HangulOnly(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s) if (ch >= '가' && ch <= '힣') sb.Append(ch);
        return sb.ToString();
    }

    private readonly record struct Box(double X, double Y, double W, double H);

    /// <summary>윈도 글자 읽기 결과에서 그 값이 적힌 낱말(들)의 자리를 찾는다.</summary>
    private static Box? FindBox(OcrLayoutResult layout, string value)
    {
        string target = HangulOnly(value);
        if (target.Length < 2) return null;

        foreach (var line in layout.Lines)
        {
            if (!HangulOnly(line.Text).Contains(target, StringComparison.Ordinal)) continue;

            // 그 줄에서 값에 들어가는 낱말만 모아 네모를 만든다
            var parts = line.Words
                .Where(w => { string t = HangulOnly(w.Text); return t.Length > 0 && target.Contains(t, StringComparison.Ordinal); })
                .ToList();
            if (parts.Count == 0)
            {
                // 한 낱말 안에 라벨과 붙어 있는 경우 그 낱말 전체
                parts = line.Words.Where(w => HangulOnly(w.Text).Contains(target, StringComparison.Ordinal)).ToList();
            }
            if (parts.Count == 0) continue;

            double x = parts.Min(w => w.X), y = parts.Min(w => w.Y);
            double r = parts.Max(w => w.Right), b = parts.Max(w => w.Bottom);
            return new Box(x, y, r - x, b - y);
        }
        return null;
    }

    private static byte[]? Crop(SKBitmap page, Box box, bool isPersonName)
    {
        double h = Math.Max(box.H, 10);
        double padX = h * (isPersonName ? 0.6 : 0.8);
        double padY = h * 0.45;
        int x = (int)Math.Max(0, box.X - padX);
        int y = (int)Math.Max(0, box.Y - padY);
        int r = (int)Math.Min(page.Width, box.X + box.W + padX);
        int b = (int)Math.Min(page.Height, box.Y + box.H + padY);
        if (r - x < 8 || b - y < 8) return null;

        // 흰 여백을 둘러 글자 찾기(detection)가 가장자리 글자를 놓치지 않게 한다
        int margin = (int)Math.Max(16, h * 0.8);
        var info = new SKImageInfo(r - x + margin * 2, b - y + margin * 2, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(page, new SKRect(x, y, r, b), new SKRect(margin, margin, margin + (r - x), margin + (b - y)));
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }
}
