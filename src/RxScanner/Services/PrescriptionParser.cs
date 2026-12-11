using System.Text.RegularExpressions;
using RxScanner.Models;

namespace RxScanner.Services;

/// <summary>
/// Coordinate-aware parser for Korean standard prescriptions ([별지 제10호서식]).
/// Prioritizes 9-digit HIRA EDI insurance codes (청구코드/보험코드) and numeric fields,
/// using word bounding boxes from Windows.Media.Ocr to align columns accurately.
/// </summary>
public sealed partial class PrescriptionParser
{
    private readonly DrugMasterService? _drugMaster;

    public PrescriptionParser(DrugMasterService? drugMaster = null)
    {
        _drugMaster = drugMaster;
    }

    public PrescriptionData Parse(OcrLayoutResult layout)
    {
        var data = new PrescriptionData();
        var allWords = layout.Lines.SelectMany(l => l.Words).ToList();
        var fullText = layout.FullText;

        if (allWords.Count == 0)
        {
            data.Warnings.Add("인식된 텍스트가 없습니다. 조명을 밝게 하고 흔들리지 않게 다시 촬영해 주세요.");
            return data;
        }

        double imgW = layout.ImageWidth > 0 ? layout.ImageWidth : allWords.Max(w => w.Right);
        double imgH = layout.ImageHeight > 0 ? layout.ImageHeight : allWords.Max(w => w.Bottom);

        // 1. Insurance type
        data.InsuranceType = ParseInsuranceType(layout, fullText);

        // 2. Clinic code (요양기관기호 - 8 digits)
        data.ClinicCode = ParseClinicCode(layout, fullText);

        // 3. Issue date & serial number (교부번호)
        (data.IssueDate, data.IssueNumber) = ParseIssueInfo(layout, fullText);
        if (!PrescriptionDrugItem.IsPlausibleIssueNumber(data.IssueNumber, data.ClinicCode)) data.IssueNumber = string.Empty;

        // 4. Patient info (성명, 주민등록번호)
        ParsePatientInfo(layout, imgW, imgH, data);

        // 5. Clinic details (명칭, 전화번호, 팩스번호)
        ParseClinicDetails(layout, imgW, imgH, data);

        // 6. Doctor info & license number
        ParseDoctorInfo(layout, fullText, imgW, imgH, data);

        // 7. Disease classification codes (질병분류기호 - handles spaced grid boxes like "S 2 2 4 6")
        data.DiseaseCodes = ParseDiseaseCodes(layout, imgW, imgH);

        // 8. Usage period days (사용기간 - same Y-band as 교부일로부터/사용기간)
        data.UsagePeriodDays = ParseUsagePeriod(layout, fullText);

        // 9. Medication table (9-digit insurance code priority)
        data.Drugs = ParseMedicationTable(layout, imgW, imgH, out var tableMeta);

        // 10. Enrich with local drug master CSV if loaded
        if (_drugMaster is not null && _drugMaster.LoadedCount > 0)
        {
            foreach (var drug in data.Drugs)
            {
                if (drug.IsInsuranceCodeValid)
                {
                    drug.MasterDrugName = _drugMaster.LookupName(drug.InsuranceCode);
                }
            }
        }

        // 11. Generate verification warnings for the pharmacist
        PopulateWarnings(data);

        return data;
    }

    /// <summary>
    /// Second-pass local refinement using SkiaSharp cell crops + grid-line removal
    /// for isolated single-digit dosage/frequency/days cells, spaced 5-box disease codes,
    /// and blue-form ink-separated OCR (for cyan/blue pre-printed Korean prescriptions).
    /// Completely offline.
    /// </summary>
    public async Task<PrescriptionData> ParseAndRefineAsync(
        OcrLayoutResult layout,
        byte[] preparedPng,
        ImagePreprocessor preprocessor,
        WindowsOcrService ocr,
        CancellationToken ct = default,
        byte[]? blackInkOnlyPng = null)
    {
        OcrLayoutResult workingLayout = layout;
        byte[] workingPng = preparedPng;
        byte[]? workingBlackPng = blackInkOnlyPng;

        // Automatic deskew for tilted handheld smartphone photos!
        // Even a 3-degree tilt shifts right-side Dose/Freq/Days by >80px relative to left-side drug codes.
        if (layout.TextAngle.HasValue && Math.Abs(layout.TextAngle.Value) >= 1.0 && Math.Abs(layout.TextAngle.Value) <= 35.0)
        {
            double angle = layout.TextAngle.Value;
            workingPng = preprocessor.DeskewPng(preparedPng, angle);
            workingLayout = await ocr.RecognizeAsync(workingPng, ct);
            if (blackInkOnlyPng is not null)
            {
                workingBlackPng = preprocessor.DeskewPng(blackInkOnlyPng, angle);
            }
        }

        byte[] cropSourcePng = workingPng;

        // If this is a blue/cyan pre-printed prescription, run a fast black-ink-only OCR pass
        // so blue table lines cutting through hospital text (0.5, 1, 3, 4, 병원명, 면허번호, 사용기간) vanish!
        OcrLayoutResult? blackLayout = null;
        if (workingBlackPng is not null)
        {
            blackLayout = await ocr.RecognizeAsync(workingBlackPng, ct);
            workingLayout = MergeFormLabelsWithBlackInkValues(workingLayout, blackLayout);
            cropSourcePng = workingBlackPng;
        }

        var data = Parse(workingLayout);
        // Preserve IssueDate / IssueNumber from standard or black-ink pass if merged text split punctuation
        if (string.IsNullOrEmpty(data.IssueDate) || string.IsNullOrEmpty(data.IssueNumber))
        {
            foreach (var fallbackLayout in new[] { blackLayout, layout })
            {
                if (fallbackLayout is null) continue;
                var (stdDate, stdNo) = ParseIssueInfo(fallbackLayout, fallbackLayout.FullText);
                if (string.IsNullOrEmpty(data.IssueDate) && !string.IsNullOrEmpty(stdDate)) data.IssueDate = stdDate;
                if (string.IsNullOrEmpty(data.IssueNumber) && PrescriptionDrugItem.IsPlausibleIssueNumber(stdNo, data.ClinicCode)) data.IssueNumber = stdNo;
            }
        }
        var allWords = workingLayout.Lines.SelectMany(l => l.Words).ToList();
        if (allWords.Count == 0) return data;

        double imgW = workingLayout.ImageWidth > 0 ? workingLayout.ImageWidth : allWords.Max(w => w.Right);
        double imgH = workingLayout.ImageHeight > 0 ? workingLayout.ImageHeight : allWords.Max(w => w.Bottom);

        // 1. Refine any medication rows missing SingleDose / DailyFrequency / TotalDays via zoomed cell crops
        ParseMedicationTable(workingLayout, imgW, imgH, out var tableMeta);
        if (tableMeta is not null)
        {
            double colStep = Math.Max(tableMeta.DaysCenterX - tableMeta.FreqCenterX, tableMeta.FreqCenterX - tableMeta.DoseCenterX);
            double colHalfW = Math.Clamp(colStep * 0.38, 24, 44);
            double rowHalfH = Math.Clamp(tableMeta.MedianWordHeight * 0.85, 15, 24);

            for (int i = 0; i < data.Drugs.Count && i < tableMeta.RowCenterYs.Count; i++)
            {
                var drug = data.Drugs[i];
                double cy = tableMeta.RowCenterYs[i];
                double numCy = cy + tableMeta.NumRowOffsetY;

                // Zoomed 3x re-OCR for any row whose 9-digit insurance code was blurry on a smartphone photo
                if (!drug.IsInsuranceCodeValid && !PrescriptionDrugItem.IsValidCustomPharmacyCode(drug.InsuranceCode) && tableMeta.CodeColLeftX > 0 && tableMeta.CodeColRightX > tableMeta.CodeColLeftX)
                {
                    string refinedCode = await ReadInsuranceCodeCellAsync(
                        cropSourcePng, preprocessor, ocr,
                        tableMeta.CodeColLeftX, tableMeta.CodeColRightX, cy, rowHalfH * 1.35, ct);
                    if (refinedCode.Length != 9 && !ReferenceEquals(cropSourcePng, workingPng))
                    {
                        refinedCode = await ReadInsuranceCodeCellAsync(
                            workingPng, preprocessor, ocr,
                            tableMeta.CodeColLeftX, tableMeta.CodeColRightX, cy, rowHalfH * 1.35, ct);
                    }
                    if (refinedCode.Length == 9)
                    {
                        drug.InsuranceCode = refinedCode;
                        if (_drugMaster is not null && _drugMaster.LoadedCount > 0)
                            drug.MasterDrugName = _drugMaster.LookupName(refinedCode);
                    }
                }

                if (string.IsNullOrEmpty(drug.SingleDose))
                {
                    drug.SingleDose = await ReadNumericCellAsync(
                        cropSourcePng, preprocessor, ocr, tableMeta.DoseCenterX, numCy, colHalfW, rowHalfH, ct);
                }
                if (string.IsNullOrEmpty(drug.DailyFrequency))
                {
                    drug.DailyFrequency = await ReadNumericCellAsync(
                        cropSourcePng, preprocessor, ocr, tableMeta.FreqCenterX, numCy, colHalfW, rowHalfH, ct);
                }
                if (string.IsNullOrEmpty(drug.TotalDays))
                {
                    drug.TotalDays = await ReadNumericCellAsync(
                        cropSourcePng, preprocessor, ocr, tableMeta.DaysCenterX, numCy, colHalfW, rowHalfH, ct);
                }

                // 1일 투여횟수가 7 이상(예: 크라목신 '50', 2026-12-11)이면 잘못 읽었을 가능성이 커서 그 칸만 크게 다시 읽는다.
                if (int.TryParse(drug.DailyFrequency, out int freqNow) && freqNow > 6)
                {
                    string again = await ReadNumericCellAsync(
                        cropSourcePng, preprocessor, ocr, tableMeta.FreqCenterX, numCy, colHalfW, rowHalfH, ct);
                    if (int.TryParse(again, out int freqAgain) && freqAgain is >= 1 and <= 6)
                        drug.DailyFrequency = again;
                }
            }
        }

        // 2. Refine 질병분류기호 (5-box spaced grid rows) via grid-erased compacted strips
        var refinedDiseaseCodes = await RefineDiseaseGridAsync(workingLayout, cropSourcePng, preprocessor, ocr, imgW, imgH, ct);
        if (refinedDiseaseCodes.Count > 0)
        {
            var merged = new List<string>();
            foreach (var code in refinedDiseaseCodes)
            {
                if (!merged.Contains(code)) merged.Add(code);
            }
            foreach (var code in data.DiseaseCodes)
            {
                if (!merged.Any(m => m.StartsWith(code, StringComparison.Ordinal) || code.StartsWith(m, StringComparison.Ordinal)))
                    merged.Add(code);
            }
            data.DiseaseCodes = merged;
        }

        // Recompute warnings after refinement + cross-check with local HIRA drug master DB (if loaded)
        data.Warnings.Clear();
        var masterNotices = new List<string>();
        if (_drugMaster is not null && _drugMaster.LoadedCount > 0)
        {
            foreach (var drug in data.Drugs)
            {
                var rec = _drugMaster.VerifyOrRecoverDrug(drug.InsuranceCode, drug.DrugName);
                if (rec is not null)
                {
                    drug.MasterDrugName = rec.OfficialName;
                    if (rec.CodeWasCorrected)
                    {
                        drug.InsuranceCode = rec.Code;
                        if (rec.MatchedByName)
                        {
                            drug.IsCustomMapped = true;
                            masterNotices.Add($"[약가마스터 자동매칭] {drug.LineIndex}번 약품 {rec.Detail}");
                        }
                        else
                        {
                            masterNotices.Add($"[약가DB 자동보정] {drug.LineIndex}번 약품 {rec.Detail} — 확인해 주세요.");
                        }
                    }
                }
                else if (drug.IsInsuranceCodeValid)
                {
                    masterNotices.Add($"[약가DB 미일치] {drug.LineIndex}번 보험코드({drug.InsuranceCode})가 심평원 약가마스터에 없습니다. 숫자 오인식 여부를 확인해 주세요.");
                }
            }
        }
        PopulateWarnings(data);
        data.Warnings.AddRange(masterNotices);
        return data;
    }

