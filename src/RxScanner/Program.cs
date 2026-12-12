using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using RxScanner.Automation;
using RxScanner.Models;
using RxScanner.Services;

// Optional offline CLI scanner diagnostic (--list-scanners)
if (args.Length >= 1 && args[0] == "--list-scanners")
{
    var wiaDiag = new WiaScannerService();
    var devs = await wiaDiag.ListScannersAsync();
    Console.WriteLine($"Detected Scanners: {devs.Count}");
    foreach (var d in devs) Console.WriteLine($"  - [{d.Manufacturer}] {d.Name}");
    return 0;
}

// Optional offline CLI verification mode (--check-file <path>): prints ONLY PII-free accuracy metrics.
if (args.Length >= 2 && args[0] == "--check-file")
{
    string targetPath = args[1];
    if (!File.Exists(targetPath))
    {
        Console.Error.WriteLine($"File not found: {targetPath}");
        return 2;
    }

    var swCli = Stopwatch.StartNew();
    byte[] raw = await File.ReadAllBytesAsync(targetPath);
    var prep = new ImagePreprocessor();
    var ocr = new WindowsOcrService();
    var parser = new PrescriptionParser();

    var (png, blackOnlyPng) = await prep.PrepareForOcrDualAsync(raw);
    var layout = await ocr.RecognizeAsync(png);
    var rx = await parser.ParseAndRefineAsync(layout, png, prep, ocr, default, blackOnlyPng);
    bool usedGentleFallback = false;

    if (!ImagePreprocessor.IsPdf(raw) && ScanPipelineService.NeedsCameraFallback(rx))
    {
        byte[] gentlePng = await prep.PrepareGentleGrayscaleAsync(raw);
        var gentleLayout = await ocr.RecognizeAsync(gentlePng);
        // Pass blackInkOnlyPng: null so fallback is 100% pure grayscale (immune to cool LED lighting tints!)
        var rx2 = await parser.ParseAndRefineAsync(gentleLayout, gentlePng, prep, ocr, default, blackInkOnlyPng: null);

        if (ScanPipelineService.ScorePrescriptionCompleteness(rx2) > ScanPipelineService.ScorePrescriptionCompleteness(rx))
        {
            rx = rx2;
            layout = gentleLayout;
            usedGentleFallback = true;
        }
    }
    swCli.Stop();

    Console.WriteLine("=== RxScanner Offline Verification (PII-Redacted) ===");
    Console.WriteLine($"OCR Engine      : Windows.Media.Ocr ({ocr.LanguageTag})");
    Console.WriteLine($"Image Size      : {layout.ImageWidth}x{layout.ImageHeight}, Lines={layout.Lines.Count}, TextAngle={layout.TextAngle:F2}deg, GentleFallback={usedGentleFallback}");
    Console.WriteLine($"Elapsed         : {swCli.ElapsedMilliseconds} ms");
    Console.WriteLine($"InsuranceType   : {rx.InsuranceType}");
    Console.WriteLine($"IssueDate       : {rx.IssueDate}");
    Console.WriteLine($"IssueNumberLen  : {rx.IssueNumber.Length}");
    Console.WriteLine($"ClinicCodeValid : {rx.ClinicCode.Length == 8 && rx.ClinicCode.All(char.IsDigit)} (len={rx.ClinicCode.Length})");
    Console.WriteLine($"ClinicNameFound : {!string.IsNullOrEmpty(rx.ClinicName)}");
    Console.WriteLine($"PatientNameLen  : {rx.PatientName.Length}");
    Console.WriteLine($"RrnFrontFound   : {rx.RrnFront.Length == 6}, RrnBackFound={rx.RrnBack.Length == 7}");
    Console.WriteLine($"DoctorNameFound : {!string.IsNullOrEmpty(rx.DoctorName)}, LicenseLen={rx.DoctorLicenseNumber.Length}");
    Console.WriteLine($"DiseaseCodesCnt : {rx.DiseaseCodes.Count} ({string.Join(", ", rx.DiseaseCodes.Select(c => c[0] + "***"))})");
    Console.WriteLine($"UsagePeriodDays : {rx.UsagePeriodDays}");
    Console.WriteLine($"DrugsDetected   : {rx.Drugs.Count}");
    foreach (var d in rx.Drugs)
    {
        Console.WriteLine($"  - Row {d.LineIndex}: 9DigitCodeValid={d.IsInsuranceCodeValid} (len={d.InsuranceCode.Length}), Dose='{d.SingleDose}', Freq='{d.DailyFrequency}', Days='{d.TotalDays}', HasName={!string.IsNullOrEmpty(d.DrugName)}");
    }
    Console.WriteLine($"Warnings ({rx.Warnings.Count})    : {string.Join(" | ", rx.Warnings)}");
    if (args.Contains("--layout-mask"))
    {
        Console.WriteLine("--- Masked Layout (Form labels & short digits only, PII redacted) ---");
        string[] safeLabels = ["처방전", "의료보험", "의료보호", "산재보험", "자동차보험", "기타", "요양기관기호",
            "교부번호", "성명", "성", "명", "주민등록번호", "명칭", "전화번호", "팩스번호", "질병", "분류", "기호",
            "질병분류기호", "처방", "의료인의", "면허종별", "면허번호", "의사", "처방의약품의", "투약량", "투여횟수",
            "투약일수", "용법", "사용기간", "교부일로부터", "일간", "이하여백", "이하", "여백", "제", "호", "년", "월", "일"];
        foreach (var line in layout.Lines)
        {
            var maskedWords = line.Words.Select(w =>
            {
                string t = w.Text;
                if (safeLabels.Any(l => t.Contains(l)) || t.Length <= 2 && t.All(c => char.IsAsciiLetterOrDigit(c) || c is '(' or ')' or '-' or '/' or '.'))
                    return $"{t}@({w.X:F0},{w.Y:F0})";
                if (t.All(char.IsDigit))
                    return $"[D:{t.Length}]@({w.X:F0},{w.Y:F0})";
                return $"[TXT:{t.Length}]@({w.X:F0},{w.Y:F0})";
            });
            Console.WriteLine($"Y={line.CenterY:F0}: " + string.Join(" ", maskedWords));
        }
    }
    return 0;
}

// Enable Per-Monitor DPI awareness so UI Automation bounds & Win32 mouse clicks align 1:1 on 125%/150% displays
Win32InputHelper.EnablePerMonitorDpiAwareness();

