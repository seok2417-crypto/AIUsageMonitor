using System.Text.Json;

namespace AIUsageMonitor.Core.Parsing;

public static class AntigravityQuotaParser
{
    const SourceKind Source = SourceKind.AntigravityCli;

    public static CollectResult Parse(string json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var command = root.Prop("command");
            var data = command?.Prop("data");
            var groups = data?.Prop("groups");
            if (root.Prop("status").Str() != "SUCCESS" || command?.Prop("name").Str() != "usage" ||
                groups is not JsonElement { ValueKind: JsonValueKind.Array } array)
                return FormatChanged();

            var windows = new List<UsageWindow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in array.EnumerateArray())
            {
                var label = group.Prop("name").Str() switch
                {
                    "Gemini Models" => "Gemini",
                    "Claude and GPT models" => "Claude·GPT",
                    var name => name,
                };
                if (group.Prop("buckets") is not JsonElement { ValueKind: JsonValueKind.Array } buckets) continue;
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var id = bucket.Prop("id").Str();
                    if (string.IsNullOrWhiteSpace(id) || bucket.Prop("remaining_fraction").Num() is not double remaining ||
                        !double.IsFinite(remaining) || remaining is < 0 or > 1 || !seen.Add(id)) continue;
                    var period = bucket.Prop("window").Str();
                    var duration = period switch { "5h" => 300L, "weekly" => 10080L, _ => (long?)null };
                    windows.Add(new UsageWindow
                    {
                        Id = id,
                        Group = label,
                        DisplayName = duration switch { 300 => "5시간 한도", 10080 => "주간 한도", _ => bucket.Prop("name").Str() ?? period ?? "한도" },
                        DurationMinutes = duration,
                        UsedPercent = Math.Round((1 - remaining) * 100, 4),
                        ResetsAtUtc = bucket.Prop("reset_time").Time(),
                        ObservedAtUtc = now,
                    });
                }
            }
            return windows.Count == 0
                ? CollectResult.Fail(CollectErrorKind.Unsupported, "Antigravity에서 표시할 사용 한도를 제공하지 않았습니다.", Source)
                : CollectResult.Ok(Source, null, windows.OrderBy(w => w.DurationMinutes ?? long.MaxValue).ToList(), now);
        }
        catch (JsonException) { return FormatChanged(); }
    }

    static CollectResult FormatChanged() => CollectResult.Fail(CollectErrorKind.FormatChanged, "Antigravity CLI의 사용량 응답을 읽을 수 없습니다.", Source);
}
