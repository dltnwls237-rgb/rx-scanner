namespace RxScanner.Services;

/// <summary>Result of the 야간 가산 time check.</summary>
public enum NightSurchargeDecision
{
    /// <summary>야간 가산 시간이 아님 (평일 09~18시, 토요일 09~13시).</summary>
    No,
    /// <summary>야간 가산 시간 (평일 18시~다음날 09시, 토요일 13시 이후).</summary>
    Yes,
    /// <summary>일요일·공휴일: 공휴 가산 대상이라 야간 체크 여부를 자동으로 정하지 않고 약사님이 직접 선택.</summary>
    AskPharmacist
}

/// <summary>
/// 약국 조제 가산 시간 판단.
/// - 평일: 18:00 ~ 다음날 09:00 → 야간
/// - 토요일: 13:00 이후(및 09:00 이전) → 야간
/// - 일요일·공휴일: 종일 공휴 가산 → 프로그램이 정하지 않고 약사님 확인
/// 공휴일 목록은 한국천문연구원 월력요항 기준(대체공휴일 포함). 임시공휴일은 설정의 ExtraHolidays로 추가.
/// </summary>
public static class SurchargeCalendar
{
    private static readonly HashSet<DateOnly> BuiltInHolidays =
    [
        // 2026 (남은 날짜)
        new(2026, 12, 25),
        // 2027
        new(2027, 1, 1),
        new(2027, 2, 6), new(2027, 2, 7), new(2027, 2, 8), new(2027, 2, 9),
        new(2027, 3, 1),
        new(2027, 5, 1), new(2027, 5, 3),
        new(2027, 5, 5),
        new(2027, 5, 13),
        new(2027, 6, 6),
        new(2027, 7, 17), new(2027, 7, 19),
        new(2027, 8, 15), new(2027, 8, 16),
        new(2027, 9, 14), new(2027, 9, 15), new(2027, 9, 16),
        new(2027, 10, 3), new(2027, 10, 4),
        new(2027, 10, 9), new(2027, 10, 11),
        new(2027, 12, 25), new(2027, 12, 27),
    ];

    /// <summary>Last year covered by the built-in holiday list.</summary>
    public const int BuiltInListLastYear = 2027;

    public static bool IsHoliday(DateTime now, IEnumerable<string>? extraHolidays = null)
    {
        var day = DateOnly.FromDateTime(now);
        if (BuiltInHolidays.Contains(day)) return true;
        if (extraHolidays is null) return false;
        foreach (string s in extraHolidays)
        {
            if (DateOnly.TryParseExact(s?.Trim(), "yyyy-MM-dd", out var d) && d == day) return true;
        }
        return false;
    }

    public static NightSurchargeDecision Decide(DateTime now, IEnumerable<string>? extraHolidays = null)
    {
        if (now.DayOfWeek == DayOfWeek.Sunday || IsHoliday(now, extraHolidays))
            return NightSurchargeDecision.AskPharmacist;

        int hour = now.Hour;
        if (now.DayOfWeek == DayOfWeek.Saturday)
            return hour >= 13 || hour < 9 ? NightSurchargeDecision.Yes : NightSurchargeDecision.No;

        return hour >= 18 || hour < 9 ? NightSurchargeDecision.Yes : NightSurchargeDecision.No;
    }

    public static string Describe(NightSurchargeDecision d) => d switch
    {
        NightSurchargeDecision.Yes => "야간 가산 시간(평일 18시~09시, 토요일 13시 이후)",
        NightSurchargeDecision.No => "주간",
        _ => "일요일·공휴일(공휴 가산은 약사님이 직접 확인)"
    };
}