string contentRoot = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
    ? AppContext.BaseDirectory
    : Directory.GetCurrentDirectory();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot,
    WebRootPath = Path.Combine(contentRoot, "wwwroot")
});

var settingsService = new SettingsService();
var initialSettings = settingsService.Get();

var drugMasterService = new DrugMasterService();

// 약가마스터 CSV를 정하지 않았으면, 저장소 data\ 폴더에 들어 있는 심평원 약가마스터를 이 PC용 사본(local_data\)으로 복사해 씀.
// (약품 직접 등록이 CSV에 쓰기 때문에 저장소 파일을 직접 고치지 않음 → '새 버전 받기'가 꼬이지 않게)
if (string.IsNullOrWhiteSpace(initialSettings.DrugMasterCsvPath))
{
    string? copied = BundledDrugMaster.CopyNewestToLocal(AppContext.BaseDirectory);
    if (copied is not null)
    {
        initialSettings.DrugMasterCsvPath = copied;
        initialSettings = settingsService.Update(initialSettings);
    }
}

if (!string.IsNullOrWhiteSpace(initialSettings.DrugMasterCsvPath))
{
    drugMasterService.LoadFromCsv(initialSettings.DrugMasterCsvPath);
}

builder.WebHost.ConfigureKestrel(kestrel =>
{
    // PC dashboard ONLY on loopback (localhost). Nothing is exposed to the pharmacy Wi-Fi / LAN.
    kestrel.Listen(IPAddress.Loopback, initialSettings.HttpPort);
    try
    {
        kestrel.Listen(IPAddress.IPv6Loopback, initialSettings.HttpPort);
    }
    catch
    {
        // IPv6 disabled on some Windows PCs
    }
});

builder.Services.AddSingleton(settingsService);
builder.Services.AddSingleton(drugMasterService);
builder.Services.AddSingleton<ImagePreprocessor>();
builder.Services.AddSingleton<WindowsOcrService>();
builder.Services.AddSingleton<KordocOcrService>();
builder.Services.AddSingleton<PrescriptionParser>();
builder.Services.AddSingleton<CaptureStorageService>();
builder.Services.AddSingleton<PrescriptionStampService>();
builder.Services.AddSingleton<WindowInspector>();
builder.Services.AddSingleton<UPharmAutomator>();
builder.Services.AddSingleton<IPharmacyAutomator>(sp => sp.GetRequiredService<UPharmAutomator>());
builder.Services.AddSingleton<IPharmacyAutomator, PmPlus20Automator>();
builder.Services.AddSingleton<ScanEventHub>();
builder.Services.AddSingleton<BarcodeProductIndex>();
builder.Services.AddSingleton(sp => new RxMatchService(sp.GetRequiredService<BarcodeProductIndex>()));
builder.Services.AddSingleton<BarcodeWatchService>();
builder.Services.AddSingleton<LabelPrintService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BarcodeWatchService>());
builder.Services.AddSingleton<ScanPipelineService>();
builder.Services.AddSingleton<WiaScannerService>();
builder.Services.AddSingleton<ScannerFolderWatcherService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ScannerFolderWatcherService>());

var app = builder.Build();

// Local-only guard:
// 1) Host header must be localhost/127.0.0.1/[::1] (blocks DNS-rebinding attacks from malicious websites).
// 2) State-changing requests carrying a foreign Origin are rejected (blocks cross-site form posts / CSRF).
app.Use(async (ctx, next) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    string host = ctx.Request.Host.Host ?? string.Empty;
    if (!LocalOnlyGuard.IsLocalHostName(host))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
    {
        string origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !LocalOnlyGuard.IsLocalOrigin(origin))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // Prevent the browser from caching stale app.js after updates
        ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    }
});

// Status + Scanner Watcher status (100% offline)
app.MapGet("/api/status", (
    SettingsService settingsSvc,
    WindowsOcrService ocrSvc,
    KordocOcrService kordocOcr,
    DrugMasterService drugMaster,
    CaptureStorageService storage,
    PrescriptionStampService stampSvc,
    ScannerFolderWatcherService scannerWatcher) =>
{
    var s = settingsSvc.Get();
    var seq = storage.PeekNextSequence(s);
    kordocOcr.RefreshAvailability();
    bool kordocActive = !string.Equals(s.OcrEngineMode, "windows", StringComparison.OrdinalIgnoreCase) && kordocOcr.IsAvailable;
    string activeOcrLabel = kordocActive
        ? "kordoc PP-OCRv5 Korean (오프라인)"
        : $"Windows.Media.Ocr ({ocrSvc.LanguageTag})";

    return Results.Ok(new
    {
        offlineOnly = true,
        ocrEngine = activeOcrLabel,
        ocrEngineMode = s.OcrEngineMode,
        kordocAvailable = kordocOcr.IsAvailable,
        kordocStatus = kordocOcr.StatusDescription,
        targetProgram = s.TargetProgram,
        autoInputOnScan = s.AutoInputOnScan,
        drugMasterCount = drugMaster.LoadedCount,
        drugMasterInfo = drugMaster.LastLoadInfo,
        scannerWatch = scannerWatcher.GetStatus(),
        archiveNext = new
        {
            nextNumber = seq.NextNumber,
            todayFolder = seq.TodayFolder,
            previewFileName = seq.PreviewFileName,
            willEncrypt = seq.WillEncrypt,
            missingPassphrase = seq.MissingPassphrase,
            hasCustomStart = s.NextCaptureSequenceNumber.HasValue && s.NextCaptureSequenceDate == seq.TodayFolder
        },
        stamp = new
        {
            hasStamp = stampSvc.HasStamp,
            hasLatestScan = stampSvc.HasLatestScan,
            latestScanId = stampSvc.LatestScanId,
            enabled = s.StampEnabled,
            stampOnArchive = s.StampOnArchive
        },
        dashboardUrl = $"http://localhost:{s.HttpPort}"
    });
});

