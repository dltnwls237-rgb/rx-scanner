using RxScanner.Models;

namespace RxScanner.Services;

public sealed record LabelDraftProduct(string Name, string Code, string? ItemSeq, string? DbUsage, string Frequency);

public sealed record LabelDraft(string NameLine, string UsageText, string? QrUrl, List<LabelDraftProduct> Products);

/// <summary>
/// 가장 최근 처방전으로 환자 라벨의 처음 내용을 만든다 (2026-12-12 약사님 요청).
/// 라벨: 환자 성함 · 용법 · QR(제품 설명서). QR 주소에는 제품의 품목기준코드와 약국 번호만 들어가고 환자 정보는 들어가지 않는다.
/// 약국 번호(2026-12-12)는 사이트 관리자 화면에서 약국별 QR 방문 수를 세는 데만 쓴다(이 프로그램에는 통계를 보여 주지 않음).
/// </summary>
public static class LabelDraftBuilder
{
    /// <summary>QR 주소 앞부분. 대문자·숫자만 쓰면 QR이 작아진다.</summary>
    public const string QrBase = "HTTPS://PHARMACYINFO.CO.KR/RX/";

    public static LabelDraft Build(PrescriptionData rx, AppSettings settings, BarcodeProductIndex index)
    {
        var products = new List<LabelDraftProduct>();
        foreach (var d in rx.Drugs)
        {
            string name = !string.IsNullOrWhiteSpace(d.MasterDrugName) ? d.MasterDrugName!.Trim() : (d.DrugName ?? string.Empty).Trim();
            string code = (d.InsuranceCode ?? string.Empty).Trim();
            if (name.Length == 0 && code.Length == 0) continue;
            var usage = LabelUsageComposer.FindUsage(d, settings.ProductUsages);
            products.Add(new LabelDraftProduct(name, code, index.FindItemSeq(code), usage?.Usage, (d.DailyFrequency ?? string.Empty).Trim()));
        }

        string patient = (rx.PatientName ?? string.Empty).Trim();
        string nameLine = patient.Length > 0 ? patient + (settings.LabelPrint.NameSuffix ?? string.Empty) : string.Empty;
        string usageText = LabelUsageComposer.ToText(LabelUsageComposer.Compose(rx, settings.ProductUsages));
        return new LabelDraft(nameLine, usageText, BuildQrUrl(products.Select(p => p.ItemSeq), PharmacyTag.Resolve(settings)), products);
    }

    /// <summary>품목기준코드들로 QR 주소를 만든다(같은 코드는 한 번, 최대 20개). 하나도 없으면 null.
    /// 약국 번호가 있으면 끝에 "/{번호}"(예: …/RX/200000001-200000003/1).</summary>
    public static string? BuildQrUrl(IEnumerable<string?> itemSeqs, string? pharmacyId = null)
    {
        var list = itemSeqs
            .Where(s => !string.IsNullOrWhiteSpace(s) && s!.Trim().All(char.IsDigit))
            .Select(s => s!.Trim())
            .Distinct()
            .Take(20)
            .ToList();
        if (list.Count == 0) return null;
        string url = QrBase + string.Join("-", list);
        return PharmacyTag.IsValid(pharmacyId) ? url + "/" + pharmacyId!.Trim() : url;
    }
}
