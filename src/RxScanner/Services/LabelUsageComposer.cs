using RxScanner.Models;

namespace RxScanner.Services;

/// <summary>라벨에 찍을 용법 한 덩어리. ProductName이 있으면 그 위에 "[제품명]" 줄을 찍는다.</summary>
public sealed record LabelUsageBlock(string? ProductName, string Usage);

/// <summary>
/// 환자 라벨의 용법 줄을 만든다 (2026-12-12 약사님 규칙).
/// - 처방전 약의 1일 투여횟수 중 가장 큰 숫자로 "1일 N회" (모두 2번이면 1일 2회, 하나만 3번이면 1일 3회).
/// - 제품별 용법 DB에 있는 제품이 처방전에 있고 그 용법이 위 용법과 다르면, "[제품명]" 아래에 그 용법을 따로.
/// </summary>
public static class LabelUsageComposer
{
    public static List<LabelUsageBlock> Compose(PrescriptionData rx, IReadOnlyList<ProductUsage>? usageDb)
    {
        var blocks = new List<LabelUsageBlock>();
        var special = new List<(string Name, string Usage)>();
        int max = 0;
        int generalDrugs = 0;

        foreach (var drug in rx.Drugs)
        {
            var hit = FindUsage(drug, usageDb);
            if (hit is not null)
            {
                string name = FirstNonEmpty(hit.ProductName, drug.MasterDrugName, drug.DrugName);
                special.Add((name, Clean(hit.Usage)));
                continue;
            }

            generalDrugs++;
            if (TryFrequency(drug.DailyFrequency, out int f) && f > max) max = f;
        }

        // DB에 없는 약이 하나도 없으면(모두 DB 제품) 처방전의 횟수 전체에서 가장 큰 숫자를 쓴다.
        if (generalDrugs == 0)
        {
            foreach (var drug in rx.Drugs)
                if (TryFrequency(drug.DailyFrequency, out int f) && f > max) max = f;
        }

        string general = max > 0 ? $"1일 {max}회" : string.Empty;
        if (general.Length > 0 && (generalDrugs > 0 || special.Count == 0 || special.All(s => Same(s.Usage, general))))
            blocks.Add(new LabelUsageBlock(null, general));

        foreach (var (name, usage) in special)
        {
            if (usage.Length == 0) continue;
            if (blocks.Count > 0 && blocks[0].ProductName is null && Same(usage, blocks[0].Usage)) continue; // 다른 약과 용법이 같으면 따로 안 찍음
            if (blocks.Any(b => b.ProductName == name && Same(b.Usage, usage))) continue;
            blocks.Add(new LabelUsageBlock(name, usage));
        }

        return blocks;
    }

    /// <summary>라벨에 찍을 글 한 덩어리로 (줄바꿈으로 나눔).</summary>
    public static string ToText(IEnumerable<LabelUsageBlock> blocks)
    {
        var lines = new List<string>();
        foreach (var b in blocks)
        {
            if (!string.IsNullOrEmpty(b.ProductName)) lines.Add($"[{b.ProductName}]");
            lines.Add(b.Usage);
        }
        return string.Join("\n", lines);
    }

    public static ProductUsage? FindUsage(PrescriptionDrugItem drug, IReadOnlyList<ProductUsage>? usageDb)
    {
        if (usageDb is null || usageDb.Count == 0) return null;
        string code = (drug.InsuranceCode ?? string.Empty).Trim();
        if (code.Length > 0)
        {
            var byCode = usageDb.FirstOrDefault(u => u.Code.Trim().Length > 0 && u.Code.Trim().Equals(code, StringComparison.OrdinalIgnoreCase));
            if (byCode is not null) return byCode;
        }

        string a = Key(drug.MasterDrugName), b = Key(drug.DrugName);
        return usageDb.FirstOrDefault(u =>
        {
            if (u.Code.Trim().Length > 0) return false; // 코드를 적어 둔 제품은 코드로만 맞춘다
            string k = Key(u.ProductName);
            return k.Length >= 2 && ((a.Length > 0 && a.Contains(k, StringComparison.Ordinal)) || (b.Length > 0 && b.Contains(k, StringComparison.Ordinal)));
        });
    }

    private static bool TryFrequency(string? text, out int value)
    {
        value = 0;
        string digits = new((text ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length is > 0 and <= 2 && int.TryParse(digits, out value) && value is > 0 and <= 24;
    }

    private static bool Same(string a, string b) => Key(a) == Key(b);

    private static string Key(string? s) =>
        new((s ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).Select(char.ToUpperInvariant).ToArray());

    private static string Clean(string? s) => string.Join("\n", (s ?? string.Empty).Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
}