app.MapGet("/api/settings", (SettingsService settingsSvc, CaptureStorageService storage, PrescriptionStampService stampSvc) =>
{
    var s = settingsSvc.Get();
    var seq = storage.PeekNextSequence(s);
    // Never expose raw passphrase back in plain text if already set
    return Results.Ok(new
    {
        s.TargetProgram,
        s.OcrEngineMode,
        s.AutoInputOnScan,
        s.NeverAutoSave,
        s.CaptureSaveFolder,
        s.WiaScannerDeviceId,
        s.ScannerDpi,
        s.ScannerColorMode,
        s.ScannerSource,
        s.EnableScannerWatch,
        s.ScannerWatchFolder,
        s.DeleteProcessedScannerFiles,
        s.EncryptSavedImages,
        hasEncryptionPassphrase = !string.IsNullOrWhiteSpace(s.EncryptionPassphrase),
        nextCaptureSequenceNumber = seq.NextNumber,
        nextCapturePreviewFile = seq.PreviewFileName,
        s.StampEnabled,
        s.StampOnArchive,
        s.StampXPercent,
        s.StampYPercent,
        s.StampWidthPercent,
        s.StampDateYPercent,
        s.StampDateColorMode,
        hasStampImage = stampSvc.HasStamp,
        s.DrugMasterCsvPath,
        s.KeystrokeDelayMs,
        s.HttpPort,
        s.UPharmControlMap,
        s.PmPlus20ControlMap
    });
});

app.MapPost("/api/settings", (
    SettingsUpdateRequest req,
    SettingsService settingsSvc,
    DrugMasterService drugMaster,
    CaptureStorageService storage,
    ScannerFolderWatcherService scannerWatcher) =>
{
    var current = settingsSvc.Get();
    current.TargetProgram = req.TargetProgram ?? current.TargetProgram;
    if (!string.IsNullOrWhiteSpace(req.OcrEngineMode)) current.OcrEngineMode = req.OcrEngineMode.Trim().ToLowerInvariant();
    if (req.AutoInputOnScan.HasValue) current.AutoInputOnScan = req.AutoInputOnScan.Value;
    if (req.CaptureSaveFolder is not null) current.CaptureSaveFolder = req.CaptureSaveFolder.Trim().Trim('"');
    if (req.WiaScannerDeviceId is not null) current.WiaScannerDeviceId = req.WiaScannerDeviceId.Trim();
    if (req.ScannerDpi.HasValue) current.ScannerDpi = Math.Clamp(req.ScannerDpi.Value, 100, 1200);
    if (!string.IsNullOrWhiteSpace(req.ScannerColorMode)) current.ScannerColorMode = req.ScannerColorMode.Trim().ToLowerInvariant();
    if (!string.IsNullOrWhiteSpace(req.ScannerSource)) current.ScannerSource = req.ScannerSource.Trim().ToLowerInvariant();
    if (req.EnableScannerWatch.HasValue) current.EnableScannerWatch = req.EnableScannerWatch.Value;
    if (req.ScannerWatchFolder is not null) current.ScannerWatchFolder = req.ScannerWatchFolder.Trim().Trim('"');
    if (req.DeleteProcessedScannerFiles.HasValue) current.DeleteProcessedScannerFiles = req.DeleteProcessedScannerFiles.Value;
    if (req.EncryptSavedImages.HasValue) current.EncryptSavedImages = req.EncryptSavedImages.Value;
    if (!string.IsNullOrEmpty(req.EncryptionPassphrase)) current.EncryptionPassphrase = req.EncryptionPassphrase;
    if (req.StampEnabled.HasValue) current.StampEnabled = req.StampEnabled.Value;
    if (req.StampOnArchive.HasValue) current.StampOnArchive = req.StampOnArchive.Value;
    if (req.StampXPercent.HasValue) current.StampXPercent = Math.Clamp(req.StampXPercent.Value, 0.0, 100.0);
    if (req.StampYPercent.HasValue) current.StampYPercent = Math.Clamp(req.StampYPercent.Value, 0.0, 100.0);
    if (req.StampWidthPercent.HasValue) current.StampWidthPercent = Math.Clamp(req.StampWidthPercent.Value, 6.0, 60.0);
    if (req.StampDateYPercent.HasValue) current.StampDateYPercent = Math.Clamp(req.StampDateYPercent.Value, 10.0, 90.0);
    if (!string.IsNullOrWhiteSpace(req.StampDateColorMode)) current.StampDateColorMode = req.StampDateColorMode.Trim().ToLowerInvariant();
    if (req.DrugMasterCsvPath is not null) current.DrugMasterCsvPath = req.DrugMasterCsvPath.Trim().Trim('"');
    if (req.KeystrokeDelayMs.HasValue) current.KeystrokeDelayMs = req.KeystrokeDelayMs.Value;
    if (req.UPharmControlMap is not null) current.UPharmControlMap = req.UPharmControlMap;
    if (req.PmPlus20ControlMap is not null) current.PmPlus20ControlMap = req.PmPlus20ControlMap;

    var saved = settingsSvc.Update(current);
    int loadedDrugs = drugMaster.LoadFromCsv(saved.DrugMasterCsvPath);
    scannerWatcher.ReloadFromSettings();
    var seq = storage.PeekNextSequence(saved);

    return Results.Ok(new
    {
        saved = true,
        targetProgram = saved.TargetProgram,
        autoInputOnScan = saved.AutoInputOnScan,
        encryptSavedImages = saved.EncryptSavedImages,
        hasEncryptionPassphrase = !string.IsNullOrWhiteSpace(saved.EncryptionPassphrase),
        archiveNext = new
        {
            nextNumber = seq.NextNumber,
            todayFolder = seq.TodayFolder,
            previewFileName = seq.PreviewFileName,
            willEncrypt = seq.WillEncrypt,
            missingPassphrase = seq.MissingPassphrase
        },
        drugMasterCount = loadedDrugs,
        drugMasterInfo = drugMaster.LastLoadInfo,
        scannerWatch = scannerWatcher.GetStatus()
    });
});

