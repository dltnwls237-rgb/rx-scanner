using System.Diagnostics;
using System.Text.Json;
using RxScanner.Automation;
using RxScanner.Models;

namespace RxScanner.Services;

/// <summary>
/// Unified 100% offline prescription scan pipeline shared by:
/// - HTTP upload (/api/scan) from the PC dashboard dropzone (localhost only)
/// - Real-time physical scanner folder watcher (ScannerFolderWatcherService)
/// Never transmits any data externally and never logs patient PII.
/// </summary>
public sealed class ScanPipelineService
{
    private readonly ImagePreprocessor _preprocessor;
    private readonly WindowsOcrService _ocr;
    private readonly KordocOcrService _kordocOcr;
    private readonly PrescriptionParser _parser;
    private readonly CaptureStorageService _storage;
    private readonly PrescriptionStampService _stampService;
    private readonly SettingsService _settingsService;
    private readonly DrugMasterService _drugMaster;
    private readonly IEnumerable<IPharmacyAutomator> _automators;
    private readonly ScanEventHub _hub;
    private readonly ILogger<ScanPipelineService> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public ScanPipelineService(
        ImagePreprocessor preprocessor,
        WindowsOcrService ocr,
        KordocOcrService kordocOcr,
        PrescriptionParser parser,
        CaptureStorageService storage,
        PrescriptionStampService stampService,
        SettingsService settingsService,
        DrugMasterService drugMaster,
        IEnumerable<IPharmacyAutomator> automators,
        ScanEventHub hub,
        ILogger<ScanPipelineService> logger)
    {
        _preprocessor = preprocessor;
        _ocr = ocr;
        _kordocOcr = kordocOcr;
        _parser = parser;
        _storage = storage;
        _stampService = stampService;
        _settingsService = settingsService;
        _drugMaster = drugMaster;
        _automators = automators;
        _hub = hub;
        _logger = logger;
    }

