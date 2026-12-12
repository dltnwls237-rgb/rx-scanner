using System.Text.Json;
using RxScanner.Models;

namespace RxScanner.Services;

/// <summary>
/// 환자 라벨 QR 끝에 붙일 약국 번호(사이트 pharmacies.id). 2026-12-12 약사님 요청 — 사이트 관리자 통계에서 약국별 QR 방문을 세는 데만 쓴다.
/// 환자 정보와는 관계없고, 이 프로그램 화면에는 통계를 보여 주지 않는다.
/// 순서: 설정(local_settings.json의 QrPharmacyId) → 라벨 프로그램이 로그인 때 적어 둔 %AppData%\SmartLabelStudio\qr-pharmacy.json → 없음(붙이지 않음).
/// </summary>
public static class PharmacyTag
{
    public static bool IsValid(string? id)
    {
        var t = id?.Trim();
        return !string.IsNullOrEmpty(t) && t.Length <= 6 && t.All(char.IsAsciiDigit);
    }

    public static string? Resolve(AppSettings settings, string? labelAppFile = null)
    {
        if (IsValid(settings.QrPharmacyId)) return settings.QrPharmacyId.Trim();
        var fromLabelApp = ReadLabelApp(labelAppFile ?? DefaultLabelAppFile());
        return IsValid(fromLabelApp) ? fromLabelApp!.Trim() : null;
    }

    public static string DefaultLabelAppFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SmartLabelStudio", "qr-pharmacy.json");

    private static string? ReadLabelApp(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, "pharmacyId", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