// Set or reset pharmacist-chosen starting sequence number for today's archived prescriptions (loopback only)
app.MapPost("/api/archive/next-number", (
    HttpContext ctx,
    NextSequenceRequest req,
    SettingsService settingsSvc,
    CaptureStorageService storage) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    var current = settingsSvc.Get();
    string today = DateTime.Now.ToString("yyyy-MM-dd");
    if (req.NextNumber is int n && n >= 1)
    {
        current.NextCaptureSequenceDate = today;
        current.NextCaptureSequenceNumber = Math.Min(n, 999999);
    }
    else
    {
        current.NextCaptureSequenceDate = string.Empty;
        current.NextCaptureSequenceNumber = null;
    }

    var saved = settingsSvc.Update(current);
    var seq = storage.PeekNextSequence(saved);
    return Results.Ok(new
    {
        saved = true,
        nextNumber = seq.NextNumber,
        todayFolder = seq.TodayFolder,
        previewFileName = seq.PreviewFileName,
        willEncrypt = seq.WillEncrypt,
        missingPassphrase = seq.MissingPassphrase,
        hasCustomStart = saved.NextCaptureSequenceNumber.HasValue && saved.NextCaptureSequenceDate == today
    });
});

// Upload pharmacy dispensing stamp image (JPG/PNG) stored locally ONLY (local_stamp.png, gitignored)
app.MapPost("/api/stamp/upload", async (
    HttpContext ctx,
    PrescriptionStampService stampSvc,
    SettingsService settingsSvc,
    CancellationToken ct) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    if (!ctx.Request.HasFormContentType)
        return Results.BadRequest(new { error = "도장 이미지 파일(JPG/PNG)을 선택해 주세요." });

    var form = await ctx.Request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "선택된 이미지 파일이 없습니다." });

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);

    var outcome = stampSvc.SaveUploadedStamp(ms.ToArray());
    if (!outcome.Success)
        return Results.BadRequest(new { error = outcome.Message });

    // Enable stamp automatically upon upload
    var s = settingsSvc.Get();
    s.StampEnabled = true;
    settingsSvc.Update(s);

    return Results.Ok(new
    {
        saved = true,
        message = outcome.Message,
        width = outcome.Width,
        height = outcome.Height
    });
});

app.MapDelete("/api/stamp", (HttpContext ctx, PrescriptionStampService stampSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    stampSvc.DeleteStamp();
    return Results.Ok(new { deleted = true });
});

app.MapGet("/api/stamp/preview", (
    HttpContext ctx,
    SettingsService settingsSvc,
    PrescriptionStampService stampSvc,
    string? date,
    double? dateY,
    string? color) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    var s = settingsSvc.Get();
    if (dateY.HasValue) s.StampDateYPercent = Math.Clamp(dateY.Value, 10.0, 90.0);
    if (!string.IsNullOrWhiteSpace(color)) s.StampDateColorMode = color;

    byte[]? png = stampSvc.RenderStampOnlyPreviewPng(s, date);
    if (png is null) return Results.NotFound(new { error = "등록된 도장 이미지가 없습니다." });
    return Results.File(png, "image/png");
});

app.MapGet("/api/preview/current", (
    HttpContext ctx,
    SettingsService settingsSvc,
    PrescriptionStampService stampSvc,
    bool? stamped,
    double? x,
    double? y,
    double? w,
    double? dateY,
    string? date,
    string? color) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    byte[]? raw = stampSvc.GetLatestScanImageBytes();
    if (raw is null || raw.Length == 0)
        return Results.NotFound(new { error = "미리보기할 스캔 처방전이 없습니다. 먼저 처방전을 스캔하거나 파일을 올려 주세요." });

    var s = settingsSvc.Get();
    if (stamped.HasValue) s.StampEnabled = stamped.Value;
    if (x.HasValue) s.StampXPercent = Math.Clamp(x.Value, 0.0, 100.0);
    if (y.HasValue) s.StampYPercent = Math.Clamp(y.Value, 0.0, 100.0);
    if (w.HasValue) s.StampWidthPercent = Math.Clamp(w.Value, 6.0, 60.0);
    if (dateY.HasValue) s.StampDateYPercent = Math.Clamp(dateY.Value, 10.0, 90.0);
    if (!string.IsNullOrWhiteSpace(color)) s.StampDateColorMode = color;

    byte[]? composed = stampSvc.CompositeStampOnPrescription(raw, s, date, asPng: false);
    if (composed is null)
        return Results.BadRequest(new { error = "미리보기 이미지를 생성하지 못했습니다." });

    return Results.File(composed, "image/jpeg");
});

// Upload a prescription file (JPG/PNG/PDF/TIFF or encrypted .rxenc) purely for stamp preview & printing (no OCR/auto-input)
app.MapPost("/api/preview/upload", async (
    HttpContext ctx,
    SettingsService settingsSvc,
    ImagePreprocessor preprocessor,
    PrescriptionStampService stampSvc,
    CancellationToken ct) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    if (!ctx.Request.HasFormContentType)
        return Results.BadRequest(new { error = "업로드할 처방전 파일을 선택해 주세요." });

    var form = await ctx.Request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "선택된 처방전 파일이 없습니다." });

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    byte[] rawBytes = ms.ToArray();

    if (file.FileName.EndsWith(".rxenc", StringComparison.OrdinalIgnoreCase))
    {
        string pw = settingsSvc.Get().EncryptionPassphrase;
        if (string.IsNullOrWhiteSpace(pw))
            return Results.BadRequest(new { error = "암호화 파일(.rxenc)을 열려면 먼저 설정에 암호화 비밀번호가 저장되어 있어야 합니다." });
        try
        {
            rawBytes = CaptureStorageService.DecryptAesGcm(rawBytes, pw);
        }
        catch
        {
            return Results.BadRequest(new { error = "암호화 파일(.rxenc) 복호화에 실패했습니다. 비밀번호를 확인해 주세요." });
        }
    }

    try
    {
        byte[] previewBytes = await preprocessor.RenderColorPreviewBytesAsync(rawBytes, ct);
        stampSvc.SetLatestScanImage(previewBytes, "preview-" + Guid.NewGuid().ToString("N")[..6]);
        return Results.Ok(new { uploaded = true, message = "처방전 불러오기 완료 — [처방전 미리보기] 또는 [처방전 출력]을 눌러 주세요." });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"지원하지 않는 파일이거나 읽기에 실패했습니다: {ex.Message}" });
    }
});

app.MapPost("/api/preview/clear", (HttpContext ctx, PrescriptionStampService stampSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    stampSvc.ClearLatestScan();
    return Results.Ok(new { cleared = true });
});

// Universal WIA scanner device list (auto-detects Epson, Canon, HP, Brother, Samsung, Fujitsu fi, etc.)
app.MapGet("/api/scanner/devices", async (WiaScannerService wia, CancellationToken ct) =>
{
    var devices = await wia.ListScannersAsync(ct);
    return Results.Ok(new { devices });
});

