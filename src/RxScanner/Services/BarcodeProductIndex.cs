using System.Text.RegularExpressions;

namespace RxScanner.Services;

/// <summary>바코드(표준코드)로 찾은 제품 한 개.</summary>
public sealed record BarcodeProduct(string Barcode, string InsuranceCode, string Name, string ItemSeq, string Kind)
{
    /// <summary>전문의약품인지(약가마스터 '전문일반구분').</summary>
    public bool IsPrescriptionDrug => Kind.Contains("전문", StringComparison.Ordinal);
}

/// <summary>
/// 심평원 약가마스터(의약품표준코드) CSV에서 "바코드(표준코드 13자리) → 보험코드(제품코드 9자리)·상품명·품목기준코드"를 찾는다
/// (2026-12-12 약사님 요청: 바코드로 찍은 제품이 처방전의 보험코드와 맞는지 확인).
/// 100% 이 PC 안에서만 찾는다.
/// </summary>
public sealed class BarcodeProductIndex
{
    private volatile Dictionary<string, BarcodeProduct> _byBarcode = new(StringComparer.Ordinal);
    private volatile Dictionary<string, string> _itemSeqByInsuranceCode = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _byBarcode.Count;

    /// <summary>CSV를 읽는다. 표준코드 칸이 없는 파일이면 0.</summary>
    public int LoadFromCsv(string? csvPath)
    {
        string cleaned = (csvPath ?? string.Empty).Trim().Trim('"');
        if (cleaned.Length == 0 || !File.Exists(cleaned)) return 0;

        var encoding = DrugMasterService.DetectCsvEncoding(cleaned);
        using var reader = new StreamReader(cleaned, encoding, detectEncodingFromByteOrderMarks: true);
        return LoadFromLines(ReadLines(reader));
    }

    private static IEnumerable<string> ReadLines(TextReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>시험용: 줄 목록에서 읽는다(첫 줄 = 머리글).</summary>
    public int LoadFromLines(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, BarcodeProduct>(StringComparer.Ordinal);
        int barcodeCol = -1, repCol = -1, ediCol = -1, nameCol = -1, itemCol = -1, kindCol = -1, cancelCol = -1;
        bool header = false;
        var cancelledCodes = new HashSet<string>(StringComparer.Ordinal);
        var itemSeqs = new Dictionary<string, (string ItemSeq, bool Cancelled)>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cols = DrugMasterService.ParseCsvLine(raw);
            if (!header)
            {
                header = true;
                for (int i = 0; i < cols.Count; i++)
                {
                    string h = Regex.Replace(cols[i].Trim().Trim('"'), @"\s+", string.Empty);
                    if (h == "표준코드") barcodeCol = i;
                    else if (h == "대표코드") repCol = i;
                    else if (h.StartsWith("제품코드", StringComparison.Ordinal)) ediCol = i;
                    else if (h == "한글상품명") nameCol = i;
                    else if (h == "품목기준코드") itemCol = i;
                    else if (h == "전문일반구분") kindCol = i;
                    else if (h == "취소일자") cancelCol = i;
                }
                if (barcodeCol < 0 || nameCol < 0) return 0; // 표준코드가 없는 단순 CSV
                continue;
            }

            string Col(int i) => i >= 0 && i < cols.Count ? cols[i].Trim().Trim('"') : string.Empty;

            string name = Col(nameCol);
            if (name.Length == 0) continue;
            bool cancelled = Col(cancelCol).Length > 0;
            var product = new BarcodeProduct(string.Empty, Col(ediCol), name, Col(itemCol), Col(kindCol));

            // 보험코드 → 품목기준코드 (라벨 QR의 제품 설명서 주소에 씀). 취소 안 된 줄 먼저.
            if (product.InsuranceCode.Length > 0 && product.ItemSeq.Length > 0 &&
                (!itemSeqs.TryGetValue(product.InsuranceCode, out var seq) || (seq.Cancelled && !cancelled)))
            {
                itemSeqs[product.InsuranceCode] = (product.ItemSeq, cancelled);
            }

            foreach (string code in new[] { Col(barcodeCol), Col(repCol) })
            {
                if (code.Length != 13 || !code.All(char.IsDigit)) continue;
                // 같은 바코드가 여러 줄이면: 취소 안 된 줄 먼저, 그다음 보험코드가 있는 줄 먼저
                if (map.TryGetValue(code, out var old))
                {
                    bool oldCancelled = cancelledCodes.Contains(code);
                    bool better = (oldCancelled && !cancelled) ||
                                  (oldCancelled == cancelled && old.InsuranceCode.Length == 0 && product.InsuranceCode.Length > 0);
                    if (!better) continue;
                }
                map[code] = product with { Barcode = code };
                if (cancelled) cancelledCodes.Add(code); else cancelledCodes.Remove(code);
            }
        }

        _byBarcode = map;
        _itemSeqByInsuranceCode = itemSeqs.ToDictionary(kv => kv.Key, kv => kv.Value.ItemSeq, StringComparer.OrdinalIgnoreCase);
        return map.Count;
    }

