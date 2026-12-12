using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace RxScanner.Services;

public sealed record DrugMasterEntry(
    string Code,
    string OfficialName,
    string NormalizedHangulName,
    string SpecNumbers,
    string FullLookupKey,
    string BaseLookupKey);

public sealed record DrugRecoveryResult(
    string Code,
    string OfficialName,
    bool CodeWasCorrected,
    string Detail,
    bool MatchedByName = false);

public sealed record DrugMasterUpsertResult(
    bool Success,
    string Message,
    string DrugName,
    string Code,
    string Action,
    int TotalLoadedCount,
    string LoadInfo);

/// <summary>
/// 100% offline local HIRA drug master lookup & OCR error auto-recovery service.
/// Supports:
/// - Public HIRA CSV ("건강보험심사평가원_약가마스터_의약품표준코드_YYYYMMDD.csv", CP949 or UTF-8, quoted fields)
///   automatically detecting the 9-digit "제품코드" column and "한글상품명"/"품목명" column.
/// - Simple 2-column CSV (9-digit code, drug name).
/// Loaded once into memory (~150ms); exact lookup is &lt;0.001ms and fuzzy 1-2 digit OCR recovery is ~2-5ms.
/// </summary>
public sealed class DrugMasterService
{
    static DrugMasterService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly object _csvWriteLock = new();
    private volatile Dictionary<string, DrugMasterEntry> _byCode = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, List<DrugMasterEntry>> _byFullName = new(StringComparer.Ordinal);
    private volatile Dictionary<string, List<DrugMasterEntry>> _byBaseName = new(StringComparer.Ordinal);
    private volatile DrugMasterEntry[] _entries = [];

    private Encoding _loadedEncoding = Encoding.GetEncoding(949);
    private int _loadedCodeCol = 0;
    private int _loadedNameCol = 1;
    private int _loadedCancelCol = -1;
    private int _loadedHeaderColCount = 2;
    private bool _loadedHasHeader = false;

    public int LoadedCount => _byCode.Count;
    public string? LoadedPath { get; private set; }
    public string LastLoadInfo { get; private set; } = string.Empty;

    public int LoadFromCsv(string? csvPath)
    {
        string cleaned = (csvPath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(cleaned) || !File.Exists(cleaned))
        {
            _byCode = new Dictionary<string, DrugMasterEntry>(StringComparer.OrdinalIgnoreCase);
            _byFullName = new Dictionary<string, List<DrugMasterEntry>>(StringComparer.Ordinal);
            _byBaseName = new Dictionary<string, List<DrugMasterEntry>>(StringComparer.Ordinal);
            _entries = [];
            LoadedPath = null;
            LastLoadInfo = string.IsNullOrWhiteSpace(cleaned) ? string.Empty : "파일을 찾을 수 없습니다.";
            return 0;
        }

        Encoding encoding = DetectCsvEncoding(cleaned);
        var map = new Dictionary<string, (DrugMasterEntry Entry, bool IsActive)>(StringComparer.OrdinalIgnoreCase);

        int codeCol = 0;
        int nameCol = 1;
        int cancelCol = -1;
        int headerColCount = 2;
        bool hasHeader = false;
        bool checkedHeader = false;

        using var reader = new StreamReader(cleaned, encoding, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            var cols = ParseCsvLine(rawLine);
            if (cols.Count < 2) continue;

            if (!checkedHeader)
            {
                checkedHeader = true;
                headerColCount = cols.Count;
                if (TryDetectHeaderColumns(cols, out int detectedCode, out int detectedName, out int detectedCancel))
                {
                    codeCol = detectedCode;
                    nameCol = detectedName;
                    cancelCol = detectedCancel;
                    hasHeader = true;
                    continue; // Header row consumed
                }
            }

            if (codeCol >= cols.Count || nameCol >= cols.Count) continue;

            string rawCode = cols[codeCol].Trim().Trim('"');
            string code = NormalizeAnyCode(rawCode);
            if (string.IsNullOrEmpty(code)) continue;

            string name = cols[nameCol].Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(name)) continue;

            bool isActive = cancelCol < 0 || cancelCol >= cols.Count || string.IsNullOrWhiteSpace(cols[cancelCol]);

            // Deduplicate: keep active entries over cancelled entries; keep first active entry
            if (map.TryGetValue(code, out var existing))
            {
                if (existing.IsActive || !isActive) continue;
            }

            var entry = new DrugMasterEntry(
                code,
                name,
                NormalizeHangulCore(name),
                ExtractStrengthSignature(name),
                NormalizeLookupKey(name, stripParens: false),
                NormalizeLookupKey(name, stripParens: true));
            map[code] = (entry, isActive);
        }