// 1-click direct WIA scan -> offline OCR -> numbered date-folder encrypted archive -> optional pharmacy auto-input
app.MapPost("/api/scanner/acquire", async (
    HttpContext ctx,
    WiaAcquireRequest? req,
    WiaScannerService wia,
    SettingsService settingsSvc,
    ScanPipelineService pipeline,
    CancellationToken ct) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    var s = settingsSvc.Get();
    string? devId = string.IsNullOrWhiteSpace(req?.DeviceId) ? s.WiaScannerDeviceId : req.DeviceId;
    int dpi = req?.Dpi ?? s.ScannerDpi;
    string color = string.IsNullOrWhiteSpace(req?.ColorMode) ? s.ScannerColorMode : req.ColorMode;
    string source = string.IsNullOrWhiteSpace(req?.SourceMode) ? s.ScannerSource : req.SourceMode;

    // Persist chosen scanner preferences locally so they stick next time
    if (req is not null)
    {
        s.WiaScannerDeviceId = devId ?? string.Empty;
        s.ScannerDpi = Math.Clamp(dpi, 100, 1200);
        s.ScannerColorMode = color;
        s.ScannerSource = source;
        settingsSvc.Update(s);
    }

    try
    {
        var scanned = await wia.ScanSinglePageAsync(devId, dpi, color, source, ct);
        string tag = $"WIA {scanned.Dpi}DPI/{scanned.UsedSource}";
        bool? forceAuto = req?.AutoInput == true ? true : null;
        var payload = await pipeline.ProcessScanAsync(scanned.ImageBytes, scanned.Extension, sourceLabel: tag, ct, forceAutoInput: forceAuto);
        return Results.Ok(payload);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Local offline viewer/decryptor for AES-256-GCM .rxenc archived prescription files (loopback only)
app.MapPost("/api/archive/decrypt", async (
    HttpContext ctx,
    SettingsService settingsSvc,
    CancellationToken ct) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    if (!ctx.Request.HasFormContentType)
        return Results.BadRequest(new { error = "암호화 파일(.rxenc)을 선택해 주세요." });

    var form = await ctx.Request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "선택된 파일이 없습니다." });

    string passphrase = form["passphrase"].ToString();
    if (string.IsNullOrWhiteSpace(passphrase))
        passphrase = settingsSvc.Get().EncryptionPassphrase;

    if (string.IsNullOrWhiteSpace(passphrase))
        return Results.BadRequest(new { error = "복호화 비밀번호를 입력하거나 설정에 저장해 주세요." });

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);

    try
    {
        byte[] plain = CaptureStorageService.DecryptAesGcm(ms.ToArray(), passphrase);
        string origName = file.FileName.EndsWith(".rxenc", StringComparison.OrdinalIgnoreCase)
            ? file.FileName[..^6]
            : file.FileName;
        string ext = Path.GetExtension(origName).ToLowerInvariant();
        string contentType = ext switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            _ => "image/jpeg"
        };
        return Results.File(plain, contentType, origName);
    }
    catch
    {
        return Results.BadRequest(new { error = "복호화 실패: 비밀번호가 틀리거나 유효한 .rxenc 파일이 아닙니다." });
    }
});

// List pharmacist-registered drugs saved in the HIRA Drug Master CSV
app.MapGet("/api/drug-master/custom", (SettingsService settingsSvc) =>
{
    var list = settingsSvc.Get().CustomDrugMappings;
    return Results.Ok(new { items = list });
});

// Register/update an uncoded or non-reimbursed drug DIRECTLY into the configured HIRA Drug Master CSV (loopback only)
app.MapPost("/api/drug-master/register", (
    HttpContext ctx,
    DrugMasterRegisterRequest req,
    DrugMasterService drugMaster,
    SettingsService settingsSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    var outcome = drugMaster.UpsertDrugToMasterCsv(req.DrugName, req.Code);
    if (!outcome.Success)
        return Results.BadRequest(new { error = outcome.Message });

    // Keep a local visible index of pharmacist-registered master entries (gitignored local_settings.json)
    var s = settingsSvc.Get();
    var existing = s.CustomDrugMappings.FirstOrDefault(m =>
        m.MatchKeyword.Equals(outcome.DrugName, StringComparison.OrdinalIgnoreCase));
    if (existing is not null)
    {
        existing.MappedCode = outcome.Code;
    }
    else
    {
        s.CustomDrugMappings.Add(new CustomDrugMapping
        {
            MatchKeyword = outcome.DrugName,
            MappedCode = outcome.Code
        });
    }
    var saved = settingsSvc.Update(s);

    return Results.Ok(new
    {
        saved = true,
        drugName = outcome.DrugName,
        code = outcome.Code,
        action = outcome.Action,
        message = outcome.Message,
        drugMasterCount = outcome.TotalLoadedCount,
        drugMasterInfo = outcome.LoadInfo,
        items = saved.CustomDrugMappings
    });
});

app.MapDelete("/api/drug-master/custom", (
    HttpContext ctx,
    string drugName,
    string? code,
    DrugMasterService drugMaster,
    SettingsService settingsSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    var outcome = drugMaster.RemoveDrugFromMasterCsv(drugName, code);
    if (!outcome.Success)
        return Results.BadRequest(new { error = outcome.Message });

    var s = settingsSvc.Get();
    s.CustomDrugMappings.RemoveAll(m => m.MatchKeyword.Equals(drugName.Trim(), StringComparison.OrdinalIgnoreCase));
    var saved = settingsSvc.Update(s);

    return Results.Ok(new
    {
        deleted = true,
        drugMasterCount = outcome.TotalLoadedCount,
        drugMasterInfo = outcome.LoadInfo,
        items = saved.CustomDrugMappings
    });
});

// Opens the configured scanner inbox folder in Windows Explorer (local PC loopback only)
app.MapPost("/api/scanner/open-folder", (HttpContext ctx, SettingsService settingsSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote))
        return Results.Forbid();

    string folder = ScannerFolderWatcherService.ResolveWatchFolderShortcut(settingsSvc.Get().ScannerWatchFolder ?? string.Empty);
    if (string.IsNullOrWhiteSpace(folder))
        return Results.BadRequest(new { error = "스캐너 감시 폴더 경로가 비어 있습니다." });

    try
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        return Results.Ok(new { opened = true, folder });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"폴더를 열지 못했습니다: {ex.Message}" });
    }
});

