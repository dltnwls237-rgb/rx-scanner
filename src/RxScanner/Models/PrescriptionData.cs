using System.Text.Json.Serialization;

namespace RxScanner.Models;

/// <summary>
/// Parsed Korean standard prescription ([별지 제10호서식]).
/// Never log raw patient name or RRN to console or log files.
/// </summary>
public sealed class PrescriptionData
{
    public string ScanId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime CapturedAt { get; set; } = DateTime.Now;

    /// <summary>건강보험 | 의료급여 | 산재보험 | 자동차보험 | 기타</summary>
    public string InsuranceType { get; set; } = "건강보험";

    /// <summary>8-digit clinic code (요양기관기호)</summary>
    public string ClinicCode { get; set; } = string.Empty;
    public string ClinicName { get; set; } = string.Empty;
    public string ClinicPhone { get; set; } = string.Empty;
    public string ClinicFax { get; set; } = string.Empty;

    /// <summary>YYYY-MM-DD extracted from 교부번호</summary>
    public string IssueDate { get; set; } = string.Empty;

    /// <summary>Serial number from 교부번호 (e.g. 04005)</summary>
    public string IssueNumber { get; set; } = string.Empty;

    /// <summary>Patient name (PII - never logged)</summary>
    public string PatientName { get; set; } = string.Empty;

    /// <summary>Patient RRN front 6 digits (PII - never logged)</summary>
    public string RrnFront { get; set; } = string.Empty;

    /// <summary>Patient RRN back 7 digits (PII - never logged)</summary>
    public string RrnBack { get; set; } = string.Empty;

    /// <summary>Masked RRN for safe UI display (e.g., 900101-1******)</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string MaskedRrn =>
        string.IsNullOrEmpty(RrnFront)
            ? string.Empty
            : string.IsNullOrEmpty(RrnBack)
                ? $"{RrnFront}-*******"
                : $"{RrnFront}-{RrnBack[0]}******";

    public bool? RrnChecksumValid { get; set; }

    public string DoctorName { get; set; } = string.Empty;
    public string DoctorLicenseType { get; set; } = "의사";
    public string DoctorLicenseNumber { get; set; } = string.Empty;

    /// <summary>Disease classification codes (질병분류기호, e.g. J069)</summary>
    public List<string> DiseaseCodes { get; set; } = [];

    /// <summary>Validity days (사용기간, e.g. 7)</summary>
    public int? UsagePeriodDays { get; set; }

    public List<PrescriptionDrugItem> Drugs { get; set; } = [];

    public List<string> Warnings { get; set; } = [];
    public string SavedFilePath { get; set; } = string.Empty;
    public bool SavedEncrypted { get; set; }
    public double ProcessingMs { get; set; }

    /// <summary>단계별 걸린 시간(ms) 요약. 환자 정보 없음.</summary>
    public string StageTimings { get; set; } = string.Empty;
    public string SourceResolution { get; set; } = string.Empty;

    /// <summary>Returns a PII-free summary safe for console/diagnostic logs.</summary>
    public string ToSafeSummary() =>
        $"ScanId={ScanId}, IssueDate={IssueDate}, ClinicCode={ClinicCode}, " +
        $"DiseaseCodes={DiseaseCodes.Count}, Drugs={Drugs.Count}, Warnings={Warnings.Count}, " +
        $"ElapsedMs={ProcessingMs:F0}";
}

public sealed class PrescriptionDrugItem
{
    public int LineIndex { get; set; }

    /// <summary>9-digit HIRA EDI insurance code (청구코드 / 보험코드) - primary identifier</summary>
    public string InsuranceCode { get; set; } = string.Empty;

    /// <summary>OCR drug name (fallback / display reference)</summary>
    public string DrugName { get; set; } = string.Empty;

    /// <summary>Resolved official name from local DrugMaster CSV, if loaded</summary>
    public string? MasterDrugName { get; set; }

    /// <summary>1회 투약량 (e.g. "1", "0.5", "2")</summary>
    public string SingleDose { get; set; } = string.Empty;

    /// <summary>1일 투여횟수 (e.g. "2", "3")</summary>
    public string DailyFrequency { get; set; } = string.Empty;

    /// <summary>총 투약일수 (e.g. "7", "30")</summary>
    public string TotalDays { get; set; } = string.Empty;

    /// <summary>용법 (usage directions, if present)</summary>
    public string UsageNote { get; set; } = string.Empty;

    /// <summary>True when InsuranceCode was resolved by drug name from the local Drug Master CSV.</summary>
    public bool IsCustomMapped { get; set; }

    public bool IsInsuranceCodeValid => IsValidPharmacyCode(InsuranceCode);

    /// <summary>True if the code is a valid 9-char HIRA/pharmacy code (e.g. 645900370 or A06906591) or a master-mapped code.</summary>
    public bool HasValidInputCode =>
        IsInsuranceCodeValid ||
        (IsCustomMapped && !string.IsNullOrWhiteSpace(InsuranceCode)) ||
        IsValidCustomPharmacyCode(InsuranceCode);

    public static bool IsValidPharmacyCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        string c = code.Trim();
        if (c.Length != 9) return false;
        bool hasDigit = false;
        foreach (char ch in c)
        {
            if (ch is >= '0' and <= '9') { hasDigit = true; continue; }
            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) continue;
            return false;
        }
        return hasDigit;
    }

    /// <summary>
    /// 약국·유팜 자체 코드. 영문·숫자 4~16자에 숫자 2개 이상(예: A06906591),
    /// 또는 가운데에 '-'가 든 3~16자 코드(예: 비급여 자체 코드 A-CL, 2026-12-11 약사님).
    /// </summary>
    /// <summary>
    /// 교부번호로 쓸 만한지: 숫자 1~6자리, 그리고 요양기관기호의 일부가 아님
    /// (2026-12-11 교부번호 4001 대신 기관기호 39309819 앞자리 39309가 들어간 사례).
    /// </summary>
    public static bool IsPlausibleIssueNumber(string? issueNo, string? clinicCode)
    {
        if (string.IsNullOrWhiteSpace(issueNo)) return false;
        string n = issueNo.Trim();
        if (n.Length > 6 || !n.All(char.IsDigit)) return false;
        if (!string.IsNullOrEmpty(clinicCode) && n.Length >= 4 && clinicCode.Contains(n, StringComparison.Ordinal)) return false;
        return true;
    }

    public static bool IsValidCustomPharmacyCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        string c = code.Trim();
        if (c.Length < 3 || c.Length > 16) return false;
        if (c[0] == '-' || c[^1] == '-') return false;
        int digits = 0, hyphens = 0;
        foreach (char ch in c)
        {
            if (ch is >= '0' and <= '9') { digits++; continue; }
            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) continue;
            if (ch == '-') { hyphens++; continue; }
            return false;
        }
        if (hyphens > 0) return true;
        return c.Length >= 4 && digits >= 2;
    }
}