    public async Task<ScanResponsePayload> ProcessScanAsync(
        byte[] rawBytes,
        string extension,
        string sourceLabel = "upload",
        CancellationToken ct = default,
        bool? forceAutoInput = null)
    {
        var sw = Stopwatch.StartNew();
        var settings = _settingsService.Get();
        var stages = new List<string>();
        long mark = 0;
        void Stage(string name)
        {
            long now = sw.ElapsedMilliseconds;
            stages.Add($"{name} {now - mark}ms");
            mark = now;
        }

        // 0. 자동 입력을 할 거면 지금 바로 약국 프로그램 창을 띄우고 입력 칸을 미리 준비 (글자 읽기와 동시에)
        bool willAutoInput = forceAutoInput ?? settings.AutoInputOnScan;
        var targetAutomator = _automators.FirstOrDefault(a =>
            a.ProgramId.Equals(settings.TargetProgram, StringComparison.OrdinalIgnoreCase));
        Task prepareTask = willAutoInput && targetAutomator is not null
            ? targetAutomator.PrepareAsync(settings, ct)
            : Task.CompletedTask;

        string ext = string.IsNullOrWhiteSpace(extension) ? ".jpg" : extension;
        if (ImagePreprocessor.IsPdf(rawBytes)) ext = ".pdf";

        bool isCleanScan = sourceLabel.StartsWith("WIA", StringComparison.OrdinalIgnoreCase) ||
                           sourceLabel.Equals("scanner", StringComparison.OrdinalIgnoreCase);

        // 1. Preprocess (+ automatic deskew + blue-form ink separation) & run 100% offline OCR
        // Primary: kordoc PP-OCRv5 Korean (11,945-char Hangul model, KORDOC_OFFLINE=1) when available,
        // with Windows.Media.Ocr automatic fallback & completeness guard so accuracy only ever improves!
        var (preparedPng, blackInkOnlyPng) = await _preprocessor.PrepareForOcrDualAsync(rawBytes, ct, isCleanScan: isCleanScan);
        Stage("사진정리");
        string ocrMode = (settings.OcrEngineMode ?? "auto").Trim().ToLowerInvariant();
        bool useKordoc = ocrMode != "windows" && _kordocOcr.IsAvailable;

        // 1-a. 빠른 길: 윈도 글자 읽기(1초 안)로 먼저 읽고, 약 코드가 모두 약가마스터에 그대로 있고
        //      약 이름까지 맞으면 바로 그 결과로 입력한다. (kordoc은 이 PC에서 한 장에 17~25초 걸림)
        //      하나라도 의심스러우면 예전처럼 kordoc으로 다시 읽는다.
        PrescriptionData? rx = null;
        PrescriptionData? rxWinFirst = null;
        if (useKordoc && ocrMode == "auto")
        {
            try
            {
                var winFirstLayout = await _ocr.RecognizeAsync(preparedPng, ct);
                rxWinFirst = await _parser.ParseAndRefineAsync(winFirstLayout, preparedPng, _preprocessor, _ocr, ct, blackInkOnlyPng);
                if (IsConfidentFastResult(rxWinFirst, _drugMaster, out string why))
                {
                    rx = rxWinFirst;
                    Stage("윈도OCR(빠른길 사용)");
                }
                else
                {
                    Stage($"윈도OCR(빠른길 안 씀: {why})");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                rxWinFirst = null;
                Stage("윈도OCR(빠른길 실패)");
            }
        }

        if (rx is null)
        {
            OcrLayoutResult? kordocLayout = null;
            if (useKordoc)
            {
                kordocLayout = await _kordocOcr.RecognizeAsync(preparedPng, detLongSide: 1280, ct);
                Stage(kordocLayout is null ? "kordoc(실패)" : "kordoc");
            }

            OcrLayoutResult primaryLayout;
            if (kordocLayout is not null && kordocLayout.Lines.Count >= 4)
            {
                primaryLayout = kordocLayout;
            }
            else
            {
                primaryLayout = await _ocr.RecognizeAsync(preparedPng, ct);
                Stage("윈도OCR");
            }

            rx = await _parser.ParseAndRefineAsync(primaryLayout, preparedPng, _preprocessor, _ocr, ct, blackInkOnlyPng);
            Stage("처방해석");

            // If kordoc was used and key fields are still incomplete, cross-check with Windows.Media.Ocr and keep the richer parse
            if (kordocLayout is not null && ReferenceEquals(primaryLayout, kordocLayout) && NeedsCameraFallback(rx))
            {
                var rxWin = rxWinFirst ?? await _parser.ParseAndRefineAsync(
                    await _ocr.RecognizeAsync(preparedPng, ct), preparedPng, _preprocessor, _ocr, ct, blackInkOnlyPng);
                if (ScorePrescriptionCompleteness(rxWin) > ScorePrescriptionCompleteness(rx))
                {
                    rx = rxWin;
                }
                Stage("윈도OCR대조");
            }
        }

        // Fallback pass for camera photos (skipped on PDFs; on physical scans, tries gentle contrast if incomplete)
        if (!ImagePreprocessor.IsPdf(rawBytes) && !isCleanScan && NeedsCameraFallback(rx))
        {
            byte[] gentlePng = await _preprocessor.PrepareGentleGrayscaleAsync(rawBytes, ct);
            var gentleLayout = (useKordoc ? await _kordocOcr.RecognizeAsync(gentlePng, detLongSide: 1280, ct) : null)
                               ?? await _ocr.RecognizeAsync(gentlePng, ct);
            var rx2 = await _parser.ParseAndRefineAsync(gentleLayout, gentlePng, _preprocessor, _ocr, ct, blackInkOnlyPng: null);

            if (ScorePrescriptionCompleteness(rx2) > ScorePrescriptionCompleteness(rx))
            {
                rx = rx2;
            }
            Stage("부드러운재시도");
        }

        // 1.5 Apply pharmacist's local custom drug mappings for uncoded / non-reimbursed drugs (비급여 등)
        ApplyCustomDrugMappings(rx, settings.CustomDrugMappings);

        string dims = ImagePreprocessor.DescribeSourceDimensions(rawBytes);
        rx.SourceResolution = string.IsNullOrEmpty(dims)
            ? sourceLabel
            : sourceLabel == "upload"
                ? dims
                : $"{(sourceLabel == "scanner" ? "스캐너" : sourceLabel)} · {dims}";

        // 1.8 Keep clean original page image in RAM for instant stamped preview & A4 printing
        bool isPdfOrTiff = ImagePreprocessor.IsPdf(rawBytes) ||
                           ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
        byte[] displaySourceBytes = isPdfOrTiff ? preparedPng : rawBytes;
        _stampService.SetLatestScanImage(displaySourceBytes, rx.ScanId);

        // 2. Start archiving original capture (with optional AES-256 encryption) IN PARALLEL
        //    so U Pharm starts typing the patient name immediately.
        //    (Dispensing stamp overlay is applied ONLY on explicit preview/print file upload, never mutating scanned archives.)
        Task archiveTask = Task.Run(async () =>
        {
            try
            {
                var (savedPath, encrypted, encNotice, usedSeqNo) = await _storage.SaveCaptureAsync(
                    rawBytes, ext, rx.ScanId, settings, ct);
                rx.SavedFilePath = savedPath;
                rx.SavedEncrypted = encrypted;
                if (!string.IsNullOrEmpty(encNotice))
                {
                    rx.Warnings.Add(encNotice);
                }

                string today = DateTime.Now.ToString("yyyy-MM-dd");
                if (settings.NextCaptureSequenceNumber.HasValue &&
                    string.Equals(settings.NextCaptureSequenceDate, today, StringComparison.Ordinal))
                {
                    var latest = _settingsService.Get();
                    latest.NextCaptureSequenceDate = today;
                    latest.NextCaptureSequenceNumber = usedSeqNo + 1;
                    _settingsService.Update(latest);
                }
            }
            catch (Exception ex)
            {
                rx.Warnings.Add($"사진 저장 실패: {ex.Message}");
            }
        }, ct);

        // 3. Optional auto-input into U Pharm or PM+20 immediately while archiving runs in background!
        AutomationResult? autoResult = null;
        try { await prepareTask; } catch { }
        Stage("창준비대기");
        if (willAutoInput && rx.Drugs.Count > 0 && targetAutomator is not null)
        {
            autoResult = await targetAutomator.InputPrescriptionAsync(rx, settings, dryRun: false, ct);
            Stage("자동입력");
        }

        await archiveTask;
        Stage("사진보관");

        sw.Stop();
        rx.ProcessingMs = sw.Elapsed.TotalMilliseconds;
        rx.StageTimings = string.Join(" | ", stages);
        Console.WriteLine($"[걸린 시간] 전체 {sw.ElapsedMilliseconds}ms : {rx.StageTimings}");
        try
        {
            // 환자 정보 없이 단계별 시간만 남김 (느릴 때 원인 찾기용)
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "scan-timing.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 전체 {sw.ElapsedMilliseconds}ms : {rx.StageTimings}{Environment.NewLine}");
        }
        catch { }

        // Privacy-safe log (never logs patient name, RRN, filename, or drug list)
        _logger.LogInformation("Scan completed ({Source}): {Summary}", sourceLabel, rx.ToSafeSummary());

        var payload = new ScanResponsePayload
        {
            Prescription = rx,
            Automation = autoResult
        };

        // Broadcast to connected PC dashboards via SSE
        _hub.Publish(JsonSerializer.Serialize(payload, _jsonOptions));

        return payload;
    }