        var finalMap = new Dictionary<string, DrugMasterEntry>(map.Count, StringComparer.OrdinalIgnoreCase);
        var byFull = new Dictionary<string, List<DrugMasterEntry>>(map.Count, StringComparer.Ordinal);
        var byBase = new Dictionary<string, List<DrugMasterEntry>>(map.Count, StringComparer.Ordinal);

        foreach (var kv in map)
        {
            var entry = kv.Value.Entry;
            finalMap[kv.Key] = entry;

            if (entry.FullLookupKey.Length >= 2)
            {
                if (!byFull.TryGetValue(entry.FullLookupKey, out var list))
                {
                    list = [];
                    byFull[entry.FullLookupKey] = list;
                }
                list.Add(entry);
            }

            if (entry.BaseLookupKey.Length >= 2)
            {
                if (!byBase.TryGetValue(entry.BaseLookupKey, out var list))
                {
                    list = [];
                    byBase[entry.BaseLookupKey] = list;
                }
                list.Add(entry);
            }
        }

        _loadedEncoding = encoding;
        _loadedCodeCol = codeCol;
        _loadedNameCol = nameCol;
        _loadedCancelCol = cancelCol;
        _loadedHeaderColCount = Math.Max(headerColCount, Math.Max(codeCol, nameCol) + 1);
        _loadedHasHeader = hasHeader;