// Scan prescription photo or PDF (completely offline)
app.MapPost("/api/scan", async (
    HttpRequest request,
    ScanPipelineService pipeline,
    CancellationToken ct) =>
{
    byte[] rawBytes;
    string ext = ".jpg";

    if (request.HasFormContentType)
    {
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return Results.BadRequest(new { error = "업로드된 처방전 파일이 없습니다." });

        ext = Path.GetExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        rawBytes = ms.ToArray();
    }
    else
    {
        using var ms = new MemoryStream();
        await request.Body.CopyToAsync(ms, ct);
        rawBytes = ms.ToArray();
        if (rawBytes.Length == 0)
            return Results.BadRequest(new { error = "이미지 데이터가 비어 있습니다." });
        if (ImagePreprocessor.IsPdf(rawBytes)) ext = ".pdf";
    }

    var payload = await pipeline.ProcessScanAsync(rawBytes, ext, sourceLabel: "upload", ct);
    return Results.Ok(payload);
});

// Trigger (or dry-run) pharmacy software input using reviewed/edited prescription data
app.MapPost("/api/automate", async (
    AutomateRequest req,
    SettingsService settingsSvc,
    IEnumerable<IPharmacyAutomator> automators,
    RxMatchService rxMatch,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var logger = loggerFactory.CreateLogger("Automation");
    if (!req.DryRun) rxMatch.SetLatest(req.Prescription); // 화면에서 고친 처방 내용으로 바코드 확인
    var settings = settingsSvc.Get();
    string target = string.IsNullOrWhiteSpace(req.ProgramId) ? settings.TargetProgram : req.ProgramId;
    var automator = automators.FirstOrDefault(a =>
        a.ProgramId.Equals(target, StringComparison.OrdinalIgnoreCase));

    if (automator is null)
        return Results.BadRequest(new { errorMessage = $"지원하지 않는 약국 프로그램입니다: {target}" });

    try
    {
        var result = await automator.InputPrescriptionAsync(req.Prescription, settings, req.DryRun, ct);
        logger.LogInformation("Automation {Program} finished: Success={Success}, Steps={Steps}, Warnings={Warnings}",
            target, result.Success, result.ExecutedSteps.Count, result.Warnings.Count);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Automation failed for {Program}", target);
        return Results.Ok(new AutomationResult
        {
            Success = false,
            ProgramId = target,
            ErrorMessage = $"자동 입력 중 예외 발생: {ex.GetType().Name} - {ex.Message}"
        });
    }
});

// 바코드로 찍은 제품이 가장 최근 처방전과 맞는지 (화면에서 직접 넣을 때). 결과는 맨 앞 팝업으로도 뜬다.
app.MapPost("/api/barcode/check", (BarcodeCheckRequest req, BarcodeWatchService watch, BarcodeProductIndex index) =>
{
    var r = watch.OnBarcode(req.Barcode ?? string.Empty, "manual");
    return Results.Ok(new { kind = r.Kind.ToString(), productName = r.ProductName, insuranceCode = r.InsuranceCode, indexCount = index.Count });
});

// ── 환자 라벨 인쇄 (2026-12-12 약사님 요청): 환자 성함 · 용법 · QR(제품 설명서) ──
// 환자 이름이 들어가므로 이 PC(loopback)에서만 응답한다.
// 최근 30분 안에 인식한 처방전 목록(환자 이름). 메모리에만 있고 30분이 지나면 스스로 사라진다.
app.MapGet("/api/recent-rx", (HttpContext ctx, RxMatchService rxMatch) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();
    ctx.Response.Headers.CacheControl = "no-store";

    var now = DateTime.UtcNow;
    return Results.Ok(new
    {
        keepMinutes = (int)RxMatchService.KeepFor.TotalMinutes,
        items = rxMatch.Recent().Select(e => new
        {
            id = e.Id,
            patientName = string.IsNullOrWhiteSpace(e.Rx.PatientName) ? "(이름 못 읽음)" : e.Rx.PatientName.Trim(),
            time = e.AtUtc.ToLocalTime().ToString("HH:mm"),
            drugCount = e.Rx.Drugs.Count,
            minutesLeft = Math.Max(1, (int)Math.Ceiling((e.AtUtc + RxMatchService.KeepFor - now).TotalMinutes))
        })
    });
});

// 목록에서 바로 지우기(id 없으면 전부).
app.MapDelete("/api/recent-rx", (HttpContext ctx, string? id, RxMatchService rxMatch) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();
    return Results.Ok(new { removed = rxMatch.Remove(id) });
});

app.MapGet("/api/label/draft", (HttpContext ctx, string? id, RxMatchService rxMatch, SettingsService settingsSvc, BarcodeProductIndex index, LabelPrintService printer) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();
    ctx.Response.Headers.CacheControl = "no-store";

    var s = settingsSvc.Get();
    // 목록에서 고른 처방전(id). 고르지 않았으면 가장 최근 것. 고른 것이 30분이 지나 사라졌으면 빈 라벨.
    var rx = string.IsNullOrWhiteSpace(id) ? rxMatch.Latest : rxMatch.Get(id);
    var draft = rx is null ? null : LabelDraftBuilder.Build(rx, s, index);
    return Results.Ok(new
    {
        hasPrescription = rx is not null,
        id = rx?.ScanId ?? string.Empty,
        nameLine = draft?.NameLine ?? string.Empty,
        usageText = draft?.UsageText ?? string.Empty,
        qrUrl = draft?.QrUrl,
        qrTemplate = QrSiteAddress.Template(s.QrSiteAddress),
        qrSiteAddress = s.QrSiteAddress,
        products = draft?.Products ?? [],
        settings = s.LabelPrint,
        printers = printer.ListPrinters(),
        printer = printer.ResolvePrinterName(s.LabelPrint)
    });
});

// 환자 라벨 QR이 열 사이트 주소(비우면 약꼭꼭). 다른 약국은 자기 사이트를 넣는다.
app.MapPost("/api/label/qr-site", (HttpContext ctx, QrSiteRequest req, SettingsService settingsSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();
    if (!QrSiteAddress.TryNormalize(req.Address, out var template, out var error))
        return Results.BadRequest(new { error });
    var s = settingsSvc.Get();
    s.QrSiteAddress = (req.Address ?? string.Empty).Trim();
    var saved = settingsSvc.Update(s);
    return Results.Ok(new { qrSiteAddress = saved.QrSiteAddress, qrTemplate = template });
});

