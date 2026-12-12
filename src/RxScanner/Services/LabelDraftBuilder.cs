using RxScanner.Models;

namespace RxScanner.Services;

public sealed record LabelDraftProduct(string Name, string Code, string? ItemSeq, string? DbUsage, string Frequency);

public sealed record LabelDraft(string NameLine, string UsageText, string? QrUrl, List<LabelDraftProduct> Products);

/// <summary>
/// 가장 최근 처방전으로 환자 라벨의 처음 내용을 만든다 (2026-12-12 약사님 요청).
/// 라벨: 환자 성함 · 용법 · QR(제품 설명서). QR 주소에는 제품의 품목기준코드만 들어가고 환자·약국 정보는 들어가지 않는다.
/// QR이 여는 사이트는 설정에서 바꿀 수 있다(QrSiteAddress, 기본 약꼭꼭).
/// </summary>
public static class LabelDraftBuilder
{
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
        return new LabelDraft(nameLine, usageText, BuildQrUrl(products.Select(p => p.ItemSeq), settings.QrSiteAddress), products);
    }

    /// <summary>품목기준코드들로 QR 주소를 만든다(같은 코드는 한 번, 최대 20개). 하나도 없으면 null.
    /// siteAddress는 설정의 QR 사이트 주소(비우면 약꼭꼭).</summary>
    public static string? BuildQrUrl(IEnumerable<string?> itemSeqs, string? siteAddress = null)
    {
        var list = itemSeqs
            .Where(s => !string.IsNullOrWhiteSpace(s) && s!.Trim().All(char.IsDigit))
            .Select(s => s!.Trim())
            .Distinct()
            .Take(20)
            .ToList();
        return list.Count == 0 ? null : QrSiteAddress.Build(QrSiteAddress.Template(siteAddress), list);
    }
}
