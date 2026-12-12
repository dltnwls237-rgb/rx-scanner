namespace RxScanner.Services;

/// <summary>
/// 환자 라벨 QR이 열 사이트 주소. 비우면 약꼭꼭(pharmacyinfo.co.kr).
/// 다른 약국은 자기 사이트 주소를 넣을 수 있다. 주소 안에 {codes}가 있으면 그 자리에 품목기준코드(-로 이음)가 들어가고,
/// 없으면 주소 끝에 /RX/{codes}를 붙인다. QR에는 품목기준코드만 들어가고 환자·약국 정보는 들어가지 않는다.
/// </summary>
public static class QrSiteAddress
{
    public const string Placeholder = "{codes}";

    /// <summary>기본 주소. 대문자·숫자만 쓰면 QR이 작아진다.</summary>
    public const string DefaultTemplate = "HTTPS://PHARMACYINFO.CO.KR/RX/" + Placeholder;

    /// <summary>설정 값으로 실제 쓸 주소 틀을 만든다. 잘못된 값이면 기본 주소.</summary>
    public static string Template(string? setting) => TryNormalize(setting, out var t, out _) ? t : DefaultTemplate;

    /// <summary>약사가 넣은 주소를 확인한다. 비우면 기본 주소(true).</summary>
    public static bool TryNormalize(string? input, out string template, out string error)
    {
        template = DefaultTemplate;
        error = string.Empty;
        string s = (input ?? string.Empty).Trim();
        if (s.Length == 0) return true;
        if (s.Length > 200) { error = "주소가 너무 깁니다(200자까지)."; return false; }
        if (s.Any(char.IsWhiteSpace)) { error = "주소에 띄어쓰기가 있으면 안 됩니다."; return false; }
        if (!s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            error = "주소는 https:// 로 시작해야 합니다.";
            return false;
        }
        int at = s.IndexOf(Placeholder, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            if (s.IndexOf(Placeholder, at + Placeholder.Length, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                error = "{codes}는 한 번만 넣어 주세요.";
                return false;
            }
            s = s.Substring(0, at) + Placeholder + s.Substring(at + Placeholder.Length);
        }
        else
        {
            s = s.TrimEnd('/') + "/RX/" + Placeholder;
        }
        if (!Uri.TryCreate(s.Replace(Placeholder, "1"), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            error = "주소를 읽을 수 없습니다.";
            return false;
        }
        template = s;
        return true;
    }

    public static string Build(string template, IEnumerable<string> codes) =>
        template.Replace(Placeholder, string.Join("-", codes));
}
