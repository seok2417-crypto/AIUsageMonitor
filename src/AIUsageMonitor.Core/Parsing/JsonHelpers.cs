using System.Globalization;
using System.Text.Json;

namespace AIUsageMonitor.Core.Parsing;

internal static class JsonHelpers
{
    public static JsonElement? Prop(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        return e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null && v.ValueKind != JsonValueKind.Undefined ? v : null;
    }

    public static string? Str(this JsonElement? e) =>
        e is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static double? Num(this JsonElement? e)
    {
        if (e is not JsonElement v) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    public static long? Long(this JsonElement? e)
    {
        var d = e.Num();
        if (d is not double x || double.IsNaN(x) || double.IsInfinity(x)) return null;
        return (long)Math.Round(x);
    }

    public static bool? Bool(this JsonElement? e) =>
        e is { ValueKind: JsonValueKind.True } ? true : e is { ValueKind: JsonValueKind.False } ? false : null;

    /// <summary>Accepts epoch seconds, epoch milliseconds or ISO-8601.</summary>
    public static DateTimeOffset? Time(this JsonElement? e)
    {
        if (e is not JsonElement v) return null;
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                // "1970-01-01T00:00:00Z"는 값이 없다는 뜻이다(예: agy는 아직 시작되지 않은 5시간 창에 이 값을 보낸다).
                // 숫자 epoch에서 0 이하를 버리는 것과 같은 규칙이다.
                return dt > DateTimeOffset.UnixEpoch ? dt.ToUniversalTime() : null;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return FromEpoch(n);
            return null;
        }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var num)) return FromEpoch(num);
        return null;
    }

    public static DateTimeOffset? FromEpoch(double n)
    {
        if (double.IsNaN(n) || n <= 0) return null;
        // Values above ~year 5138 in seconds are certainly milliseconds.
        if (n > 1e11) n /= 1000.0;
        if (n > 253402300799) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(n * 1000));
    }

    /// <summary>Validates a used-percent value. Returns null for NaN, negatives and absurd values.</summary>
    public static double? Percent(double? raw)
    {
        if (raw is not double d || double.IsNaN(d) || double.IsInfinity(d)) return null;
        if (d < 0 || d > 1000) return null;
        return d;
    }
}