app.MapPost("/api/label/preview", async (HttpContext ctx, LabelRequest req, SettingsService settingsSvc, LabelPrintService printer) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();
    try
    {
        var ls = LabelRequest.Merge(settingsSvc.Get().LabelPrint, req);
        byte[] png = await printer.RenderPngAsync(new LabelContent(req.NameLine ?? string.Empty, req.UsageText ?? string.Empty, ls.IncludeQr ? req.QrUrl : null), ls);
        return Results.File(png, "image/png");
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"미리보기를 만들지 못했습니다: {ex.GetType().Name}" });
    }
});

app.MapPost("/api/label/print", async (HttpContext ctx, LabelRequest req, SettingsService settingsSvc, LabelPrintService printer) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();

    var s = settingsSvc.Get();
    s.LabelPrint = LabelRequest.Merge(s.LabelPrint, req);
    var saved = settingsSvc.Update(s);   // 라벨 크기·글자 크기·QR 넣기·프린터는 다음에도 그대로
    try
    {
        var ls = saved.LabelPrint;
        var result = await printer.PrintAsync(
            new LabelContent(req.NameLine ?? string.Empty, req.UsageText ?? string.Empty, ls.IncludeQr ? req.QrUrl : null),
            ls, Math.Clamp(req.Copies ?? 1, 1, 20));
        return Results.Ok(new { success = result.Success, message = result.Message });
    }
    catch (Exception ex)
    {
        return Results.Ok(new { success = false, message = $"인쇄하지 못했습니다: {ex.GetType().Name} - {ex.Message}" });
    }
});

// 제품별 용법 DB (약사가 제품마다 정해 둔 용법). local_settings.json에만 저장.
app.MapGet("/api/product-usage", (SettingsService settingsSvc) =>
    Results.Ok(new { items = settingsSvc.Get().ProductUsages }));

app.MapPost("/api/product-usage", (HttpContext ctx, ProductUsageRequest req, SettingsService settingsSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();

    string code = (req.Code ?? string.Empty).Trim();
    string name = (req.ProductName ?? string.Empty).Trim();
    string usage = (req.Usage ?? string.Empty).Trim();
    if (usage.Length == 0) return Results.BadRequest(new { error = "용법을 적어 주세요." });
    if (code.Length == 0 && name.Length == 0) return Results.BadRequest(new { error = "제품 이름이나 보험코드를 적어 주세요." });

    var s = settingsSvc.Get();
    var existing = s.ProductUsages.FirstOrDefault(u =>
        code.Length > 0
            ? string.Equals(u.Code, code, StringComparison.OrdinalIgnoreCase)
            : string.IsNullOrWhiteSpace(u.Code) && string.Equals(u.ProductName, name, StringComparison.OrdinalIgnoreCase));
    if (existing is not null)
    {
        existing.Usage = usage;
        if (name.Length > 0) existing.ProductName = name;
    }
    else
    {
        s.ProductUsages.Add(new ProductUsage { Code = code, ProductName = name, Usage = usage });
    }
    return Results.Ok(new { saved = true, items = settingsSvc.Update(s).ProductUsages });
});

app.MapDelete("/api/product-usage", (HttpContext ctx, string? code, string? productName, SettingsService settingsSvc) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote is not null && !IPAddress.IsLoopback(remote)) return Results.Forbid();

    string c = (code ?? string.Empty).Trim();
    string n = (productName ?? string.Empty).Trim();
    var s = settingsSvc.Get();
    s.ProductUsages.RemoveAll(u =>
        string.Equals((u.Code ?? string.Empty).Trim(), c, StringComparison.OrdinalIgnoreCase) &&
        string.Equals((u.ProductName ?? string.Empty).Trim(), n, StringComparison.OrdinalIgnoreCase));
    return Results.Ok(new { deleted = true, items = settingsSvc.Update(s).ProductUsages });
});

// Inspect live UI Automation controls of U Pharm or PM+20 (privacy-safe: metadata only)
app.MapGet("/api/inspect/{program}", (string program, WindowInspector inspector) =>
{
    var result = inspector.InspectTarget(program);
    return Results.Ok(result);
});

// Server-Sent Events stream for real-time PC dashboard updates
app.MapGet("/api/events", async (HttpContext ctx, ScanEventHub hub, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    await ctx.Response.WriteAsync("event: ready\ndata: {}\n\n", ct);
    await ctx.Response.Body.FlushAsync(ct);

    await foreach (var json in hub.SubscribeAsync(ct))
    {
        await ctx.Response.WriteAsync($"event: scan\ndata: {json}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }
});

Console.WriteLine("============================================================");
Console.WriteLine("  RxScanner (100% Offline Local Prescription Scanner)");
Console.WriteLine("============================================================");
Console.WriteLine($"  PC 대시보드      : http://localhost:{initialSettings.HttpPort}");
if (initialSettings.EnableScannerWatch && !string.IsNullOrWhiteSpace(initialSettings.ScannerWatchFolder))
{
    Console.WriteLine($"  스캐너 자동감시폴더: {initialSettings.ScannerWatchFolder}");
}
Console.WriteLine("  * 모든 OCR 및 자동 입력은 약국 PC 내부에서만 100% 오프라인으로 동작합니다.");
Console.WriteLine("============================================================");

// Pre-warm U Pharm UIA control cache AND kordoc PP-OCRv5 offline ONNX worker in background at startup!
_ = Task.Run(() => app.Services.GetRequiredService<UPharmAutomator>().WarmUpCache());
_ = Task.Run(() => app.Services.GetRequiredService<KordocOcrService>().WarmUpAsync());

// 2026-12-12 약사님: 서버가 다 켜진 뒤에 브라우저를 연다(예전엔 bat가 먼저 열어 3초쯤 '연결할 수 없음'이 보였음).
if (Environment.GetEnvironmentVariable("RXSCANNER_OPEN_BROWSER") == "1")
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        try { Process.Start(new ProcessStartInfo($"http://localhost:{initialSettings.HttpPort}") { UseShellExecute = true }); }
        catch { }
    });
}

app.Run();
return 0;