    /// <summary>
    /// Combines the clean black-ink OCR words (no blue-line interference) with blue pre-printed form labels
    /// from the standard OCR pass so coordinate anchors ("성명", "명칭", "면허번호", "사용기간", "투약량") stay intact!
    /// </summary>
    private static OcrLayoutResult MergeFormLabelsWithBlackInkValues(
        OcrLayoutResult standardLayout,
        OcrLayoutResult blackLayout)
    {
        var mergedWords = new List<OcrWordBox>(blackLayout.Lines.SelectMany(l => l.Words));

        foreach (var sw in standardLayout.Lines.SelectMany(l => l.Words))
        {
            // Add standard-pass word ONLY if no black-ink word already occupies the same spot
            bool overlapsBlack = mergedWords.Any(bw =>
                Math.Abs(bw.CenterY - sw.CenterY) < Math.Max(sw.Height * 0.8, 14) &&
                !(bw.Right < sw.X - 4 || bw.X > sw.Right + 4));

            if (!overlapsBlack)
            {
                mergedWords.Add(sw);
            }
        }

        // Rebuild lines grouped by Y
        var result = new OcrLayoutResult
        {
            ImageWidth = standardLayout.ImageWidth,
            ImageHeight = standardLayout.ImageHeight,
            TextAngle = blackLayout.TextAngle ?? standardLayout.TextAngle,
            LanguageTag = standardLayout.LanguageTag
        };

        var clusters = ClusterByY(mergedWords, tolerance: 12);
        foreach (var cluster in clusters)
        {
            var ordered = cluster.OrderBy(w => w.X).ToList();
            double minX = ordered.Min(w => w.X);
            double minY = ordered.Min(w => w.Y);
            double maxX = ordered.Max(w => w.Right);
            double maxY = ordered.Max(w => w.Bottom);
            result.Lines.Add(new OcrLineBox
            {
                Text = string.Join(" ", ordered.Select(w => w.Text)),
                X = minX,
                Y = minY,
                Width = maxX - minX,
                Height = maxY - minY,
                Words = ordered
            });
        }

        result.Lines = result.Lines.OrderBy(l => l.CenterY).ThenBy(l => l.X).ToList();
        return result;
    }

    private static async Task<string> ReadInsuranceCodeCellAsync(
        byte[] preparedPng,
        ImagePreprocessor preprocessor,
        WindowsOcrService ocr,
        double leftX,
        double rightX,
        double centerY,
        double halfH,
        CancellationToken ct)
    {
        int x = (int)Math.Round(leftX - 18);
        int w = (int)Math.Round((rightX - leftX) + 40);
        int y = (int)Math.Round(centerY - halfH);
        int h = (int)Math.Round(halfH * 2);

        byte[]? crop = preprocessor.CropStripForOcr(preparedPng, x, y, w, h, scale: 3);
        if (crop is null) return string.Empty;

        var res = await ocr.RecognizeLatinAsync(crop, ct);
        string raw = string.Join(" ", res.Lines.SelectMany(l => l.Words).Select(w => w.Text)).Trim();
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        // Primary: reuse ExtractInsuranceCodeAndName (handles "(648503360)", "67170이32", spaced "6459 00370", and trailing Hangul!)
        var (extracted, _) = ExtractInsuranceCodeAndName(raw);
        if (extracted.Length == 9) return extracted;

        // Fallback: extract any contiguous 9-digit sequence after OCR digit normalization
        string normalized = NormalizeCodeDigitsOnly(raw);
        var m = Regex.Match(normalized, @"^\d{9}");
        return m.Success ? m.Value : string.Empty;
    }

    private static async Task<string> ReadNumericCellAsync(
        byte[] preparedPng,
        ImagePreprocessor preprocessor,
        WindowsOcrService ocr,
        double centerX,
        double centerY,
        double halfW,
        double halfH,
        CancellationToken ct)
    {
        byte[]? crop = preprocessor.CropCellForOcr(
            preparedPng,
            (int)Math.Round(centerX - halfW),
            (int)Math.Round(centerY - halfH),
            (int)Math.Round(halfW * 2),
            (int)Math.Round(halfH * 2),
            scale: 2);

        if (crop is null) return string.Empty;

        var res = await ocr.RecognizeLatinAsync(crop, ct);
        string raw = string.Join(" ", res.Lines.SelectMany(l => l.Words).Select(w => w.Text));
        // Strip the synthetic leading/trailing "88" numeric context anchors added by CropCellForOcr
        var innerMatch = Regex.Match(raw, @"88\s*([0-9OolI\|\./,!]+)\s*88");
        string candidate = innerMatch.Success ? innerMatch.Groups[1].Value.Replace('!', '1') : string.Empty;
        return NormalizeDoseToken(candidate);
    }

