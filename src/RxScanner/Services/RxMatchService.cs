using RxScanner.Models;

namespace RxScanner.Services;

public enum RxMatchKind
{
    /// <summary>처방전에 있는 제품</summary>
    Match,
    /// <summary>처방전에 없는 제품</summary>
    NotInPrescription,
    /// <summary>약가 목록에 없는 바코드</summary>
    UnknownBarcode,
    /// <summary>아직 인식된 처방전이 없음</summary>
    NoPrescription
}

public sealed record RxMatchResult(RxMatchKind Kind, string PatientName, string ProductName, string InsuranceCode, bool IsPrescriptionDrug);

/// <summary>
/// 가장 최근에 인식한 처방전을 기억해 두고, 바코드로 찍은 제품의 보험코드가 그 처방전에 있는지 본다
/// (2026-12-12 약사님 요청). 환자 정보는 메모리에만 두고 기록 파일에 쓰지 않는다.
/// </summary>
public sealed class RxMatchService
{
    private readonly BarcodeProductIndex _index;
    private volatile PrescriptionData? _latest;

    public RxMatchService(BarcodeProductIndex index) => _index = index;

    public PrescriptionData? Latest => _latest;

    public void SetLatest(PrescriptionData? rx)
    {
        if (rx is not null) _latest = rx;
    }

    public RxMatchResult Check(string? scannedBarcode) => Check(_latest, _index.Find(scannedBarcode));

    public static RxMatchResult Check(PrescriptionData? rx, BarcodeProduct? product)
    {
        string patient = rx?.PatientName?.Trim() ?? string.Empty;
        if (product is null)
            return new RxMatchResult(rx is null ? RxMatchKind.NoPrescription : RxMatchKind.UnknownBarcode, patient, string.Empty, string.Empty, false);
        if (rx is null)
            return new RxMatchResult(RxMatchKind.NoPrescription, patient, product.Name, product.InsuranceCode, product.IsPrescriptionDrug);

        bool match = false;
        if (product.InsuranceCode.Length > 0)
        {
            match = rx.Drugs.Any(d => string.Equals(d.InsuranceCode?.Trim(), product.InsuranceCode, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            // 보험코드가 없는 제품(비급여): 처방전의 약 이름과 같은지로 본다(띄어쓰기·괄호 무시).
            string key = NameKey(product.Name);
            match = key.Length >= 3 && rx.Drugs.Any(d => NameKey(d.MasterDrugName).Equals(key, StringComparison.Ordinal) || NameKey(d.DrugName).Equals(key, StringComparison.Ordinal));
        }

        return new RxMatchResult(match ? RxMatchKind.Match : RxMatchKind.NotInPrescription, patient, product.Name, product.InsuranceCode, product.IsPrescriptionDrug);
    }

    private static string NameKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var sb = new System.Text.StringBuilder(name.Length);
        int depth = 0;
        foreach (char ch in name)
        {
            if (ch is '(' or '（') { depth++; continue; }
            if (ch is ')' or '）') { if (depth > 0) depth--; continue; }
            if (depth > 0 || char.IsWhiteSpace(ch) || ch == '_') continue;
            sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }
}