    /// <summary>보험코드(9자리)로 품목기준코드를 찾는다. 없으면 null.</summary>
    public string? FindItemSeq(string? insuranceCode)
    {
        string code = (insuranceCode ?? string.Empty).Trim();
        return code.Length > 0 && _itemSeqByInsuranceCode.TryGetValue(code, out string? seq) ? seq : null;
    }

    public BarcodeProduct? Find(string? scanned)
    {
        string? code = NormalizeBarcode(scanned);
        return code is not null && _byBarcode.TryGetValue(code, out var p) ? p : null;
    }

    /// <summary>
    /// 리더기가 보낸 글자에서 13자리 상품 바코드를 꺼낸다.
    /// 일자 바코드(13자리), 앞에 0이 붙은 14자리, 2D(GS1 DataMatrix: 01 + 14자리 + 유효기간·제조번호…) 모두.
    /// </summary>
    public static string? NormalizeBarcode(string? scanned)
    {
        if (string.IsNullOrWhiteSpace(scanned)) return null;
        string s = scanned.Trim();
        if (s.StartsWith("]d2", StringComparison.OrdinalIgnoreCase) || s.StartsWith("]C1", StringComparison.OrdinalIgnoreCase)) s = s[3..];
        s = s.Replace("(01)", "01", StringComparison.Ordinal);

        int lead = 0;
        while (lead < s.Length && char.IsDigit(s[lead])) lead++;
        string digits = s[..lead];

        // 2026-12-12: 끝자리 검산 숫자가 틀린 값(리더기가 잘못 읽었거나 중간이 잘린 2D)은 버린다 → '모르는 바코드'로 조용히.
        if (digits.Length == 13 && s.Length == 13) return IsValidGtin(digits) ? digits : null;
        if (digits.Length == 14 && s.Length == 14 && digits[0] == '0') return IsValidGtin(digits) ? digits[1..] : null;
        if (digits.Length >= 16 && digits.StartsWith("01", StringComparison.Ordinal))
        {
            string gtin = digits.Substring(2, 14);
            return gtin[0] == '0' && IsValidGtin(gtin) ? gtin[1..] : null;
        }
        return null;
    }

    /// <summary>GTIN(13·14자리) 끝자리 검산 숫자가 맞는지.</summary>
    public static bool IsValidGtin(string digits)
    {
        if (digits.Length is not (13 or 14) || !digits.All(char.IsDigit)) return false;
        string p = digits.PadLeft(14, '0');
        int sum = 0;
        for (int i = 0; i < 13; i++) sum += (p[i] - '0') * (i % 2 == 0 ? 3 : 1);
        return (10 - sum % 10) % 10 == p[13] - '0';
    }
}