    private static async Task<List<string>> RefineDiseaseGridAsync(
        OcrLayoutResult layout,
        byte[] preparedPng,
        ImagePreprocessor preprocessor,
        WindowsOcrService ocr,
        double imgW,
        double imgH,
        CancellationToken ct)
    {
        var results = new List<string>();
        var allWords = layout.Lines.SelectMany(l => l.Words).ToList();

        var diseaseAnchor = allWords.FirstOrDefault(w =>
            w.X < imgW * 0.18 &&
            (NormalizeCompact(w.Text).Contains("질병") || NormalizeCompact(w.Text).Contains("분류")));
        bool anchoredOnBottomLabel = false;
        if (diseaseAnchor is null)
        {
            diseaseAnchor = allWords.FirstOrDefault(w =>
                w.X < imgW * 0.18 &&
                w.CenterY >= imgH * 0.18 && w.CenterY <= imgH * 0.45 &&
                NormalizeCompact(w.Text).Contains("기호"));
            anchoredOnBottomLabel = diseaseAnchor is not null;
        }
        if (diseaseAnchor is null) return results;

        var rightAnchor = allWords.FirstOrDefault(w =>
            w.CenterY >= diseaseAnchor.Y - imgH * 0.06 &&
            w.CenterY <= diseaseAnchor.Y + imgH * 0.08 &&
            w.X > imgW * 0.28 && w.X < imgW * 0.48 &&
            (NormalizeCompact(w.Text).Contains("처방") || NormalizeCompact(w.Text).Contains("의료") || NormalizeCompact(w.Text) == "성"));

        int boxLeft = (int)Math.Round(diseaseAnchor.Right + imgW * 0.015);
        int boxRight = (int)Math.Round((rightAnchor?.X ?? imgW * 0.365) - 6);
        if (boxRight - boxLeft < 80) return results;

        // Korean [별지 제10호서식] has 2 equal-height disease code rows between "질병분류기호" top and "*환자의 요구가..." disclaimer
        var disclaimerWord = allWords.FirstOrDefault(w =>
            w.CenterY > diseaseAnchor.Y &&
            w.CenterY < imgH * 0.55 &&
            (NormalizeCompact(w.Text).Contains("질병분류기호를") ||
             NormalizeCompact(w.Text).Contains("분류기호를") ||
             NormalizeCompact(w.Text).Contains("문류기") ||
             NormalizeCompact(w.Text).Contains("기재하지") ||
             NormalizeCompact(w.Text).Contains("환자의요구")));

        int blockBottom = disclaimerWord is not null
            ? (int)Math.Round(disclaimerWord.Y - 4)
            : (int)Math.Round(diseaseAnchor.Bottom + (anchoredOnBottomLabel ? 14 : imgH * 0.055));
        int blockTop = anchoredOnBottomLabel
            ? blockBottom - (int)Math.Round(imgH * 0.068)
            : (int)Math.Round(diseaseAnchor.Y - 10);
        int blockH = Math.Clamp(blockBottom - blockTop, 40, (int)Math.Round(imgH * 0.12));
        int rowH = blockH / 2;
        int[] rowTops = [blockTop, blockTop + rowH];

        foreach (int rTop in rowTops)
        {
            byte[]? strip = preprocessor.CompactGridRowForOcr(
                preparedPng, boxLeft, rTop, boxRight - boxLeft, rowH, scale: 2);
            if (strip is null) continue;

            var ocrRes = await ocr.RecognizeLatinAsync(strip, ct);
            string raw = string.Concat(ocrRes.Lines.SelectMany(l => l.Words).Select(w => w.Text))
                .Replace(" ", string.Empty)
                .Replace(".", string.Empty)
                .ToUpperInvariant();

            if (raw.Length < 3 || raw.Length > 7 || raw.Any(c => c >= '가' && c <= '힣'))
                continue;

            string normalized = NormalizeDiseaseCode(raw);
            if (DiseaseCodeRegex().IsMatch(normalized) && !results.Contains(normalized))
            {
                results.Add(normalized);
            }
        }

        return results;
    }

    private static string ParseInsuranceType(OcrLayoutResult layout, string fullText)
    {
        // Check top 22% of document for checked mark (V, ✓, ☑, ✔, ■) immediately preceding an insurance label
        double topLimit = layout.ImageHeight * 0.25;
        var topText = string.Join(" ", layout.Lines.Where(l => l.CenterY <= topLimit).Select(l => l.Text));
        if (string.IsNullOrWhiteSpace(topText)) topText = fullText;

        if (Regex.IsMatch(topText, @"[V✓✔☑■●]\s*의료\s*보\s*호|의료\s*급\s*여\s*[V✓✔☑■●]"))
            return "의료급여";
        if (Regex.IsMatch(topText, @"[V✓✔☑■●]\s*산재\s*보\s*험"))
            return "산재보험";
        if (Regex.IsMatch(topText, @"[V✓✔☑■●]\s*자동차\s*보\s*험"))
            return "자동차보험";
        if (Regex.IsMatch(topText, @"[V✓✔☑■●]\s*기\s*타"))
            return "기타";
        if (Regex.IsMatch(topText, @"[V✓✔☑■●]\s*(의료\s*보\s*험|건강\s*보\s*험)"))
            return "건강보험";

        return "건강보험";
    }

    private static string ParseClinicCode(OcrLayoutResult layout, string fullText)
    {
        // Prefer 8-digit token on the same line as "요양기관기호"
        var labelLine = layout.Lines.FirstOrDefault(l =>
            NormalizeCompact(l.Text).Contains("요양기관") ||
            NormalizeCompact(l.Text).Contains("기관기호"));

        if (labelLine is not null)
        {
            // Look on same horizontal band (+/- 25px)
            var bandWords = layout.Lines
                .Where(l => Math.Abs(l.CenterY - labelLine.CenterY) <= Math.Max(labelLine.Height * 1.3, 25))
                .SelectMany(l => l.Words)
                .OrderBy(w => w.X)
                .ToList();

            var labelWord = bandWords.FirstOrDefault(w =>
                NormalizeCompact(w.Text).Contains("요양") || NormalizeCompact(w.Text).Contains("기호"));
            double minX = labelWord?.Right ?? 0;

            string rightText = string.Concat(bandWords.Where(w => w.X >= minX - 10).Select(w => w.Text));
            var digits = ExtractFixedDigits(rightText, 8);
            if (!string.IsNullOrEmpty(digits)) return digits;
        }

        // Fallback regex on full text
        var match = ClinicCodeRegex().Match(fullText);
        if (match.Success) return NormalizeDigitsOnly(match.Groups[1].Value);

        // Camera photo fallback: look for standalone 8-digit number in upper-right quadrant (y < 32%, x > 55%)
        double imgW = layout.ImageWidth > 0 ? layout.ImageWidth : 1000;
        double imgH = layout.ImageHeight > 0 ? layout.ImageHeight : 1400;
        var topRight8 = layout.Lines
            .Where(l => l.CenterY <= imgH * 0.34)
            .SelectMany(l => l.Words)
            .Where(w => w.X >= imgW * 0.55)
            .Select(w => ExtractFixedDigits(w.Text, 8))
            .FirstOrDefault(d => !string.IsNullOrEmpty(d) && !d.StartsWith("20"));
        if (!string.IsNullOrEmpty(topRight8)) return topRight8;

        return string.Empty;
    }

    private static (string Date, string Number) ParseIssueInfo(OcrLayoutResult layout, string fullText)
    {
        // Primary: assemble the horizontal 교부번호 band left-to-right (handles OCR splitting "제", "04039", "호" onto separate lines!)
        string bandText = string.Empty;
        double imgW = layout.ImageWidth > 0 ? layout.ImageWidth : 1000;
        double imgH = layout.ImageHeight > 0 ? layout.ImageHeight : 1400;
        var yearWord = layout.Lines
            .Where(l => l.CenterY >= imgH * 0.08 && l.CenterY <= imgH * 0.32)
            .SelectMany(l => l.Words)
            .FirstOrDefault(w => w.X < imgW * 0.45 && Regex.IsMatch(w.Text, @"^20\d{2}"));
        if (yearWord is not null)
        {
            var sameBand = layout.Lines
                .SelectMany(l => l.Words)
                .Where(w => Math.Abs(w.CenterY - yearWord.CenterY) <= Math.Max(yearWord.Height * 1.4, 24) && w.X < imgW * 0.58)
                .OrderBy(w => w.X)
                .Select(w => w.Text);
            bandText = string.Join(" ", sameBand);
        }

        string searchSpace = string.IsNullOrEmpty(bandText) ? fullText : $"{bandText}\n{fullText}";

        // Matches: 2026년 12월 07일 — 제 04005 호  (with flexible OCR spaces/dashes)
        var m = IssueDateAndNoRegex().Match(searchSpace);
        if (m.Success)
        {
            string year = m.Groups["y"].Value;
            string month = m.Groups["m"].Value.PadLeft(2, '0');
            string day = m.Groups["d"].Value.PadLeft(2, '0');
            string num = NormalizeDigitsOnly(m.Groups["no"].Value);
            return ($"{year}-{month}-{day}", num);
        }

        // Date only fallback (handles 2026-12-07, 2026.12.07, 2026 12 07, and compact 20261207 when blue line hid dashes)
        string date = string.Empty;
        var dm = DateOnlyRegex().Match(searchSpace);
        if (dm.Success &&
            int.TryParse(dm.Groups["m"].Value, out int mo) && mo is >= 1 and <= 12 &&
            int.TryParse(dm.Groups["d"].Value, out int dy) && dy is >= 1 and <= 31)
        {
            date = $"{dm.Groups["y"].Value}-{mo:D2}-{dy:D2}";
        }
        else
        {
            var compactDate = Regex.Match(searchSpace, @"(?<!\d)(20\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(?!\d)");
            if (compactDate.Success)
                date = $"{compactDate.Groups[1].Value}-{compactDate.Groups[2].Value}-{compactDate.Groups[3].Value}";
        }

        string serial = string.Empty;
        var sm = IssueSerialOnlyRegex().Match(searchSpace);
        if (sm.Success)
        {
            serial = NormalizeDigitsOnly(sm.Groups[1].Value);
        }

        return (date, serial);
    }

    private static void ParsePatientInfo(OcrLayoutResult layout, double imgW, double imgH, PrescriptionData data)
    {
        // Dynamic upper-section bottom: use the disclaimer line ("질병분류기호를 기재하지...") if present,
        // so zoomed-in or cropped smartphone photos (where the upper header occupies 40-50% of frame height) work seamlessly.
        var disclaimerAnchor = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w =>
                w.CenterY >= imgH * 0.20 && w.CenterY <= imgH * 0.65 &&
                (NormalizeCompact(w.Text).Contains("분류기호를") ||
                 NormalizeCompact(w.Text).Contains("기재하지") ||
                 NormalizeCompact(w.Text).Contains("환자의요구")));
        double upperMaxY = disclaimerAnchor is not null
            ? disclaimerAnchor.Y - 4
            : (imgH / Math.Max(imgW, 1) < 1.25 ? imgH * 0.48 : imgH * 0.34);

        var leftUpperLines = layout.Lines
            .Where(l => l.CenterY >= imgH * 0.08 && l.CenterY <= upperMaxY)
            .ToList();