        _byCode = finalMap;
        _byFullName = byFull;
        _byBaseName = byBase;
        _entries = [.. finalMap.Values];
        LoadedPath = cleaned;
        LastLoadInfo = $"{finalMap.Count:N0}건 로드됨 ({encoding.WebName})";
        return finalMap.Count;
    }

    /// <summary>
    /// Registers or updates a drug (e.g. non-reimbursed / uncoded drug like 콜민에이정 -> A06906591)
    /// DIRECTLY inside the configured HIRA drug master CSV file, preserving its original encoding and columns,
    /// and immediately reloads the in-memory index so future scans match it automatically.
    /// </summary>
    public DrugMasterUpsertResult UpsertDrugToMasterCsv(string? drugName, string? code)
    {
        string cleanName = StripNonReimbursedTag(drugName ?? string.Empty).Trim();
        string cleanCode = NormalizeAnyCode(code ?? string.Empty);

        if (cleanName.Length < 2)
        {
            return new DrugMasterUpsertResult(false, "약품명을 2글자 이상 입력해 주세요.", cleanName, cleanCode, string.Empty, LoadedCount, LastLoadInfo);
        }
        if (string.IsNullOrEmpty(cleanCode))
        {
            return new DrugMasterUpsertResult(false, "등록할 코드를 입력해 주세요.", cleanName, (code ?? string.Empty).Trim(), string.Empty, LoadedCount, LastLoadInfo);
        }

        lock (_csvWriteLock)
        {
            string? path = LoadedPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new DrugMasterUpsertResult(false, "먼저 우측 '약국 프로그램 · 저장소 설정'에서 심평원 약가마스터 CSV 경로를 지정하고 저장해 주세요.", cleanName, cleanCode, string.Empty, LoadedCount, LastLoadInfo);
            }

            try
            {
                Encoding enc = _loadedEncoding;
                var lines = File.ReadAllLines(path, enc).ToList();

                int codeCol = _loadedCodeCol;
                int nameCol = _loadedNameCol;
                int colCount = _loadedHeaderColCount;
                int startRow = _loadedHasHeader ? 1 : 0;

                string targetFullKey = NormalizeLookupKey(cleanName, stripParens: false);
                string targetBaseKey = NormalizeLookupKey(cleanName, stripParens: true);

                int exactEmptyRowIdx = -1;
                int exactSameNameRowIdx = -1;

                for (int i = startRow; i < lines.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    var cols = ParseCsvLine(lines[i]);
                    if (nameCol >= cols.Count) continue;

                    string rowName = cols[nameCol].Trim().Trim('"');
                    string rowFullKey = NormalizeLookupKey(rowName, stripParens: false);
                    string rowBaseKey = NormalizeLookupKey(rowName, stripParens: true);

                    bool nameMatch = rowName.Equals(cleanName, StringComparison.OrdinalIgnoreCase) ||
                                     (!string.IsNullOrEmpty(targetFullKey) && rowFullKey.Equals(targetFullKey, StringComparison.Ordinal)) ||
                                     (!string.IsNullOrEmpty(targetBaseKey) && rowBaseKey.Equals(targetBaseKey, StringComparison.Ordinal) &&
                                      rowName.Length <= cleanName.Length + 6);

                    if (!nameMatch) continue;

                    string existingCode = codeCol < cols.Count ? NormalizeAnyCode(cols[codeCol]) : string.Empty;
                    if (string.IsNullOrEmpty(existingCode))
                    {
                        exactEmptyRowIdx = i;
                        break;
                    }
                    if (rowName.Equals(cleanName, StringComparison.OrdinalIgnoreCase))
                    {
                        exactSameNameRowIdx = i;
                    }
                }

                string action;
                if (exactEmptyRowIdx >= 0)
                {
                    var cols = ParseCsvLine(lines[exactEmptyRowIdx]);
                    while (cols.Count <= Math.Max(codeCol, nameCol)) cols.Add(string.Empty);
                    cols[codeCol] = cleanCode;
                    lines[exactEmptyRowIdx] = FormatCsvLine(cols);
                    action = "기존 행 코드 채움";
                }
                else if (exactSameNameRowIdx >= 0)
                {
                    var cols = ParseCsvLine(lines[exactSameNameRowIdx]);
                    while (cols.Count <= Math.Max(codeCol, nameCol)) cols.Add(string.Empty);
                    cols[codeCol] = cleanCode;
                    lines[exactSameNameRowIdx] = FormatCsvLine(cols);
                    action = "기존 행 코드 수정";
                }
                else
                {
                    var newCols = new List<string>(colCount);
                    for (int c = 0; c < colCount; c++) newCols.Add(string.Empty);
                    newCols[nameCol] = cleanName;
                    newCols[codeCol] = cleanCode;
                    lines.Add(FormatCsvLine(newCols));
                    action = "신규 행 추가";
                }

                File.WriteAllLines(path, lines, enc);
                int total = LoadFromCsv(path);

                return new DrugMasterUpsertResult(
                    Success: true,
                    Message: $"약가마스터 CSV에 저장 완료 ({action}): '{cleanName}' → {cleanCode}",
                    DrugName: cleanName,
                    Code: cleanCode,
                    Action: action,
                    TotalLoadedCount: total,
                    LoadInfo: LastLoadInfo);
            }
            catch (IOException)
            {
                return new DrugMasterUpsertResult(
                    false,
                    "약가마스터 CSV 파일이 엑셀(한셀) 등에서 열려 있어 저장할 수 없습니다. 파일을 닫은 뒤 다시 등록해 주세요.",
                    cleanName,
                    cleanCode,
                    string.Empty,
                    LoadedCount,
                    LastLoadInfo);
            }
            catch (Exception ex)
            {
                return new DrugMasterUpsertResult(
                    false,
                    $"약가마스터 CSV 저장 실패: {ex.Message}",
                    cleanName,
                    cleanCode,
                    string.Empty,
                    LoadedCount,
                    LastLoadInfo);
            }
        }
    }

    /// <summary>
    /// Removes or clears a pharmacist-registered drug code from the loaded Drug Master CSV and reloads.
    /// </summary>
    public DrugMasterUpsertResult RemoveDrugFromMasterCsv(string? drugName, string? code)
    {
        string cleanName = StripNonReimbursedTag(drugName ?? string.Empty).Trim();
        string cleanCode = NormalizeAnyCode(code ?? string.Empty);

        lock (_csvWriteLock)
        {
            string? path = LoadedPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new DrugMasterUpsertResult(true, "마스터 CSV가 연결되어 있지 않아 목록에서만 제거했습니다.", cleanName, cleanCode, "목록 삭제", LoadedCount, LastLoadInfo);
            }

            try
            {
                Encoding enc = _loadedEncoding;
                var lines = File.ReadAllLines(path, enc).ToList();
                int startRow = _loadedHasHeader ? 1 : 0;
                int codeCol = _loadedCodeCol;
                int nameCol = _loadedNameCol;
                bool changed = false;

                for (int i = lines.Count - 1; i >= startRow; i--)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    var cols = ParseCsvLine(lines[i]);
                    if (nameCol >= cols.Count || codeCol >= cols.Count) continue;

                    string rowName = cols[nameCol].Trim().Trim('"');
                    string rowCode = NormalizeAnyCode(cols[codeCol]);
                    if (!rowName.Equals(cleanName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrEmpty(cleanCode) && !rowCode.Equals(cleanCode, StringComparison.OrdinalIgnoreCase)) continue;

                    // If this row only has name & code (an appended row), remove the entire row;
                    // if it's an existing HIRA row with other columns populated, clear only the code column.
                    bool hasOtherColumns = false;
                    for (int c = 0; c < cols.Count; c++)
                    {
                        if (c == nameCol || c == codeCol) continue;
                        if (!string.IsNullOrWhiteSpace(cols[c])) { hasOtherColumns = true; break; }
                    }

                    if (hasOtherColumns)
                    {
                        cols[codeCol] = string.Empty;
                        lines[i] = FormatCsvLine(cols);
                    }
                    else
                    {
                        lines.RemoveAt(i);
                    }
                    changed = true;
                }

                if (changed)
                {
                    File.WriteAllLines(path, lines, enc);
                }
                int total = LoadFromCsv(path);
                return new DrugMasterUpsertResult(true, $"약가마스터에서 제거 완료: '{cleanName}'", cleanName, cleanCode, "삭제", total, LastLoadInfo);
            }
            catch (IOException)
            {
                return new DrugMasterUpsertResult(false, "약가마스터 CSV 파일이 엑셀(한셀)에서 열려 있어 삭제할 수 없습니다. 파일을 닫고 다시 시도해 주세요.", cleanName, cleanCode, string.Empty, LoadedCount, LastLoadInfo);
            }
            catch (Exception ex)
            {
                return new DrugMasterUpsertResult(false, $"삭제 실패: {ex.Message}", cleanName, cleanCode, string.Empty, LoadedCount, LastLoadInfo);
            }
        }
    }

    public string? LookupName(string insuranceCode)
    {
        if (string.IsNullOrWhiteSpace(insuranceCode)) return null;
        return _byCode.TryGetValue(insuranceCode.Trim(), out var entry) ? entry.OfficialName : null;
    }

    /// <summary>
    /// 글자로 읽은 약 이름이 그 청구코드의 약가마스터 이름과 얼마나 같은지 (0~1). 코드가 마스터에 없으면 -1.
    /// 빠른 길(윈도 글자 읽기 결과를 바로 쓸지)을 정할 때, 코드 숫자를 잘못 읽어 다른 약 코드가 된 경우를 걸러낸다.
    /// </summary>
    public double NameSimilarityToCode(string insuranceCode, string ocrDrugName)
    {
        if (string.IsNullOrWhiteSpace(insuranceCode)) return -1;
        if (!_byCode.TryGetValue(NormalizeAnyCode(insuranceCode), out var entry)) return -1;
        string ocrHangul = NormalizeHangulCore(ocrDrugName ?? string.Empty);
        if (ocrHangul.Length == 0) return 0;
        return ComputeNameSimilarity(ocrHangul, entry.NormalizedHangulName,
            ExtractStrengthSignature(ocrDrugName ?? string.Empty), entry.SpecNumbers);
    }

    public bool ContainsCode(string insuranceCode) =>
        !string.IsNullOrWhiteSpace(insuranceCode) && _byCode.ContainsKey(insuranceCode.Trim());

    /// <summary>
    /// Cross-checks an OCR drug row against the local HIRA / pharmacy drug master CSV:
    /// 1) Exact code hit (9-digit numeric OR alphanumeric code like A06906591) -> returns official name (&lt;0.001ms).
    /// 2) Code missing (including non-reimbursed / uncoded drugs like "(비급여)콜민에이정") ->
    ///    looks up directly by drug name in the Master CSV (exact name index first, then high-confidence match).
    /// 3) 9-digit numeric code with 1-2 digit OCR typo -> recovers exact HIRA code via Hamming distance + name similarity.
    /// 4) Broken leading digits next to drug name -> recovers exact HIRA code via Levenshtein + name similarity.
    /// </summary>
    public DrugRecoveryResult? VerifyOrRecoverDrug(string ocrCode, string ocrDrugName)
    {
        var byCode = _byCode;
        var entries = _entries;
        if (byCode.Count == 0) return null;

        string cleanCode = NormalizeMasterCode(ocrCode ?? string.Empty);

        // 1. Exact code hit in Master CSV (numeric 9-digit OR alphanumeric like A06906591)
        if (!string.IsNullOrEmpty(cleanCode) && byCode.TryGetValue(cleanCode, out var exact))
        {
            return new DrugRecoveryResult(exact.Code, exact.OfficialName, CodeWasCorrected: false, Detail: "정확 일치");
        }

        // 2. Code missing/empty -> Look up by drug name directly from Master CSV (works for 비급여/코드없는 약제!)
        if (string.IsNullOrEmpty(cleanCode) && !string.IsNullOrWhiteSpace(ocrDrugName))
        {
            var byNameHit = FindByDrugName(ocrDrugName);
            if (byNameHit is not null)
            {
                return new DrugRecoveryResult(
                    byNameHit.Code,
                    byNameHit.OfficialName,
                    CodeWasCorrected: true,
                    Detail: $"마스터 자동매칭 → {byNameHit.Code} ({byNameHit.OfficialName})",
                    MatchedByName: true);
            }
        }

        // Safety: for remaining broken-digit typo heuristics, skip explicitly marked 비급여 drugs
        if ((ocrDrugName ?? string.Empty).Contains("비급여", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string ocrHangul = NormalizeHangulCore(ocrDrugName ?? string.Empty);
        string ocrStrength = ExtractStrengthSignature(ocrDrugName ?? string.Empty);

        // 3. OCR produced a 9-digit numeric code that doesn't exist in HIRA (likely 1-2 digit OCR misread)
        if (cleanCode.Length == 9 && cleanCode.All(char.IsDigit) && ocrHangul.Length >= 2)
        {
            DrugMasterEntry? best = null;
            double bestScore = 0;
            double secondScore = 0;
            int bestDist = 99;

            foreach (var entry in entries)
            {
                if (entry.Code.Length != 9 || !entry.Code.All(char.IsDigit)) continue;
                int dist = HammingDistance9(cleanCode, entry.Code);
                if (dist > 2) continue;

                double nameSim = ComputeNameSimilarity(ocrHangul, entry.NormalizedHangulName, ocrStrength, entry.SpecNumbers);
                if (dist == 1 && nameSim < 0.34) continue;
                if (dist == 2 && nameSim < 0.56) continue;

                double score = nameSim + (dist == 1 ? 0.55 : 0.25);
                if (score > bestScore)
                {
                    secondScore = bestScore;
                    bestScore = score;
                    best = entry;
                    bestDist = dist;
                }
                else if (score > secondScore)
                {
                    secondScore = score;
                }
            }

            if (best is not null && (bestScore - secondScore >= 0.12 || bestDist == 1 && bestScore >= 0.95))
            {
                return new DrugRecoveryResult(
                    best.Code,
                    best.OfficialName,
                    CodeWasCorrected: true,
                    Detail: $"{cleanCode} → {best.Code} ({best.OfficialName})");
            }
        }

        // 4. Code missing, but leading token of ocrDrugName contains partial digits (e.g., "62800580 비니스틴캡슐")
        if (cleanCode.Length != 9 && ocrHangul.Length >= 3)
        {
            string leadingDigits = ExtractLeadingBrokenDigits(ocrDrugName ?? string.Empty);
            if (leadingDigits.Length >= 5 && leadingDigits.Length <= 10)
            {
                DrugMasterEntry? best = null;
                double bestScore = 0;
                double secondScore = 0;

                foreach (var entry in entries)
                {
                    if (entry.Code.Length != 9 || !entry.Code.All(char.IsDigit)) continue;
                    int editDist = BoundedLevenshtein(leadingDigits, entry.Code, maxDist: 3);
                    if (editDist > 3) continue;
                    // For short 5-6 digit fragments, require strong prefix/substring match
                    if (leadingDigits.Length <= 6 && !entry.Code.StartsWith(leadingDigits[..4], StringComparison.Ordinal))
                        continue;

                    double nameSim = ComputeNameSimilarity(ocrHangul, entry.NormalizedHangulName, ocrStrength, entry.SpecNumbers);
                    if (nameSim < 0.45) continue;

                    double codeSim = 1.0 - (editDist / 9.0);
                    double score = nameSim * 0.65 + codeSim * 0.35;

                    if (score > bestScore)
                    {
                        secondScore = bestScore;
                        bestScore = score;
                        best = entry;
                    }
                    else if (score > secondScore)
                    {
                        secondScore = score;
                    }
                }

                if (best is not null && bestScore >= 0.68 && (bestScore - secondScore >= 0.10))
                {
                    return new DrugRecoveryResult(
                        best.Code,
                        best.OfficialName,
                        CodeWasCorrected: true,
                        Detail: $"누락 코드 복원 → {best.Code} ({best.OfficialName})");
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Looks up a drug code by drug name directly from the loaded Drug Master CSV.
    /// Supports exact full/base name hits (&lt;0.01ms) and high-confidence containment matching (strictly checking dosage strength).
    /// </summary>
    public DrugMasterEntry? FindByDrugName(string ocrDrugName)
    {
        if (string.IsNullOrWhiteSpace(ocrDrugName) || _entries.Length == 0) return null;

        string stripped = StripNonReimbursedTag(ocrDrugName);
        string fullKey = NormalizeLookupKey(stripped, stripParens: false);
        string baseKey = NormalizeLookupKey(stripped, stripParens: true);
        string ocrStrength = ExtractStrengthSignature(stripped);

        if (fullKey.Length < 2 && baseKey.Length < 2) return null;

        // 1. Exact full normalized name match (e.g., "콜민에이정" == "콜민에이정")
        if (fullKey.Length >= 2 && _byFullName.TryGetValue(fullKey, out var fullHits))
        {
            var picked = PickBestCandidateByStrength(fullHits, ocrStrength);
            if (picked is not null) return picked;
        }

        // 2. Exact base name match (before '(' / '/', e.g. "콜민에이정" vs "콜민에이정(10정)")
        if (baseKey.Length >= 2 && _byBaseName.TryGetValue(baseKey, out var baseHits))
        {
            var picked = PickBestCandidateByStrength(baseHits, ocrStrength);
            if (picked is not null) return picked;
        }

        // 3. Exact match where OCR full name contains a registered base name (e.g. OCR "콜민에이정 10T" vs master "콜민에이정")
        string ocrHangul = NormalizeHangulCore(stripped);
        if (ocrHangul.Length < 3) return null;

        DrugMasterEntry? best = null;
        double bestScore = 0;
        double secondScore = 0;

        foreach (var entry in _entries)
        {
            if (entry.BaseLookupKey.Length < 3) continue;

            // Never match if both specify dosage strength and they disagree (e.g., 500mg vs 250mg)
            if (!string.IsNullOrEmpty(ocrStrength) && !string.IsNullOrEmpty(entry.SpecNumbers) &&
                !ocrStrength.Equals(entry.SpecNumbers, StringComparison.Ordinal))
            {
                continue;
            }

            bool containsMatch =
                (baseKey.Length >= 3 && entry.BaseLookupKey.Length >= 3 &&
                 (baseKey.Contains(entry.BaseLookupKey, StringComparison.Ordinal) ||
                  entry.BaseLookupKey.Contains(baseKey, StringComparison.Ordinal)));

            double sim = ComputeNameSimilarity(ocrHangul, entry.NormalizedHangulName, ocrStrength, entry.SpecNumbers);
            if (containsMatch) sim = Math.Min(1.0, sim + 0.08);

            if (sim < 0.84) continue;

            if (sim > bestScore)
            {
                secondScore = bestScore;
                bestScore = sim;
                best = entry;
            }
            else if (sim > secondScore)
            {
                secondScore = sim;
            }
        }

        if (best is not null && (bestScore >= 0.94 || bestScore - secondScore >= 0.12))
        {
            return best;
        }

        return null;
    }

    private static DrugMasterEntry? PickBestCandidateByStrength(List<DrugMasterEntry> candidates, string ocrStrength)
    {
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1)
        {
            var only = candidates[0];
            if (!string.IsNullOrEmpty(ocrStrength) && !string.IsNullOrEmpty(only.SpecNumbers) &&
                !ocrStrength.Equals(only.SpecNumbers, StringComparison.Ordinal))
            {
                return null;
            }
            return only;
        }

        if (!string.IsNullOrEmpty(ocrStrength))
        {
            var exactStrength = candidates.Where(c => c.SpecNumbers.Equals(ocrStrength, StringComparison.Ordinal)).ToList();
            if (exactStrength.Count > 0) return exactStrength[^1];
        }

        // Prefer the last entry (most recently registered / appended row in master CSV)
        return candidates[^1];
    }

    private static bool TryDetectHeaderColumns(
        List<string> cols,
        out int codeCol,
        out int nameCol,
        out int cancelCol)
    {
        codeCol = -1;
        nameCol = -1;
        cancelCol = -1;

        for (int i = 0; i < cols.Count; i++)
        {
            string h = Regex.Replace(cols[i].Trim().Trim('"'), @"\s+", string.Empty);

            // Insurance / EDI 9-digit code column (explicitly exclude 13-digit 표준코드/대표코드 & 일반명코드 & 품목기준코드)
            if (codeCol < 0 &&
                (h.Contains("제품코드") || h.Contains("약가코드") || h.Contains("보험코드") || h.Contains("청구코드") ||
                 h.Equals("EDI코드", StringComparison.OrdinalIgnoreCase) || h.Equals("EDI", StringComparison.OrdinalIgnoreCase)) &&
                !h.Contains("표준코드") && !h.Contains("대표코드") && !h.Contains("일반명") && !h.Contains("품목기준"))
            {
                codeCol = i;
            }

            if (nameCol < 0 &&
                (h.Contains("한글상품명") || h.Contains("품목명") || h.Contains("제품명") || h.Contains("약품명") || h.Contains("상품명")))
            {
                nameCol = i;
            }

            if (cancelCol < 0 && h.Contains("취소일자"))
            {
                cancelCol = i;
            }
        }

        return codeCol >= 0 && nameCol >= 0;
    }

    /// <summary>
    /// 약사님이 직접 넣는 코드(마스터등록·CSV 읽기): 무엇이든 받는다(2026-12-11 약사님 "뭘 써도 다 입력 가능").
    /// 빈 값, 30자 넘는 값, 엑셀이 숫자를 망가뜨린 모양(8.8E+12)만 거른다.
    /// 처방전 글자 읽기 결과는 여전히 NormalizeMasterCode(엄격)로 본다 — 잘못 읽은 글자가 코드로 들어가지 않게.
    /// </summary>
    private static string NormalizeAnyCode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string c = raw.Trim().Trim('"').Trim();
        if (c.Length == 0 || c.Length > 30) return string.Empty;
        if (c.Any(char.IsControl)) return string.Empty;
        if (Regex.IsMatch(c, @"^\d+(\.\d+)?[Ee]\+\d+$")) return string.Empty;
        return c.ToUpperInvariant();
    }

    private static string NormalizeMasterCode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string c = raw.Trim().Trim('"');

        // Reject Excel scientific notation (e.g. 8.8E+12) or non-code text
        if (c.Contains('.') || c.Contains('+') || c.Contains(' ')) return string.Empty;

        // Standard 9-digit HIRA EDI code (e.g. 649505120)
        if (c.Length == 9 && c.All(char.IsDigit)) return c;

        // Alphanumeric HIRA / pharmacy drug code (e.g. A06906591, E01230451, custom U Pharm code, or hyphen code like A-CL)
        if (RxScanner.Models.PrescriptionDrugItem.IsValidCustomPharmacyCode(c))
            return c.ToUpperInvariant();

        return string.Empty;
    }

    public static string FormatCsvLine(IEnumerable<string> cols)
    {
        return string.Join(",", cols.Select(c =>
        {
            string val = c ?? string.Empty;
            if (val.Contains(',') || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
            {
                return $"\"{val.Replace("\"", "\"\"")}\"";
            }
            return val;
        }));
    }

    private static string StripNonReimbursedTag(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string cleaned = Regex.Replace(name, @"^\s*(?:[\(\[\{]?\s*비급여\s*[\)\]\}]?)\s*", string.Empty, RegexOptions.IgnoreCase);
        return cleaned.Trim();
    }

    private static string NormalizeLookupKey(string name, bool stripParens)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string s = StripNonReimbursedTag(name);
        if (stripParens)
        {
            int paren = s.IndexOf('(');
            if (paren > 1) s = s[..paren];
            int under = s.IndexOf('_');
            if (under > 1) s = s[..under];
            int slash = s.IndexOf('/');
            if (slash > 1) s = s[..slash];
        }

        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if ((c >= '가' && c <= '힣') || (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    internal static Encoding DetectCsvEncoding(string path)
    {
        byte[] sample = new byte[65536];
        int read;
        using (var fs = File.OpenRead(path))
        {
            read = fs.Read(sample, 0, sample.Length);
        }

        if (read >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
            return Encoding.UTF8;

        // Trim up to 3 trailing bytes in case sample ended mid-UTF8-sequence
        int safeLen = read;
        while (safeLen > 0 && (sample[safeLen - 1] & 0xC0) == 0x80 && read - safeLen < 3)
            safeLen--;
        if (safeLen > 0 && (sample[safeLen - 1] & 0x80) != 0 && safeLen == read)
            safeLen--;

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            strictUtf8.GetString(sample, 0, Math.Max(0, safeLen));
            return Encoding.UTF8;
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(949); // Korean CP949 / EUC-KR
        }
    }

    /// <summary>RFC-4180 CSV line parser handling quoted fields containing commas (e.g. "한약재, 갈근").</summary>
    public static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>(16);
        var sb = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }
        }

        result.Add(sb.ToString());
        return result;
    }

    private static string NormalizeHangulCore(string name)
    {
        string cleaned = StripNonReimbursedTag(name);
        // Strip parenthesized ingredient/packaging notes & trailing "/1정" for clean brand-name comparison
        int paren = cleaned.IndexOf('(');
        string head = paren > 1 ? cleaned[..paren] : cleaned;
        int slash = head.IndexOf('/');
        if (slash > 1) head = head[..slash];

        var sb = new StringBuilder(head.Length);
        foreach (char c in head)
        {
            if (c >= '가' && c <= '힣')
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string ExtractStrengthSignature(string name)
    {
        var matches = Regex.Matches(name, @"\d+(?:\.\d+)?(?=\s*(?:mg|밀리그램|mcg|ug|g|그램|ml|%|iu|정|캡슐))", RegexOptions.IgnoreCase);
        if (matches.Count == 0) return string.Empty;
        return string.Join("|", matches.Select(m => m.Value));
    }

    private static string ExtractLeadingBrokenDigits(string ocrDrugName)
    {
        var first = ocrDrugName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (first.Length > 14) first = first[..14];
        string digits = new(first
            .Replace('O', '0').Replace('o', '0')
            .Replace('l', '1').Replace('I', '1')
            .Replace("이", "01")
            .Where(char.IsDigit).ToArray());
        return digits;
    }

    private static double ComputeNameSimilarity(string a, string b, string strengthA, string strengthB)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a.Equals(b, StringComparison.Ordinal)) return 1.0;

        // Character bigram Dice coefficient + prefix bonus + dosage strength agreement
        double dice = BigramDice(a, b);
        double prefixBonus = (a.Length >= 2 && b.Length >= 2 && a[..2] == b[..2]) ? 0.14 : 0.0;
        double containBonus = (a.Length >= 3 && (b.Contains(a) || a.Contains(b))) ? 0.15 : 0.0;

        double strengthAdj = 0.0;
        if (!string.IsNullOrEmpty(strengthA) && !string.IsNullOrEmpty(strengthB))
        {
            strengthAdj = strengthA.Equals(strengthB, StringComparison.Ordinal) ? 0.12 : -0.25;
        }

        return Math.Clamp(dice + prefixBonus + containBonus + strengthAdj, 0.0, 1.0);
    }

    private static double BigramDice(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2)
            return a.Intersect(b).Any() ? 0.4 : 0.0;

        int matches = 0;
        int total = (a.Length - 1) + (b.Length - 1);
        Span<bool> used = b.Length <= 64 ? stackalloc bool[b.Length - 1] : new bool[b.Length - 1];

        for (int i = 0; i < a.Length - 1; i++)
        {
            char c1 = a[i], c2 = a[i + 1];
            for (int j = 0; j < b.Length - 1; j++)
            {
                if (!used[j] && b[j] == c1 && b[j + 1] == c2)
                {
                    used[j] = true;
                    matches++;
                    break;
                }
            }
        }

        return (2.0 * matches) / total;
    }

    private static int HammingDistance9(string a, string b)
    {
        int d = 0;
        for (int i = 0; i < 9; i++)
        {
            if (a[i] != b[i]) d++;
        }
        return d;
    }

    private static int BoundedLevenshtein(string s, string t, int maxDist)
    {
        int n = s.Length, m = t.Length;
        if (Math.Abs(n - m) > maxDist) return maxDist + 1;

        Span<int> prev = stackalloc int[m + 1];
        Span<int> curr = stackalloc int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            int rowMin = curr[0];
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                int v = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
                curr[j] = v;
                if (v < rowMin) rowMin = v;
            }
            if (rowMin > maxDist) return maxDist + 1;
            curr.CopyTo(prev);
        }
        return prev[m];
    }
}