public sealed record BarcodeCheckRequest(string? Barcode);

public static class BundledDrugMaster
{
    /// <summary>"data" 폴더(실행 폴더나 그 위)에 든 가장 새 약가마스터 CSV 경로. 없으면 null.</summary>
    public static string? FindNewest(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(startDir);
            for (int up = 0; up < 8 && dir is not null; up++, dir = dir.Parent)
            {
                string dataDir = Path.Combine(dir.FullName, "data");
                if (!Directory.Exists(dataDir)) continue;
                string? newest = Directory.EnumerateFiles(dataDir, "*약가마스터*.csv")
                    .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                    .FirstOrDefault();
                if (newest is not null) return newest;
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// Finds the newest "건강보험심사평가원_약가마스터*.csv" in a "data" folder at or above <paramref name="startDir"/>
    /// and copies it to "&lt;startDir&gt;\local_data\". Returns the copied path, or null when none is bundled.
    /// </summary>
    public static string? CopyNewestToLocal(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(startDir);
            for (int up = 0; up < 8 && dir is not null; up++, dir = dir.Parent)
            {
                string dataDir = Path.Combine(dir.FullName, "data");
                if (!Directory.Exists(dataDir)) continue;
                string? newest = Directory.EnumerateFiles(dataDir, "*약가마스터*.csv")
                    .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                    .FirstOrDefault();
                if (newest is null) continue;

                string localDir = Path.Combine(startDir, "local_data");
                Directory.CreateDirectory(localDir);
                string target = Path.Combine(localDir, Path.GetFileName(newest));
                if (!File.Exists(target)) File.Copy(newest, target);
                return target;
            }
        }
        catch
        {
            // 복사 실패: 약사님이 설정에서 직접 경로를 지정
        }
        return null;
    }
}

public static class LocalOnlyGuard
{
    public static bool IsLocalHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host == "127.0.0.1" ||
        host == "[::1]" || host == "::1";

    public static bool IsLocalOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp && IsLocalHostName(uri.Host);
    }
}

public sealed class ScanResponsePayload
{
    public required PrescriptionData Prescription { get; set; }
    public AutomationResult? Automation { get; set; }
}

public sealed class AutomateRequest
{
    public string? ProgramId { get; set; }
    public bool DryRun { get; set; }
    public required PrescriptionData Prescription { get; set; }
}

public sealed class NextSequenceRequest
{
    public int? NextNumber { get; set; }
}

public sealed class DrugMasterRegisterRequest
{
    public string? DrugName { get; set; }
    public string? Code { get; set; }
}

public sealed class WiaAcquireRequest
{
    public string? DeviceId { get; set; }
    public int? Dpi { get; set; }
    public string? ColorMode { get; set; }
    public string? SourceMode { get; set; }
    public bool AutoInput { get; set; }
}

public sealed class SettingsUpdateRequest
{
    public string? TargetProgram { get; set; }
    public string? OcrEngineMode { get; set; }
    public bool? AutoInputOnScan { get; set; }
    public string? CaptureSaveFolder { get; set; }
    public string? WiaScannerDeviceId { get; set; }
    public int? ScannerDpi { get; set; }
    public string? ScannerColorMode { get; set; }
    public string? ScannerSource { get; set; }
    public bool? EnableScannerWatch { get; set; }
    public string? ScannerWatchFolder { get; set; }
    public bool? DeleteProcessedScannerFiles { get; set; }
    public bool? EncryptSavedImages { get; set; }
    public string? EncryptionPassphrase { get; set; }
    public bool? StampEnabled { get; set; }
    public bool? StampOnArchive { get; set; }
    public double? StampXPercent { get; set; }
    public double? StampYPercent { get; set; }
    public double? StampWidthPercent { get; set; }
    public double? StampDateYPercent { get; set; }
    public string? StampDateColorMode { get; set; }
    public string? DrugMasterCsvPath { get; set; }
    public int? KeystrokeDelayMs { get; set; }
    public Dictionary<string, string>? UPharmControlMap { get; set; }
    public Dictionary<string, string>? PmPlus20ControlMap { get; set; }
}

public sealed class ScanEventHub
{
    private readonly ConcurrentDictionary<Guid, System.Threading.Channels.Channel<string>> _subscribers = new();

    public void Publish(string jsonPayload)
    {
        foreach (var ch in _subscribers.Values)
        {
            ch.Writer.TryWrite(jsonPayload);
        }
    }

    public async IAsyncEnumerable<string> SubscribeAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var channel = System.Threading.Channels.Channel.CreateBounded<string>(16);
        _subscribers[id] = channel;

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(ct))
            {
                yield return item;
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
        }
    }
}

public sealed record ProductUsageRequest(string? Code, string? ProductName, string? Usage);
public sealed record QrSiteRequest(string? Address);

/// <summary>라벨 미리보기·인쇄 요청. 화면에서 약사가 고친 글과 모양을 그대로 받는다.</summary>
public sealed record LabelRequest(
    string? NameLine,
    string? UsageText,
    string? QrUrl,
    bool? IncludeQr,
    double? WidthMm,
    double? HeightMm,
    double? MarginMm,
    double? NameFontPt,
    double? UsageFontPt,
    double? QrSizeMm,
    string? PrinterName,
    int? Copies)
{
    public static LabelPrintSettings Merge(LabelPrintSettings baseSettings, LabelRequest req) => new()
    {
        PrinterName = req.PrinterName is null ? baseSettings.PrinterName : req.PrinterName.Trim(),
        WidthMm = Math.Clamp(req.WidthMm ?? baseSettings.WidthMm, 20, 150),
        HeightMm = Math.Clamp(req.HeightMm ?? baseSettings.HeightMm, 15, 150),
        MarginMm = Math.Clamp(req.MarginMm ?? baseSettings.MarginMm, 0, 10),
        NameFontPt = Math.Clamp(req.NameFontPt ?? baseSettings.NameFontPt, 6, 40),
        UsageFontPt = Math.Clamp(req.UsageFontPt ?? baseSettings.UsageFontPt, 6, 40),
        IncludeQr = req.IncludeQr ?? baseSettings.IncludeQr,
        QrSizeMm = Math.Clamp(req.QrSizeMm ?? baseSettings.QrSizeMm, 8, 40),
        NameSuffix = baseSettings.NameSuffix
    };
}
