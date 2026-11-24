using System.Globalization;

namespace AIUsageMonitor.Core;

/// <summary>Korean time strings. All inputs are UTC; display uses the given (system) time zone.</summary>
public static class TimeText
{
    static readonly CultureInfo Ko = CultureInfo.GetCultureInfo("ko-KR");

    public static DateTime ToLocal(DateTimeOffset utc, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(utc, tz).DateTime;

    /// <summary>"오늘 18:40", "내일 09:05", "10월 27일 (화) 09:00".</summary>
    public static string ClockLabel(DateTimeOffset whenUtc, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var w = ToLocal(whenUtc, tz);
        var n = ToLocal(nowUtc, tz);
        var days = (w.Date - n.Date).Days;
        var hm = w.ToString("HH:mm", Ko);
        return days switch
        {
            0 => $"오늘 {hm}",
            1 => $"내일 {hm}",
            -1 => $"어제 {hm}",
            _ when w.Year == n.Year => $"{w.Month}월 {w.Day}일 ({w.ToString("ddd", Ko)}) {hm}",
            _ => $"{w.Year}년 {w.Month}월 {w.Day}일 {hm}",
        };
    }

    /// <summary>Remaining time until a future instant: "1분 이내", "45분 후", "2시간 40분 후", "3일 4시간 후".</summary>
    public static string Countdown(DateTimeOffset whenUtc, DateTimeOffset nowUtc)
    {
        var d = whenUtc - nowUtc;
        if (d <= TimeSpan.Zero) return "초기화 확인 중";
        // Round up to whole minutes so "0분 후" never appears before the instant.
        var totalMin = (long)Math.Ceiling(d.TotalMinutes);
        if (totalMin <= 1) return "1분 이내";
        if (totalMin < 60) return $"{totalMin}분 후";
        var h = totalMin / 60; var m = totalMin % 60;
        if (h < 24) return m == 0 ? $"{h}시간 후" : $"{h}시간 {m}분 후";
        var days = h / 24; var rh = h % 24;
        return rh == 0 ? $"{days}일 후" : $"{days}일 {rh}시간 후";
    }

    /// <summary>"초기화 오늘 18:40 · 2시간 40분 후", or "초기화 예정 시각 지남 · 새 값 확인 중".</summary>
    public static string ResetLine(DateTimeOffset? resetUtc, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        if (resetUtc is not DateTimeOffset r) return "초기화 시각 정보 없음";
        if (r <= nowUtc) return $"초기화 예정 {ClockLabel(r, nowUtc, tz)} 지남 · 새 값 확인 중";
        return $"초기화 {ClockLabel(r, nowUtc, tz)} · {Countdown(r, nowUtc)}";
    }

    /// <summary>"방금 확인", "3분 전 확인", "오늘 14:02 확인".</summary>
    public static string Checked(DateTimeOffset? observedUtc, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        if (observedUtc is not DateTimeOffset o) return "확인 기록 없음";
        var ago = nowUtc - o;
        if (ago < TimeSpan.FromMinutes(1)) return "방금 확인";
        if (ago < TimeSpan.FromMinutes(60)) return $"{(int)ago.TotalMinutes}분 전 확인";
        return $"{ClockLabel(o, nowUtc, tz)} 확인";
    }

    public static string Percent(double? v)
    {
        if (v is not double d) return "—";
        if (d > 0 && d < 1) return d.ToString("0.#", CultureInfo.InvariantCulture);
        // Never round an unfinished window up to a "full" 100.
        if (d > 99 && d < 100) return "99";
        return Math.Round(d, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
    }
}