        // Patient Name: find "성명" or standalone "명" label in left half (above 주민등록번호)
        var rrnAnchorWord = leftUpperLines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w => NormalizeCompact(w.Text).Contains("주민") && w.X < imgW * 0.35);
        double maxNameY = rrnAnchorWord is not null ? rrnAnchorWord.Y - 6 : upperMaxY * 0.78;

        OcrWordBox? nameLabel = null;
        foreach (var line in leftUpperLines.Where(l => l.CenterY <= maxNameY))
        {
            var words = line.Words.Where(w => w.X < imgW * 0.32).OrderBy(w => w.X).ToList();
            for (int i = 0; i < words.Count; i++)
            {
                string compact = NormalizeCompact(words[i].Text);
                if (compact == "성명")
                {
                    nameLabel = words[i];
                    break;
                }
                if (compact == "성" && i + 1 < words.Count && NormalizeCompact(words[i + 1].Text) == "명")
                {
                    nameLabel = words[i + 1];
                    break;
                }
                if (compact == "명" && words[i].X >= imgW * 0.10 && words[i].X <= imgW * 0.28)
                {
                    nameLabel = words[i];
                    break;
                }
            }
            if (nameLabel is not null) break;
        }

        if (nameLabel is not null)
        {
            var candidateWords = leftUpperLines
                .SelectMany(l => l.Words)
                .Where(w =>
                    Math.Abs(w.CenterY - nameLabel.CenterY) <= Math.Max(nameLabel.Height * 1.4, 24) &&
                    w.X > nameLabel.Right + 5 &&
                    w.Right < imgW * 0.47) // Strictly left of the vertical "의료기관" divider column!
                .OrderBy(w => w.X)
                .ToList();

            // Take only the contiguous name token cluster (stop before any wide horizontal jump > 60px)
            var nameTokens = new List<OcrWordBox>();
            foreach (var cw in candidateWords)
            {
                if (nameTokens.Count > 0 && cw.X - nameTokens[^1].Right > Math.Max(cw.Height * 2.2, 55))
                    break;
                nameTokens.Add(cw);
            }

            string joined = string.Concat(nameTokens.Select(w => w.Text)).Trim();
            joined = Regex.Replace(joined, @"(의료|기관|명칭|환자|성명|주민|등록|번호)", string.Empty).Trim();
            var hangulMatch = Regex.Match(joined, @"[가-힣]{2,5}");
            if (hangulMatch.Success)
            {
                data.PatientName = hangulMatch.Value;
            }
        }

        // Fallback for faint blue pre-printed forms where "성명" label wasn't read:
        // (a) look directly above 주민등록번호, OR (b) look directly below 교부번호 (제 NNNN 호) in the patient value box (X = 20%..46%)
        if (string.IsNullOrEmpty(data.PatientName))
        {
            double bandTop = 0, bandBot = 0;
            if (rrnAnchorWord is not null)
            {
                bandTop = rrnAnchorWord.Y - imgH * 0.036;
                bandBot = rrnAnchorWord.Y - 4;
            }
            else
            {
                var issueNumWord = leftUpperLines
                    .SelectMany(l => l.Words)
                    .FirstOrDefault(w =>
                        w.X >= imgW * 0.18 && w.X <= imgW * 0.45 &&
                        (Regex.IsMatch(w.Text, @"제.*\d{3,6}") || (!string.IsNullOrEmpty(data.IssueNumber) && w.Text.Contains(data.IssueNumber))));
                if (issueNumWord is not null)
                {
                    bandTop = issueNumWord.Bottom + 8;
                    bandBot = issueNumWord.Bottom + Math.Max(imgH * 0.08, 120);
                }
            }

            if (bandBot > bandTop)
            {
                var fallbackWords = leftUpperLines
                    .SelectMany(l => l.Words)
                    .Where(w =>
                        w.CenterY >= bandTop && w.CenterY <= bandBot &&
                        w.X >= imgW * 0.20 && w.Right <= imgW * 0.46)
                    .OrderBy(w => w.X)
                    .ToList();

                // Never strip single syllables like "호"/"제" because Korean names frequently contain them (e.g. 지호, 민호)!
                string joined = string.Concat(fallbackWords.Select(w => w.Text));
                joined = Regex.Replace(joined, @"제\s*\d+\s*호", string.Empty);
                joined = Regex.Replace(joined, @"(교부번호|환자|성명|의료기관)", string.Empty).Trim();
                var hm = Regex.Match(joined, @"[가-힣]{2,4}");
                if (hm.Success) data.PatientName = hm.Value;
            }
        }

        // Resident Registration Number (주민등록번호): scan left half for 6-7 digit pattern
        var rrnBandText = string.Join(" ",
            leftUpperLines
                .SelectMany(l => l.Words)
                .Where(w => w.X < imgW * 0.55)
                .OrderBy(w => w.CenterY)
                .ThenBy(w => w.X)
                .Select(w => w.Text));

        var rrnMatch = RrnRegex().Match(rrnBandText);
        if (rrnMatch.Success)
        {
            data.RrnFront = NormalizeDigitsOnly(rrnMatch.Groups[1].Value);
            data.RrnBack = NormalizeDigitsOnly(rrnMatch.Groups[2].Value);
            if (data.RrnFront.Length == 6 && data.RrnBack.Length == 7)
            {
                data.RrnChecksumValid = ValidateKoreanRrnChecksum(data.RrnFront, data.RrnBack);
            }
        }
        else
        {
            // Partial front 6 digits (e.g., back digits redacted or masked on printout)
            var rrnLabel = leftUpperLines
                .SelectMany(l => l.Words)
                .FirstOrDefault(w => NormalizeCompact(w.Text).Contains("주민") && w.X < imgW * 0.35);
            if (rrnLabel is not null)
            {
                var rrnWords = leftUpperLines
                    .SelectMany(l => l.Words)
                    .Where(w =>
                        Math.Abs(w.CenterY - rrnLabel.CenterY) <= Math.Max(rrnLabel.Height * 1.4, 24) &&
                        w.X > rrnLabel.Right &&
                        w.X < imgW * 0.52)
                    .OrderBy(w => w.X)
                    .Select(w => w.Text);
                string digits = NormalizeDigitsOnly(string.Concat(rrnWords));
                if (digits.Length >= 6)
                {
                    data.RrnFront = digits[..6];
                    if (digits.Length >= 13)
                    {
                        data.RrnBack = digits.Substring(6, 7);
                        data.RrnChecksumValid = ValidateKoreanRrnChecksum(data.RrnFront, data.RrnBack);
                    }
                }
            }
        }
    }

    private static void ParseClinicDetails(OcrLayoutResult layout, double imgW, double imgH, PrescriptionData data)
    {
        var rightUpperWords = layout.Lines
            .Where(l => l.CenterY >= imgH * 0.08 && l.CenterY <= imgH * 0.30)
            .SelectMany(l => l.Words)
            .Where(w => w.X >= imgW * 0.48)
            .ToList();

        // 명칭 (handles "명칭", "칭", split "명   칭", and slightly vertically-shifted blue pre-printed forms)
        var nameLbl = rightUpperWords.FirstOrDefault(w =>
            NormalizeCompact(w.Text) is "명칭" or "칭" or "명" && w.X >= imgW * 0.50 && w.X <= imgW * 0.68);
        if (nameLbl is not null)
        {
            var valWords = rightUpperWords
                .Where(w =>
                    Math.Abs(w.CenterY - nameLbl.CenterY) <= Math.Max(nameLbl.Height * 1.8, 30) &&
                    w.X > nameLbl.Right + 5 &&
                    NormalizeCompact(w.Text) is not ("칭" or "명" or "징"))
                .OrderBy(w => w.X);
            data.ClinicName = Regex.Replace(string.Join(" ", valWords.Select(w => w.Text)).Trim(), @"^[칭징명]\s+", string.Empty);
        }
        else
        {
            // Fallback: clinic name sits in right half directly above 전화번호 (e.g. ending in 의원/병원/치과/한의원/센터)
            var clinicWord = rightUpperWords
                .Where(w => w.X >= imgW * 0.58 && w.CenterY >= imgH * 0.14 && w.CenterY <= imgH * 0.24)
                .FirstOrDefault(w => Regex.IsMatch(w.Text, @"(의원|병원|치과|한의원|클리닉|보건소)"));
            if (clinicWord is not null) data.ClinicName = clinicWord.Text.Trim();
        }

        // 전화번호
        var phoneLbl = rightUpperWords.FirstOrDefault(w => NormalizeCompact(w.Text).Contains("전화"));
        if (phoneLbl is not null)
        {
            var valWords = rightUpperWords
                .Where(w =>
                    Math.Abs(w.CenterY - phoneLbl.CenterY) <= Math.Max(phoneLbl.Height * 1.4, 24) &&
                    w.X > phoneLbl.Right + 5)
                .OrderBy(w => w.X);
            var pm = PhoneRegex().Match(string.Concat(valWords.Select(w => w.Text)));
            if (pm.Success) data.ClinicPhone = pm.Value;
        }

        // 팩스번호
        var faxLbl = rightUpperWords.FirstOrDefault(w => NormalizeCompact(w.Text).Contains("팩스"));
        if (faxLbl is not null)
        {
            var valWords = rightUpperWords
                .Where(w =>
                    Math.Abs(w.CenterY - faxLbl.CenterY) <= Math.Max(faxLbl.Height * 1.4, 24) &&
                    w.X > faxLbl.Right + 5)
                .OrderBy(w => w.X);
            var fm = PhoneRegex().Match(string.Concat(valWords.Select(w => w.Text)));
            if (fm.Success) data.ClinicFax = fm.Value;
        }
    }

    private static void ParseDoctorInfo(
        OcrLayoutResult layout,
        string fullText,
        double imgW,
        double imgH,
        PrescriptionData data)
    {
        // License number: scan same horizontal Y-band as "면허번호" (OCR often splits "면허번호" and "제 77788 호" into separate lines)
        var licAnchor = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w => NormalizeCompact(w.Text).Contains("면허번호"));

        if (licAnchor is not null)
        {
            // Allow wider vertical margin (±34px) for blue pre-printed forms where numbers print slightly above "제 ___ 호"
            var bandWords = layout.Lines
                .SelectMany(l => l.Words)
                .Where(w =>
                    Math.Abs(w.CenterY - licAnchor.CenterY) <= Math.Max(licAnchor.Height * 2.0, 34) &&
                    w.X > licAnchor.Right - 4)
                .OrderBy(w => w.X)
                .Select(w => w.Text);
            string bandJoined = string.Join(" ", bandWords);
            var bandDigits = Regex.Match(bandJoined, @"(?<!\d)(\d{4,8})(?!\d)");
            if (bandDigits.Success)
            {
                data.DoctorLicenseNumber = bandDigits.Groups[1].Value;
            }
        }

        if (string.IsNullOrEmpty(data.DoctorLicenseNumber))
        {
            var licMatch = LicenseNumberRegex().Match(fullText);
            if (licMatch.Success)
            {
                data.DoctorLicenseNumber = NormalizeDigitsOnly(licMatch.Groups[1].Value);
            }
        }

        // Fallback when "면허번호" label was slightly garbled on a phone photo:
        // look directly below "의사" / "치과의사" / "한의사" in the right-side license box (X > 68%)
        if (string.IsNullOrEmpty(data.DoctorLicenseNumber))
        {
            var docTypeWord = layout.Lines
                .Where(l => l.CenterY >= imgH * 0.16 && l.CenterY <= imgH * 0.45)
                .SelectMany(l => l.Words)
                .FirstOrDefault(w => w.X >= imgW * 0.65 && NormalizeCompact(w.Text) is "의사" or "치과의사" or "한의사");
            if (docTypeWord is not null)
            {
                var belowNum = layout.Lines
                    .SelectMany(l => l.Words)
                    .Where(w =>
                        w.X >= imgW * 0.68 &&
                        w.CenterY > docTypeWord.Bottom + 4 &&
                        w.CenterY <= docTypeWord.Bottom + Math.Max(imgH * 0.06, 110))
                    .Select(w => Regex.Match(w.Text, @"^\d{4,7}$"))
                    .FirstOrDefault(m => m.Success);
                if (belowNum is not null)
                {
                    data.DoctorLicenseNumber = belowNum.Value;
                }
            }
        }

        if (fullText.Contains("치과의사")) data.DoctorLicenseType = "치과의사";
        else if (fullText.Contains("한의사")) data.DoctorLicenseType = "한의사";
        else data.DoctorLicenseType = "의사";

        // Doctor name: located to the right of the vertical "처방의료인의 성명" label and strictly ABOVE the disclaimer line
        var disclaimerWord = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w =>
                w.CenterY >= imgH * 0.20 && w.CenterY <= imgH * 0.38 &&
                (NormalizeCompact(w.Text).Contains("질병분류기호를") ||
                 NormalizeCompact(w.Text).Contains("기재하지") ||
                 NormalizeCompact(w.Text).Contains("환자의요구")));
        double doctorMaxY = disclaimerWord is not null ? disclaimerWord.Y - 6 : imgH * 0.31;

        var docLabelRight = layout.Lines
            .Where(l => l.CenterY >= imgH * 0.18 && l.CenterY <= doctorMaxY)
            .SelectMany(l => l.Words)
            .Where(w => w.X >= imgW * 0.35 && w.X <= imgW * 0.50 &&
                        (NormalizeCompact(w.Text).Contains("의료") || NormalizeCompact(w.Text).Contains("처방") || NormalizeCompact(w.Text) == "인의"))
            .Select(w => w.Right)
            .DefaultIfEmpty(imgW * 0.42)
            .Max();

        var doctorBandWords = layout.Lines
            .Where(l => l.CenterY >= imgH * 0.18 && l.CenterY <= doctorMaxY)
            .SelectMany(l => l.Words)
            .Where(w => w.X >= docLabelRight + 2 && w.X <= imgW * 0.68)
            .OrderBy(w => w.X)
            .ToList();

        string[] doctorStopWords = ["처방", "의료", "인의", "성명", "의사", "면허", "종별", "번호", "기재하지", "아니합니다", "환자의", "요구가", "있는"];
        foreach (var w in doctorBandWords)
        {
            string compact = NormalizeCompact(w.Text);
            if (doctorStopWords.Any(sw => compact.Contains(sw))) continue;
            var m = Regex.Match(compact, @"^[가-힣]{2,4}$");
            if (m.Success)
            {
                data.DoctorName = m.Value;
                break;
            }
        }
    }

    private static List<string> ParseDiseaseCodes(OcrLayoutResult layout, double imgW, double imgH)
    {
        var results = new List<string>();

        // Find the vertical band around "질병분류기호" (or anchor directly above disclaimer line on blue/cropped forms)
        var anchor = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w =>
                w.X < imgW * 0.20 &&
                (NormalizeCompact(w.Text).Contains("질병") || NormalizeCompact(w.Text).Contains("분류")));

        var disclaimerWord = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w =>
                w.CenterY >= imgH * 0.20 && w.CenterY <= imgH * 0.65 &&
                (NormalizeCompact(w.Text).Contains("분류기호를") ||
                 NormalizeCompact(w.Text).Contains("기재하지") ||
                 NormalizeCompact(w.Text).Contains("환자의요구")));

        double minY, maxY;
        if (anchor is not null)
        {
            // 질병기호 칸이 두 줄이면 첫 줄은 '질병분류기호' 글자보다 조금 위에 있다 → 위로 넉넉히 본다 (한글 줄은 아래에서 건너뜀)
            minY = anchor.Y - anchor.Height * 1.8;
            maxY = anchor.Bottom + anchor.Height * 3.2;
        }
        else if (disclaimerWord is not null)
        {
            maxY = disclaimerWord.Y - 6;
            minY = maxY - Math.Max(imgH * 0.13, 180);
        }
        else
        {
            minY = imgH * 0.23;
            maxY = imgH * 0.33;
        }

        // Also clamp right boundary before "처방의료인의" (~36% of image width)
        var rightAnchor = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w =>
                w.CenterY >= minY && w.CenterY <= maxY &&
                w.X > imgW * 0.25 && w.X < imgW * 0.48 &&
                (NormalizeCompact(w.Text).Contains("처방") || NormalizeCompact(w.Text).Contains("의료")));
        double maxX = rightAnchor is not null ? rightAnchor.X - 4 : imgW * 0.36;
        double minX = anchor is not null ? anchor.Right + 2 : imgW * 0.12;

        var cellWords = layout.Lines
            .SelectMany(l => l.Words)
            .Where(w => w.CenterY >= minY && w.CenterY <= maxY && w.CenterX >= minX && w.CenterX <= maxX)
            .OrderBy(w => w.CenterY)
            .ThenBy(w => w.X)
            .ToList();

        // Cluster words into rows by Y
        var rows = ClusterByY(cellWords, tolerance: Math.Max(imgH * 0.012, 14));
        foreach (var row in rows)
        {
            string raw = string.Concat(row.OrderBy(w => w.X).Select(w => w.Text))
                .Replace(" ", string.Empty)
                .Replace(".", string.Empty)
                .ToUpperInvariant();

            // Skip header/note text
            if (raw.Any(c => c >= '가' && c <= '힣')) continue;
            if (raw.Length < 3 || raw.Length > 7) continue;

            // Normalize ICD-10 KCD code: first char is A-Z, remaining are digits (fix common OCR confusions)
            string normalized = NormalizeDiseaseCode(raw);
            if (DiseaseCodeRegex().IsMatch(normalized) && !results.Contains(normalized))
            {
                results.Add(normalized);
            }
        }

        return results;
    }

    private static int? ParseUsagePeriod(OcrLayoutResult layout, string fullText)
    {
        // Primary: assemble all words on the same horizontal band as "교부일로부터" or "사용기간"
        var anchor = layout.Lines
            .SelectMany(l => l.Words)
            .FirstOrDefault(w =>
                NormalizeCompact(w.Text).Contains("일로부터") ||
                NormalizeCompact(w.Text) == "사용기간");

        if (anchor is not null)
        {
            // Allow wider vertical margin (±34px) for pre-printed forms where the number prints slightly above "교부일로부터 ( )일간"
            var bandWords = layout.Lines
                .SelectMany(l => l.Words)
                .Where(w =>
                    Math.Abs(w.CenterY - anchor.CenterY) <= Math.Max(anchor.Height * 2.0, 34) &&
                    w.X >= anchor.X - 10 &&
                    w.X < layout.ImageWidth * 0.55)
                .OrderBy(w => w.X)
                .ToList();

            var bandText = string.Join(" ", bandWords.Select(w => w.Text));
            var bm = UsagePeriodRegex().Match(bandText);
            if (bm.Success && int.TryParse(NormalizeDigitsOnly(bm.Groups[1].Value), out int bDays) && bDays > 0 && bDays <= 365)
            {
                return bDays;
            }

            // Fallback: standalone 1-2 digit number immediately right of 교부일로부터 / (
            var digitWord = bandWords.FirstOrDefault(w =>
                w.X > anchor.Right + 20 &&
                Regex.IsMatch(w.Text.Trim(), @"^\d{1,2}$"));
            if (digitWord is not null && int.TryParse(digitWord.Text.Trim(), out int dVal) && dVal > 0 && dVal <= 90)
            {
                return dVal;
            }
        }

        var m = UsagePeriodRegex().Match(fullText);
        if (m.Success && int.TryParse(NormalizeDigitsOnly(m.Groups[1].Value), out int days) && days > 0 && days <= 365)
        {
            return days;
        }
        return null;
    }

    private sealed record MedicationTableMeta(
        double DoseCenterX,
        double FreqCenterX,
        double DaysCenterX,
        double CodeColLeftX,
        double CodeColRightX,
        double MedianWordHeight,
        double NumRowOffsetY,
        List<double> RowCenterYs);

    private static List<PrescriptionDrugItem> ParseMedicationTable(
        OcrLayoutResult layout,
        double imgW,
        double imgH,
        out MedicationTableMeta? tableMeta)
    {
        tableMeta = null;
        var allWords = layout.Lines.SelectMany(l => l.Words).ToList();

        // 1. Find table header Y and column X anchors
        var headerLine = layout.Lines.FirstOrDefault(l =>
            NormalizeCompact(l.Text).Contains("처방의약품") ||
            NormalizeCompact(l.Text).Contains("의약품의명칭") ||
            (NormalizeCompact(l.Text).Contains("투약량") && NormalizeCompact(l.Text).Contains("투약일")));

        double tableTopY = headerLine is not null ? headerLine.Y + headerLine.Height + 6 : imgH * 0.34;

        // Also check sub-header ("투약량"/"투약", "투여횟수"/"투여횟", "투약일수") which may wrap across 2-3 lines.
        // Allow wider vertical search (up to 68% of height) when headerLine wasn't read (e.g. cropped smartphone photo or faint blue form).
        double hdrMinY = headerLine is not null ? headerLine.Y - 40 : imgH * 0.24;
        double hdrMaxY = headerLine is not null ? headerLine.Y + headerLine.Height + 65 : imgH * 0.68;

        var doseHeader = allWords.FirstOrDefault(w =>
            w.CenterY >= hdrMinY && w.CenterY <= hdrMaxY &&
            w.X >= imgW * 0.38 && w.X <= imgW * 0.56 &&
            (NormalizeCompact(w.Text).Contains("투약량") || NormalizeCompact(w.Text) == "투약" || NormalizeCompact(w.Text) == "1회"));
        var freqHeader = allWords.FirstOrDefault(w =>
            w.CenterY >= hdrMinY && w.CenterY <= hdrMaxY &&
            w.X >= imgW * 0.45 && w.X <= imgW * 0.64 &&
            (NormalizeCompact(w.Text).Contains("투여횟") || NormalizeCompact(w.Text) == "투여" || NormalizeCompact(w.Text).Contains("횟수") || NormalizeCompact(w.Text).StartsWith("1일")));
        var daysHeader = allWords.FirstOrDefault(w =>
            w.CenterY >= hdrMinY && w.CenterY <= hdrMaxY &&
            w.X >= imgW * 0.52 && w.X <= imgW * 0.72 &&
            (NormalizeCompact(w.Text).Contains("투약일") || NormalizeCompact(w.Text).Contains("약일") || NormalizeCompact(w.Text).Contains("일수")));
        var usageHeader = allWords.FirstOrDefault(w =>
            w.CenterY >= hdrMinY && w.CenterY <= hdrMaxY &&
            w.X > imgW * 0.62 &&
            (NormalizeCompact(w.Text) is "용법" or "용" or "법"));

        if (doseHeader is not null) tableTopY = Math.Max(tableTopY, doseHeader.Bottom + 4);
        if (freqHeader is not null) tableTopY = Math.Max(tableTopY, freqHeader.Bottom + 4);
        if (daysHeader is not null) tableTopY = Math.Max(tableTopY, daysHeader.Bottom + 4);

        // Also skip the wrapped "량" / "수" 3rd sub-header line if present immediately below 투약 / 투여횟
        var wrappedSubHdr = allWords.Where(w =>
            w.CenterY > tableTopY - 6 && w.CenterY <= tableTopY + 34 &&
            w.X >= imgW * 0.40 && w.X <= imgW * 0.66 &&
            NormalizeCompact(w.Text) is "량" or "수" or "투약량" or "투여횟수" or "투약일수").ToList();
        if (wrappedSubHdr.Count > 0)
        {
            tableTopY = Math.Max(tableTopY, wrappedSubHdr.Max(w => w.Bottom) + 4);
        }

        // 2. Find table bottom Y ("이하 여백", "주사제", "조제시참고사항", "사용기간", "조제내역")
        var bottomLine = layout.Lines.FirstOrDefault(l =>
            l.CenterY > tableTopY + 10 &&
            (NormalizeCompact(l.Text).Contains("이하여백") ||
             NormalizeCompact(l.Text).Contains("주사제") ||
             NormalizeCompact(l.Text).Contains("조제시참고") ||
             NormalizeCompact(l.Text).Contains("사용기간") ||
             NormalizeCompact(l.Text).Contains("조제내역") ||
             NormalizeCompact(l.Text).Contains("조제기관")));
        double tableBottomY = bottomLine is not null
            ? bottomLine.Y - 4
            : (tableTopY > imgH * 0.45 ? imgH * 0.98 : imgH * 0.80);

        // Column X centers (dynamically anchored to detected header words; handles forms with extra 대체가능 column!)
        double daysCenterX = daysHeader?.CenterX ?? imgW * 0.615;
        double freqCenterX = freqHeader?.CenterX ?? (daysHeader is not null ? daysCenterX - imgW * 0.062 : imgW * 0.555);
        double doseCenterX = doseHeader?.CenterX ?? (freqCenterX - (daysCenterX - freqCenterX));
        double colGap = Math.Max(daysCenterX - freqCenterX, freqCenterX - doseCenterX);
        if (colGap < imgW * 0.04) colGap = imgW * 0.06;

        double drugRightLimitX = doseCenterX - colGap * 0.55;
        double usageLeftLimitX = daysCenterX + colGap * 0.65;

        // Check for optional "대체가능" column right after 총 투약일수 (pushes 용법 column further right)
        var altHeader = allWords.FirstOrDefault(w =>
            w.CenterY >= hdrMinY && w.CenterY <= hdrMaxY &&
            w.X > daysCenterX + 10 && w.X < imgW * 0.72 &&
            (NormalizeCompact(w.Text).Contains("대체") || NormalizeCompact(w.Text).Contains("가능")));
        if (altHeader is not null)
        {
            usageLeftLimitX = Math.Max(usageLeftLimitX, altHeader.Right + 10);
        }
        else if (usageHeader is not null && usageHeader.X > daysCenterX + 20)
        {
            usageLeftLimitX = Math.Min(usageLeftLimitX, (daysCenterX + usageHeader.X) / 2.0);
        }

        // 3. Collect all words in the table body and cluster into visual rows
        var bodyWords = allWords
            .Where(w => w.CenterY >= tableTopY - 8 && w.CenterY <= tableBottomY)
            .OrderBy(w => w.CenterY)
            .ThenBy(w => w.X)
            .ToList();

        if (bodyWords.Count == 0) return [];

        double medianHeight = bodyWords.Select(w => w.Height).OrderBy(h => h).ElementAt(bodyWords.Count / 2);
        double rowTolerance = Math.Clamp(medianHeight * 0.85, 14, 28);
        var rows = ClusterByY(bodyWords, rowTolerance);

        // Self-calibrate the 3 numeric column X-centers (Dose, Freq, Days) directly from the actual numbers
        // found in the table body (X = 40%..68% of page width). Completely immune to extra columns like "대체가능"!
        var numericZoneXs = bodyWords
            .Where(w => w.CenterX >= imgW * 0.40 && w.CenterX <= imgW * 0.68 && !string.IsNullOrEmpty(NormalizeDoseToken(w.Text)))
            .Select(w => w.CenterX)
            .OrderBy(x => x)
            .ToList();

        var xClusters = Cluster1D(numericZoneXs, maxGap: Math.Max(imgW * 0.025, 32))
            .Where(c => c.Count >= 1)
            .Select(c => c.Average())
            .OrderBy(x => x)
            .ToList();

        if (xClusters.Count == 3)
        {
            doseCenterX = xClusters[0];
            freqCenterX = xClusters[1];
            daysCenterX = xClusters[2];
            colGap = Math.Max(daysCenterX - freqCenterX, freqCenterX - doseCenterX);
            drugRightLimitX = doseCenterX - colGap * 0.55;
            usageLeftLimitX = Math.Max(daysCenterX + colGap * 0.60, usageLeftLimitX);
        }
        else if (xClusters.Count == 2 && xClusters[1] - xClusters[0] >= imgW * 0.04 && xClusters[1] - xClusters[0] <= imgW * 0.09)
        {
            // When Dose (e.g. "1" or "0.5") was missed on initial pass, the 2 visible adjacent columns are Freq & Days
            // if they sit right of 49% of page width!
            if (xClusters[0] >= imgW * 0.49)
            {
                freqCenterX = xClusters[0];
                daysCenterX = xClusters[1];
                colGap = daysCenterX - freqCenterX;
                doseCenterX = freqCenterX - colGap;
                drugRightLimitX = doseCenterX - colGap * 0.55;
            }
        }

        var items = new List<PrescriptionDrugItem>();
        var rowYs = new List<double>();
        var observedDoseXs = new List<double>();
        var observedFreqXs = new List<double>();
        var observedDaysXs = new List<double>();
        var observedNumOffsetYs = new List<double>();
        var observedCodeLeftXs = new List<double>();
        var observedCodeRightXs = new List<double>();
        int lineIdx = 1;

        foreach (var row in rows)
        {
            var ordered = row.OrderBy(w => w.X).ToList();
            string rowCompact = NormalizeCompact(string.Concat(ordered.Select(w => w.Text)));

            // Skip header artifacts ("예시(전,간,후)", "이하여백", pure divider lines "======")
            if (string.IsNullOrWhiteSpace(rowCompact)) continue;
            if (rowCompact.Contains("예시") || rowCompact.Contains("이하여백") || rowCompact.Contains("투약량")) continue;
            if (Regex.IsMatch(rowCompact, @"^[=\-_─━\.]+$")) continue;

            var drugColWords = ordered.Where(w => w.CenterX < drugRightLimitX).ToList();
            var numColWords = ordered.Where(w => w.CenterX >= drugRightLimitX && w.CenterX < usageLeftLimitX).ToList();

            if (drugColWords.Count == 0) continue;

            double drugRowY = drugColWords.Average(w => w.CenterY);
            // Filter out tiny pre-printed form hint text ("예시(전,간,후) 시 분복용") sitting above/near Row 1 in the 용법 column
            var usageColWords = ordered
                .Where(w => w.CenterX >= usageLeftLimitX)
                .Where(w =>
                {
                    if (lineIdx == 1 && (w.Height < medianHeight * 0.78 || w.CenterY < drugRowY - medianHeight * 0.35))
                        return false;
                    string compactU = NormalizeCompact(w.Text);
                    if (compactU.Contains("예시") || compactU.Contains("전,간,후") || compactU.Contains("분복용"))
                        return false;
                    return true;
                })
                .ToList();

            string drugColText = string.Join(" ", drugColWords.Select(w => w.Text)).Trim();
            (string code, string cleanName) = ExtractInsuranceCodeAndName(drugColText);

            var firstDrugWord = drugColWords[0];
            observedCodeLeftXs.Add(firstDrugWord.X);
            if (code.Length == 9)
            {
                observedCodeRightXs.Add(firstDrugWord.Right);
            }

            // Parse dose / frequency / days using column proximity
            string singleDose = string.Empty;
            string dailyFreq = string.Empty;
            string totalDays = string.Empty;

            var numericTokens = numColWords
                .Select(w => (Word: w, Val: NormalizeDoseToken(w.Text)))
                .Where(t => !string.IsNullOrEmpty(t.Val))
                .ToList();

            if (numericTokens.Count == 3)
            {
                // Exact 3 numeric columns in left-to-right order -> highest confidence!
                singleDose = numericTokens[0].Val;
                dailyFreq = numericTokens[1].Val;
                totalDays = numericTokens[2].Val;
                observedDoseXs.Add(numericTokens[0].Word.CenterX);
                observedFreqXs.Add(numericTokens[1].Word.CenterX);
                observedDaysXs.Add(numericTokens[2].Word.CenterX);
                observedNumOffsetYs.Add(numericTokens.Average(t => t.Word.CenterY) - drugRowY);
            }
            else
            {
                foreach (var (word, val) in numericTokens)
                {
                    double dDose = Math.Abs(word.CenterX - doseCenterX);
                    double dFreq = Math.Abs(word.CenterX - freqCenterX);
                    double dDays = Math.Abs(word.CenterX - daysCenterX);
                    double maxAllowedDist = colGap * 0.62;

                    if (dDose <= dFreq && dDose <= dDays && dDose <= maxAllowedDist)
                    {
                        if (string.IsNullOrEmpty(singleDose))
                        {
                            singleDose = val;
                            observedDoseXs.Add(word.CenterX);
                            observedNumOffsetYs.Add(word.CenterY - drugRowY);
                        }
                    }
                    else if (dFreq <= dDose && dFreq <= dDays && dFreq <= maxAllowedDist)
                    {
                        if (string.IsNullOrEmpty(dailyFreq))
                        {
                            dailyFreq = val;
                            observedFreqXs.Add(word.CenterX);
                            observedNumOffsetYs.Add(word.CenterY - drugRowY);
                        }
                    }
                    else if (dDays <= maxAllowedDist)
                    {
                        if (string.IsNullOrEmpty(totalDays))
                        {
                            totalDays = val;
                            observedDaysXs.Add(word.CenterX);
                            observedNumOffsetYs.Add(word.CenterY - drugRowY);
                        }
                    }
                }
            }

            // Fallback for narrow-column forms: if SingleDose was empty and the drug name ends with a trailing standalone dose number
            // (e.g. "동광록소프로펜정/1정 1"), promote that trailing token into SingleDose!
            if (string.IsNullOrEmpty(singleDose) &&
                !string.IsNullOrEmpty(dailyFreq) &&
                !string.IsNullOrEmpty(totalDays) &&
                drugColWords.Count >= 2)
            {
                string trailingVal = NormalizeDoseToken(drugColWords[^1].Text);
                if (!string.IsNullOrEmpty(trailingVal) && drugColWords[^1].X >= imgW * 0.38)
                {
                    singleDose = trailingVal;
                    observedDoseXs.Add(drugColWords[^1].CenterX);
                    cleanName = Regex.Replace(cleanName, @"\s+" + Regex.Escape(drugColWords[^1].Text) + @"$", string.Empty).Trim();
                }
            }

            // Keep row if it has a valid 9-digit insurance code OR has a drug name + at least 2 numeric dose fields
            bool hasCode = code.Length == 9;
            int filledNums = (string.IsNullOrEmpty(singleDose) ? 0 : 1) +
                             (string.IsNullOrEmpty(dailyFreq) ? 0 : 1) +
                             (string.IsNullOrEmpty(totalDays) ? 0 : 1);

            if (!hasCode && (cleanName.Length < 2 || filledNums < 2))
                continue;

            items.Add(new PrescriptionDrugItem
            {
                LineIndex = lineIdx++,
                InsuranceCode = code,
                DrugName = cleanName,
                SingleDose = singleDose,
                DailyFrequency = dailyFreq,
                TotalDays = totalDays,
                UsageNote = string.Join(" ", usageColWords.Select(w => w.Text)).Trim()
            });
            rowYs.Add(drugColWords.Average(w => w.CenterY));
        }

        double refinedDaysX = observedDaysXs.Count > 0 ? observedDaysXs.Average() : daysCenterX;
        double refinedFreqX = observedFreqXs.Count > 0 ? observedFreqXs.Average() : freqCenterX;
        // Infer DoseX symmetrically from observed FreqX & DaysX if DoseX was never directly observed (e.g. shifted forms!)
        double refinedDoseX = observedDoseXs.Count > 0
            ? observedDoseXs.Average()
            : (observedFreqXs.Count > 0 && observedDaysXs.Count > 0
                ? refinedFreqX - Math.Abs(refinedDaysX - refinedFreqX)
                : doseCenterX);
        double numOffsetY = observedNumOffsetYs.Count > 0 ? observedNumOffsetYs.Average() : 0.0;
        double codeLeftX = observedCodeLeftXs.Count > 0 ? observedCodeLeftXs.Min() : imgW * 0.03;
        double codeRightX = observedCodeRightXs.Count > 0
            ? Math.Max(observedCodeRightXs.Average(), codeLeftX + (refinedDoseX - codeLeftX) * 0.34)
            : codeLeftX + (refinedDoseX - codeLeftX) * 0.44;

        tableMeta = new MedicationTableMeta(
            refinedDoseX, refinedFreqX, refinedDaysX, codeLeftX, codeRightX, medianHeight, numOffsetY, rowYs);
        return items;
    }

    private static (string Code, string CleanName) ExtractInsuranceCodeAndName(string text)
    {
        // Case 1: Clean 9-digit EDI code anywhere in drug column (usually leading token)
        var exact = Regex.Match(text, @"(?<!\d)(\d{9})(?!\d)");
        if (exact.Success)
        {
            string code = exact.Groups[1].Value;
            string name = text.Remove(exact.Index, exact.Length).Trim(' ', '-', '/', '(', ')', ':');
            return (code, Regex.Replace(name, @"\s+", " ").Trim());
        }

        // Case 2: OCR inserted a space inside the 9-digit code (e.g., "6459 00370") or confused O/l/I
        // or Korean OCR misread adjacent "01" as Hangul "이" (e.g., "67170이32" -> "671700132")!
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 1)
        {
            string rawFirst = tokens[0].Trim('(', ')', '[', ']', '-', ':');
            bool looksLikeCodeToken = rawFirst.Length is >= 7 and <= 11 &&
                rawFirst.Count(char.IsDigit) >= 6 &&
                rawFirst.All(c => char.IsDigit(c) || c is 'O' or 'o' or 'l' or 'I' or '|' or 'S' or 'B' or '이' or 'ㅇ' or 'ㅣ');

            string firstNormalized = looksLikeCodeToken
                ? NormalizeCodeDigitsOnly(rawFirst)
                : NormalizeDigitsOnly(tokens[0]);

            if (firstNormalized.Length == 9 && tokens[0].Length <= 11)
            {
                string rest = string.Join(" ", tokens.Skip(1)).Trim();
                return (firstNormalized, rest);
            }

            if (tokens.Length >= 2)
            {
                string pairRaw = (tokens[0] + tokens[1]).Trim('(', ')', '[', ']');
                if (pairRaw.Count(char.IsDigit) >= 6 &&
                    pairRaw.All(c => char.IsDigit(c) || c is 'O' or 'o' or 'l' or 'I' or '|' or '이' or 'ㅇ' or 'ㅣ'))
                {
                    string pairNorm = NormalizeCodeDigitsOnly(pairRaw);
                    if (pairNorm.Length == 9)
                    {
                        string rest = string.Join(" ", tokens.Skip(2)).Trim();
                        return (pairNorm, rest);
                    }
                }
            }
        }

        // Case 3: 약국·유팜 자체 코드가 앞에 적힌 줄 (예: "A-CL [비급여]크레오신티 외용액 1% 30", 2026-12-11 약사님)
        // 대문자·숫자에 가운데 '-'가 든 코드, 또는 대문자 1~2글자 + 숫자 5~10자리(A06906591). 뒤에는 한글이나 [비급여]가 와야 함.
        var custom = Regex.Match(text, @"^\s*([A-Z0-9]{1,8}(?:-[A-Z0-9]{1,8})+|[A-Z]{1,2}\d{5,10})(?=\s|\[|\(|[가-힣])");
        if (custom.Success && PrescriptionDrugItem.IsValidCustomPharmacyCode(custom.Groups[1].Value))
        {
            string rest = text[(custom.Index + custom.Length)..].Trim(' ', '-', '/', ':');
            if (Regex.IsMatch(rest, "[가-힣]"))
                return (custom.Groups[1].Value, Regex.Replace(rest, @"\s+", " ").Trim());
        }

        return (string.Empty, text);
    }

    private static void PopulateWarnings(PrescriptionData data)
    {
        if (string.IsNullOrEmpty(data.ClinicCode))
            data.Warnings.Add("요양기관기호(8자리)를 인식하지 못했습니다.");
        if (string.IsNullOrEmpty(data.IssueDate))
            data.Warnings.Add("교부일자를 확인해 주세요.");
        if (string.IsNullOrEmpty(data.PatientName))
            data.Warnings.Add("환자 성명을 인식하지 못했습니다.");
        if (string.IsNullOrEmpty(data.RrnFront) || string.IsNullOrEmpty(data.RrnBack))
            data.Warnings.Add("주민등록번호가 가려져 있거나 일부만 인식되었습니다. 직접 확인해 주세요.");
        else if (data.RrnChecksumValid == false)
            data.Warnings.Add("주민등록번호 검증 번호를 확인해 주세요. (2020년 10월 이후 신규 부여 번호는 정상일 수 있음)");

        if (data.Drugs.Count == 0)
        {
            data.Warnings.Add("처방 의약품 목록을 인식하지 못했습니다. 처방전 전체가 선명하게 보이도록 다시 촬영해 주세요.");
        }
        else
        {
            foreach (var d in data.Drugs)
            {
                if (!d.HasValidInputCode)
                    data.Warnings.Add($"{d.LineIndex}번 약품의 보험/등록 코드가 누락되었습니다. (코드 입력 후 [마스터등록] 가능)");
                if (string.IsNullOrEmpty(d.SingleDose) || string.IsNullOrEmpty(d.DailyFrequency) || string.IsNullOrEmpty(d.TotalDays))
                    data.Warnings.Add($"{d.LineIndex}번 약품({d.InsuranceCode})의 투약량/횟수/일수를 확인해 주세요.");
                else if (int.TryParse(d.DailyFrequency, out int f) && f > 6)
                    data.Warnings.Add($"{d.LineIndex}번 약품({d.InsuranceCode})의 1일 투여횟수가 {f}회로 읽혔습니다. 처방전과 비교해 주세요.");
            }
        }
    }

    /// <summary>
    /// Validates pre-Oct-2020 Korean RRN weighted checksum.
    /// </summary>
    public static bool ValidateKoreanRrnChecksum(string front6, string back7)
    {
        if (front6.Length != 6 || back7.Length != 7) return false;
        string all = front6 + back7;
        if (!all.All(char.IsDigit)) return false;

        int[] weights = [2, 3, 4, 5, 6, 7, 8, 9, 2, 3, 4, 5];
        int sum = 0;
        for (int i = 0; i < 12; i++)
            sum += (all[i] - '0') * weights[i];

        int check = (11 - (sum % 11)) % 10;
        return check == (all[12] - '0');
    }

    private static List<List<double>> Cluster1D(List<double> sortedValues, double maxGap)
    {
        var clusters = new List<List<double>>();
        foreach (double v in sortedValues)
        {
            if (clusters.Count == 0 || v - clusters[^1][^1] > maxGap)
                clusters.Add([v]);
            else
                clusters[^1].Add(v);
        }
        return clusters;
    }

    private static List<List<OcrWordBox>> ClusterByY(List<OcrWordBox> words, double tolerance)
    {
        var clusters = new List<List<OcrWordBox>>();
        foreach (var word in words.OrderBy(w => w.CenterY))
        {
            var match = clusters.FirstOrDefault(c => Math.Abs(c.Average(x => x.CenterY) - word.CenterY) <= tolerance);
            if (match is not null)
                match.Add(word);
            else
                clusters.Add([word]);
        }
        return clusters;
    }

    private static string NormalizeCompact(string input) =>
        Regex.Replace(input, @"\s+", string.Empty);

    private static string NormalizeDigitsOnly(string input)
    {
        var chars = input
            .Replace('O', '0').Replace('o', '0')
            .Replace('l', '1').Replace('I', '1').Replace('|', '1')
            .Where(char.IsDigit)
            .ToArray();
        return new string(chars);
    }

    /// <summary>
    /// Digit normalizer specifically for 9-digit HIRA EDI insurance codes:
    /// also recovers Korean OCR's classic "01" -> "이" (ㅇ+ㅣ) confusion.
    /// </summary>
    private static string NormalizeCodeDigitsOnly(string input)
    {
        string replaced = input
            .Replace("이", "01")
            .Replace('ㅇ', '0')
            .Replace('ㅣ', '1')
            .Replace('S', '5')
            .Replace('B', '8');
        return NormalizeDigitsOnly(replaced);
    }

    private static string ExtractFixedDigits(string input, int length)
    {
        var match = Regex.Match(input, @"(?<!\d)([0-9OolI\|]{" + length + @"})(?!\d)");
        if (!match.Success) return string.Empty;
        string norm = NormalizeDigitsOnly(match.Groups[1].Value);
        return norm.Length == length ? norm : string.Empty;
    }

    private static string NormalizeDoseToken(string token)
    {
        string clean = token.Trim()
            .Replace('O', '0').Replace('o', '0')
            .Replace('l', '1').Replace('I', '1').Replace('|', '1')
            .Replace(",", ".");

        if (Regex.IsMatch(clean, @"^\d+(?:\.\d+)?$")) return clean;
        if (Regex.IsMatch(clean, @"^\d+/\d+$")) return clean;
        return string.Empty;
    }

    private static string NormalizeDiseaseCode(string raw)
    {
        if (raw.Length < 3) return raw;
        char first = raw[0] switch
        {
            '5' => 'S',
            '8' => 'B',
            '0' => 'O',
            ']' => 'J', // 윈도 글자 읽기가 J를 ']'로 읽는 경우(가짜 처방전 시험에서 확인)
            _ => raw[0]
        };
        string tail = raw[1..]
            .Replace('O', '0')
            .Replace('I', '1')
            .Replace('L', '1')
            .Replace('S', '5')
            .Replace('B', '8');
        return first + tail;
    }

    [GeneratedRegex(@"요양\s*기관\s*기호\s*[:：]?\s*([0-9OolI]{8})")]
    private static partial Regex ClinicCodeRegex();

    [GeneratedRegex(@"(?<y>20\d{2})\s*년\s*(?<m>\d{1,2})\s*월\s*(?<d>\d{1,2})\s*일[\s\-—–~]*제?\s*(?<no>\d{2,8})\s*호?")]
    private static partial Regex IssueDateAndNoRegex();

    [GeneratedRegex(@"(?<y>20\d{2})\s*[^\d\r\n]{1,3}\s*(?<m>1[0-2]|0?[1-9])\s*[^\d\r\n]{1,3}\s*(?<d>3[01]|[12]\d|0?[1-9])\s*일?(?!\d)")]
    private static partial Regex DateOnlyRegex();

    [GeneratedRegex(@"제\s*(\d{3,8})\s*호")]
    private static partial Regex IssueSerialOnlyRegex();

    [GeneratedRegex(@"(?<!\d)(\d{6})\s*[-–—~]\s*([1-8]\d{6})(?!\d)")]
    private static partial Regex RrnRegex();

    [GeneratedRegex(@"0\d{1,2}\s*[-–]\s*\d{3,4}\s*[-–]\s*\d{4}")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"면허\s*번호\s*제?\s*(\d{3,8})\s*호?")]
    private static partial Regex LicenseNumberRegex();

    [GeneratedRegex(@"^[A-Z]\d{2,4}[A-Z0-9]?$")]
    private static partial Regex DiseaseCodeRegex();

    [GeneratedRegex(@"교부\s*[-–]?\s*일로\s*부터\s*\(?\s*(\d{1,3})\s*\)?\s*일")]
    private static partial Regex UsagePeriodRegex();
}