    public static void ApplyCustomDrugMappings(PrescriptionData rx, List<CustomDrugMapping>? mappings)
    {
        if (mappings is null || mappings.Count == 0 || rx.Drugs.Count == 0) return;

        // Sort longest keyword first so more specific entries match before shorter generic keywords
        var ordered = mappings
            .Where(m => !string.IsNullOrWhiteSpace(m.MatchKeyword) && !string.IsNullOrWhiteSpace(m.MappedCode))
            .Select(m => (Mapping: m, NormKey: NormalizeDrugKeyword(m.MatchKeyword)))
            .Where(x => x.NormKey.Length >= 2)
            .OrderByDescending(x => x.NormKey.Length)
            .ToList();

        if (ordered.Count == 0) return;

        foreach (var drug in rx.Drugs)
        {
            if (drug.IsInsuranceCodeValid) continue;

            string normName = NormalizeDrugKeyword(drug.MasterDrugName ?? drug.DrugName);
            if (string.IsNullOrEmpty(normName)) continue;

            var hit = ordered.FirstOrDefault(x => normName.Contains(x.NormKey, StringComparison.OrdinalIgnoreCase));
            if (hit.Mapping is not null)
            {
                drug.InsuranceCode = hit.Mapping.MappedCode.Trim();
                drug.IsCustomMapped = true;
                if (!string.IsNullOrWhiteSpace(hit.Mapping.DisplayName))
                {
                    drug.MasterDrugName = hit.Mapping.DisplayName.Trim();
                }

                // Clear the missing-code warning for this line now that it is resolved
                string missingPrefix = $"{drug.LineIndex}번 약품의 9자리 보험코드가 누락";
                rx.Warnings.RemoveAll(w => w.StartsWith(missingPrefix, StringComparison.Ordinal));
                rx.Warnings.Add($"[등록코드 자동적용] {drug.LineIndex}번 약품 '{hit.Mapping.MatchKeyword}' → {drug.InsuranceCode}");
            }
        }
    }

