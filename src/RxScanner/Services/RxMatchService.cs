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

/// <summary>최근 처방전 목록의 한 줄.</summary>
public sealed record RecentRx(string Id, DateTime AtUtc, PrescriptionData Rx);

/// <summary>
/// 최근 30분 안에 인식한 처방전을 기억해 두고, 바코드로 찍은 제품의 보험코드가 그 처방전에 있는지 본다
/// (2026-12-12 약사님 요청). 환자 정보는 메모리에만 두고 파일·기록에 쓰지 않는다.
/// 30분이 지난 처방전은 스스로 지운다(30초마다 + 꺼낼 때마다) — 지운 뒤에는 어디에도 남지 않는다.
/// </summary>
public sealed class RxMatchService : IDisposable
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);
    private const int MaxEntries = 200;

    private readonly BarcodeProductIndex _index;
    private readonly Func<DateTime> _utcNow;
    private readonly object _gate = new();
    private readonly List<RecentRx> _recent = new(); // 오래된 것부터
    private readonly Timer? _timer;

    public RxMatchService(BarcodeProductIndex index) : this(index, () => DateTime.UtcNow, true) { }

    public RxMatchService(BarcodeProductIndex index, Func<DateTime> utcNow, bool autoPurge = false)
    {
        _index = index;
        _utcNow = utcNow;
        if (autoPurge) _timer = new Timer(_ => Purge(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>가장 최근 처방전(30분 안). 없으면 null.</summary>
    public PrescriptionData? Latest
    {
        get
        {
            Purge();
            lock (_gate) return _recent.Count > 0 ? _recent[^1].Rx : null;
        }
    }

    /// <summary>최근 30분 처방전, 새것부터.</summary>
    public IReadOnlyList<RecentRx> Recent()
    {
        Purge();
        lock (_gate)
        {
            var list = _recent.ToList();
            list.Reverse();
            return list;
        }
    }

    public PrescriptionData? Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        Purge();
        lock (_gate) return _recent.FirstOrDefault(e => e.Id == id)?.Rx;
    }

    /// <summary>
    /// 인식한 처방전을 목록에 넣는다. 같은 처방전(ScanId)을 화면에서 고쳐 다시 보내면 내용만 바꾸고,
    /// 30분은 처음 인식한 때부터 센다.
    /// </summary>
    public void SetLatest(PrescriptionData? rx)
    {
        if (rx is null) return;
        // 화면에서 직접 적은 처방('manual')은 번호가 모두 같으므로 넣을 때마다 새 번호를 준다.
        if (string.IsNullOrWhiteSpace(rx.ScanId) || rx.ScanId == "manual") rx.ScanId = Guid.NewGuid().ToString("N")[..12];
        string id = rx.ScanId;
        Purge();
        lock (_gate)
        {
            int i = _recent.FindIndex(e => e.Id == id);
            if (i >= 0) _recent[i] = _recent[i] with { Rx = rx };
            else _recent.Add(new RecentRx(id, _utcNow(), rx));
            if (_recent.Count > MaxEntries) _recent.RemoveRange(0, _recent.Count - MaxEntries);
        }
    }

    /// <summary>목록에서 바로 지운다(id가 없으면 전부).</summary>
    public int Remove(string? id)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                int n = _recent.Count;
                _recent.Clear();
                return n;
            }
            return _recent.RemoveAll(e => e.Id == id);
        }
    }

    /// <summary>30분이 지난 처방전을 지운다. 지운 개수를 돌려준다.</summary>
    public int Purge()
    {
        lock (_gate)
        {
            DateTime cutoff = _utcNow() - KeepFor;
            return _recent.RemoveAll(e => e.AtUtc <= cutoff);
        }
    }

    /// <summary>
    /// 찍은 제품을 최근 30분 처방전과 대조한다. 새 처방전부터 보고, 그 제품이 들어 있는 처방전이 있으면
    /// 그 환자 이름으로 '일치'를 알린다. 어디에도 없으면 가장 최근 처방전 기준으로 알린다.
    /// </summary>
    public RxMatchResult Check(string? scannedBarcode)
    {
        var product = _index.Find(scannedBarcode);
        var recent = Recent();
        if (recent.Count == 0) return Check(null, product);
        foreach (var e in recent)
        {
            var r = Check(e.Rx, product);
            if (r.Kind == RxMatchKind.Match) return r;
        }
        return Check(recent[0].Rx, product);
    }

    public void Dispose() => _timer?.Dispose();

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
