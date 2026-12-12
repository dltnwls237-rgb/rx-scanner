namespace RxScanner.Models;

/// <summary>
/// Persisted ONLY in local_settings.json (gitignored). Never commit local paths or passphrases.
/// </summary>
public sealed class AppSettings
{
    /// <summary>"upharm" or "pmplus20"</summary>
    public string TargetProgram { get; set; } = "upharm";

    /// <summary>Offline OCR engine mode: "auto" (kordoc PP-OCRv5 Korean primary -> Windows OCR fallback), "kordoc", or "windows".</summary>
    public string OcrEngineMode { get; set; } = "auto";

    /// <summary>If true, automatically sends parsed prescription into the target pharmacy app after scan.</summary>
    public bool AutoInputOnScan { get; set; } = false;

    /// <summary>Never auto-press F12 (Save/Complete) unless explicitly overridden (always false by default for safety).</summary>
    public bool NeverAutoSave { get; set; } = true;

    /// <summary>Local folder (or cloud-synced folder) where scanned images are archived in YYYY-MM-DD/0001.* format.</summary>
    public string CaptureSaveFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "RxScanner_Captures");

    /// <summary>Selected WIA scanner DeviceID (empty = auto-select first connected scanner).</summary>
    public string WiaScannerDeviceId { get; set; } = string.Empty;

    /// <summary>Direct WIA scan resolution in DPI (150 = fast, 200 = balanced, 300 = high detail).</summary>
    public int ScannerDpi { get; set; } = 200;

    /// <summary>Direct WIA color mode: "color" (recommended for blue forms) or "gray" (faster).</summary>
    public string ScannerColorMode { get; set; } = "color";

    /// <summary>Direct WIA paper source: "auto" (ADF if loaded else flatbed), "adf", or "flatbed".</summary>
    public string ScannerSource { get; set; } = "auto";

    /// <summary>If true, watches ScannerWatchFolder and auto-processes newly scanned PDF/JPG/PNG/TIFF files.</summary>
    public bool EnableScannerWatch { get; set; } = true;

    /// <summary>Local inbox folder where the physical prescription scanner saves newly scanned files.</summary>
    public string ScannerWatchFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "RxScanner_Inbox");

    /// <summary>
    /// If true, deletes the temporary file from ScannerWatchFolder AFTER it is safely archived to CaptureSaveFolder.
    /// If false (or archive failed), moves it to ScannerWatchFolder\_processed so it is never scanned twice.
    /// </summary>
    public bool DeleteProcessedScannerFiles { get; set; } = true;

    /// <summary>
    /// If true, encrypts saved photos with AES-256-GCM (.rxenc) before writing to disk.
    /// Strongly recommended when CaptureSaveFolder is synced to a cloud drive (OneDrive/Google Drive).
    /// </summary>
    public bool EncryptSavedImages { get; set; } = true;

    /// <summary>
    /// Passphrase used to derive the AES-256 key. Kept in memory only:
    /// on disk it is written as <see cref="EncryptionPassphraseProtected"/> (Windows DPAPI, current Windows user),
    /// never as plain text.
    /// </summary>
    public string EncryptionPassphrase { get; set; } = string.Empty;

    /// <summary>DPAPI-protected (CurrentUser) Base64 form of the passphrase, as stored in local_settings.json.</summary>
    public string EncryptionPassphraseProtected { get; set; } = string.Empty;

    /// <summary>
    /// Extra dates (yyyy-MM-dd) to treat as 공휴일 for 가산 decisions, e.g. 임시공휴일 or 선거일 announced later.
    /// </summary>
    public List<string> ExtraHolidays { get; set; } = [];

    /// <summary>Date (YYYY-MM-DD) for which NextCaptureSequenceNumber override applies (auto-resets on new day).</summary>
    public string NextCaptureSequenceDate { get; set; } = string.Empty;

    /// <summary>Optional pharmacist-specified starting number for today's archived captures (e.g. set to 2 after deleting 2,3).</summary>
    public int? NextCaptureSequenceNumber { get; set; }

    /// <summary>Apply uploaded pharmacy dispensing stamp image (with dynamic date) to bottom 조제내역 area.</summary>
    public bool StampEnabled { get; set; } = true;

    /// <summary>Keep scanned archives clean (stamp is applied ONLY on explicit preview/print upload).</summary>
    public bool StampOnArchive { get; set; } = false;

    /// <summary>Horizontal center position of stamp on prescription page (% of page width, 0..100).</summary>
    public double StampXPercent { get; set; } = 50.0;

    /// <summary>Vertical center position of stamp on prescription page (% of page height, bottom 조제내역 area ~89%).</summary>
    public double StampYPercent { get; set; } = 89.0;

    /// <summary>Stamp display width as % of prescription page width (5..60%).</summary>
    public double StampWidthPercent { get; set; } = 24.0;

    /// <summary>Vertical center position inside the stamp image where today's date (yyyy. MM. dd) is drawn (% of stamp height).</summary>
    public double StampDateYPercent { get; set; } = 51.0;

    /// <summary>Stamp date ink color: "auto" (match stamp ink), "blue", "black", or "red".</summary>
    public string StampDateColorMode { get; set; } = "auto";

    /// <summary>Optional local HIRA EDI drug master CSV path (Code,Name columns).</summary>
    public string DrugMasterCsvPath { get; set; } = string.Empty;

    /// <summary>Delay in ms between simulated UI keystrokes (increase if pharmacy PC is slow).</summary>
    public int KeystrokeDelayMs { get; set; } = 60;

    /// <summary>HTTP port for local PC dashboard.</summary>
    public int HttpPort { get; set; } = 8080;

    /// <summary>
    /// Optional per-program UI Automation control overrides discovered via the built-in UI Inspector.
    /// Key = logical field name (e.g., "PatientName", "RrnFront", "DrugCode"), Value = AutomationId or Name.
    /// </summary>
    public Dictionary<string, string> UPharmControlMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PmPlus20ControlMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Local user-registered mappings for non-reimbursed / uncoded drugs (stored ONLY in gitignored local_settings.json).
    /// When a prescription line lacks a 9-digit insurance code, matching MatchKeyword fills MappedCode automatically.
    /// </summary>
    public List<CustomDrugMapping> CustomDrugMappings { get; set; } = [];

    /// <summary>
    /// 제품별 용법 DB (2026-12-12 약사님 요청, 이 PC의 local_settings.json에만 저장).
    /// 라벨을 인쇄할 때 처방전에 이 제품이 있고 용법이 다른 약과 다르면 "[제품명]" 아래에 이 용법을 따로 찍는다.
    /// </summary>
    public List<ProductUsage> ProductUsages { get; set; } = [];

    /// <summary>환자 라벨 인쇄 설정(프린터·라벨 크기·글자 크기·QR).</summary>
    public LabelPrintSettings LabelPrint { get; set; } = new();

    /// <summary>
    /// 환자 라벨 QR 끝에 붙는 약국 번호(사이트 pharmacies.id, 숫자 1~6자리). 사이트 관리자 통계에서 약국별 QR 방문을 세는 데만 쓴다.
    /// 비우면 라벨 프로그램(SmartLabelStudio)이 로그인할 때 적어 두는 %AppData%\SmartLabelStudio\qr-pharmacy.json을 쓰고, 그것도 없으면 붙이지 않는다.
    /// </summary>
    public string QrPharmacyId { get; set; } = string.Empty;
}

public sealed class ProductUsage
{
    /// <summary>보험코드 9자리나 약국 자체 코드. 비워 두면 이름으로만 맞춘다.</summary>
    public string Code { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    /// <summary>라벨에 찍을 용법 글 (예: "1일 1회 자기 전").</summary>
    public string Usage { get; set; } = string.Empty;
}

public sealed class LabelPrintSettings
{
    /// <summary>비우면 라벨 프로그램(SmartLabelStudio)에서 고른 프린터, 그것도 없으면 윈도우 기본 프린터.</summary>
    public string PrinterName { get; set; } = string.Empty;
    public double WidthMm { get; set; } = 50;
    public double HeightMm { get; set; } = 30;
    public double MarginMm { get; set; } = 2;
    public double NameFontPt { get; set; } = 14;
    public double UsageFontPt { get; set; } = 11;
    public bool IncludeQr { get; set; } = true;
    public double QrSizeMm { get; set; } = 14;
    /// <summary>환자 이름 뒤에 붙이는 말.</summary>
    public string NameSuffix { get; set; } = " 님";
}

public sealed class CustomDrugMapping
{
    public string MatchKeyword { get; set; } = string.Empty;
    public string MappedCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}