    private static string NormalizeDrugKeyword(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string cleaned = text
            .Replace("(비급여)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("[비급여]", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("비급여", string.Empty, StringComparison.OrdinalIgnoreCase);

        var chars = cleaned.Where(c => char.IsLetterOrDigit(c)).ToArray();
        return new string(chars).ToLowerInvariant();
    }

    /// <summary>
    /// 윈도 글자 읽기 결과를 kordoc 없이 바로 써도 되는지. 모든 칸이 차 있고, 약마다 청구코드가 약가마스터에
    /// 그대로 있으며(자동 보정 없음) 읽은 약 이름이 그 코드의 이름과 비슷해야 한다.
    /// </summary>
    public static bool IsConfidentFastResult(PrescriptionData rx, DrugMasterService? master, out string reason)
    {
        reason = string.Empty;
        if (NeedsCameraFallback(rx)) { reason = "빈 칸 있음"; return false; }
        if (rx.RrnFront.Length != 6) { reason = "주민번호 앞자리"; return false; }
        if (master is null || master.LoadedCount == 0) { reason = "약가마스터 없음"; return false; }
        if (rx.Warnings.Any(w => w.Contains("약가DB", StringComparison.Ordinal) || w.Contains("약가마스터", StringComparison.Ordinal)))
        {
            reason = "약 코드 보정됨";
            return false;
        }
        foreach (var d in rx.Drugs)
        {
            double sim = master.NameSimilarityToCode(d.InsuranceCode, d.DrugName);
            if (sim < 0) { reason = $"{d.LineIndex}번 코드 마스터에 없음"; return false; }
            if (sim < 0.5) { reason = $"{d.LineIndex}번 이름-코드 불일치"; return false; }
        }
        return true;
    }

    public static bool NeedsCameraFallback(PrescriptionData rx)
    {
        if (rx.Drugs.Count == 0) return true;
        if (rx.Drugs.Any(d => !d.IsInsuranceCodeValid || string.IsNullOrEmpty(d.SingleDose) || string.IsNullOrEmpty(d.DailyFrequency) || string.IsNullOrEmpty(d.TotalDays)))
            return true;
        if (string.IsNullOrEmpty(rx.PatientName) || rx.ClinicCode.Length != 8 || string.IsNullOrEmpty(rx.IssueDate))
            return true;
        if (string.IsNullOrEmpty(rx.DoctorLicenseNumber) || rx.DiseaseCodes.Count == 0)
            return true;
        return false;
    }

    public static int ScorePrescriptionCompleteness(PrescriptionData rx)
    {
        int score = 0;
        score += rx.Drugs.Count * 3;
        score += rx.Drugs.Count(d => d.IsInsuranceCodeValid) * 10;
        score += rx.Drugs.Count(d => !string.IsNullOrEmpty(d.SingleDose) && !string.IsNullOrEmpty(d.DailyFrequency) && !string.IsNullOrEmpty(d.TotalDays)) * 5;
        if (rx.ClinicCode.Length == 8) score += 6;
        if (!string.IsNullOrEmpty(rx.IssueDate)) score += 4;
        if (!string.IsNullOrEmpty(rx.IssueNumber)) score += 4;
        if (!string.IsNullOrEmpty(rx.PatientName)) score += 5;
        if (rx.RrnFront.Length == 6) score += 4;
        if (!string.IsNullOrEmpty(rx.DoctorName)) score += 3;
        if (!string.IsNullOrEmpty(rx.DoctorLicenseNumber)) score += 3;
        if (rx.DiseaseCodes.Count > 0) score += 3;
        if (rx.UsagePeriodDays.HasValue) score += 2;
        return score;
    }
}
