using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIUsageMonitor.Core.Parsing;

/// <summary>What the statusline bridge persists. Contains only limit numbers and an account key, never prompts or paths.</summary>
public sealed class ClaudeBridgeRecord
{
    public int Version { get; set; } = 1;
    public DateTimeOffset UpdatedAtUtc { get; set; }
    /// <summary>Claude account UUID read from the Claude config at bridge time; null if it could not be determined.</summary>
    public string? AccountKey { get; set; }
    public string? ClaudeCodeVersion { get; set; }
    public Dictionary<string, BridgeWindow> Windows { get; set; } = new();
}

public sealed class BridgeWindow
{
    public double? UsedPercent { get; set; }
    public DateTimeOffset? ResetsAtUtc { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
}

public static class ClaudeParsers
{
    public static readonly string[] StatuslineWindows = { "five_hour", "seven_day", "spend_limit" };

    public static string DisplayName(string id) => id switch
    {
        "five_hour" => "5시간 한도",
        "seven_day" => "주간 한도 (7일)",
        "seven_day_opus" => "주간 한도 · Opus",
        "seven_day_sonnet" => "주간 한도 · Sonnet",
        "seven_day_oauth_apps" => "주간 한도 · 연결 앱",
        "spend_limit" => "지출 한도",
        _ => id,
    };

    static long? Duration(string id) => id switch
    {
        "five_hour" => 300,
        "seven_day" or "seven_day_opus" or "seven_day_sonnet" or "seven_day_oauth_apps" => 10080,
        _ => null,
    };

    /// <summary>
    /// Merges one statusline stdin payload into the persisted record. Returns null when the payload carries no
    /// <c>rate_limits</c> (e.g. before the first API response) so nothing is written.
    /// Windows absent from this payload keep their previous observation (Claude Code may omit them independently).
    /// </summary>
    public static ClaudeBridgeRecord? MergeStatusline(ClaudeBridgeRecord? existing, string stdinJson, string? accountKey, DateTimeOffset nowUtc)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(stdinJson); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.Prop("rate_limits") is not JsonElement rl || rl.ValueKind != JsonValueKind.Object) return null;

            var rec = new ClaudeBridgeRecord { AccountKey = accountKey, UpdatedAtUtc = nowUtc, ClaudeCodeVersion = root.Prop("version").Str() };
            // Keep previous windows only when they belong to the same account.
            if (existing != null && existing.AccountKey == accountKey)
            {
                foreach (var kv in existing.Windows) rec.Windows[kv.Key] = kv.Value;
                if (existing.UpdatedAtUtc > nowUtc)
                {
                    rec.UpdatedAtUtc = existing.UpdatedAtUtc;
                    rec.ClaudeCodeVersion = existing.ClaudeCodeVersion;
                }
            }

            bool any = false;
            foreach (var id in StatuslineWindows)
            {
                if (rl.Prop(id) is not JsonElement w || w.ValueKind != JsonValueKind.Object) continue;
                var used = JsonHelpers.Percent(w.Prop("used_percentage").Num());
                var reset = w.Prop("resets_at").Time();
                if (used == null && reset == null) continue;
                if (rec.Windows.TryGetValue(id, out var previous) && previous.ObservedAtUtc >= nowUtc) continue;
                rec.Windows[id] = new BridgeWindow { UsedPercent = used, ResetsAtUtc = reset, ObservedAtUtc = nowUtc };
                any = true;
            }
            return any ? rec : null;
        }
    }

    /// <summary>Converts the persisted bridge record into a collect result for the current account.</summary>
    public static CollectResult FromBridgeRecord(ClaudeBridgeRecord rec, AccountInfo? currentAccount)
    {
        if (currentAccount?.Key != null && rec.AccountKey != null && rec.AccountKey != currentAccount.Key)
            return CollectResult.Fail(CollectErrorKind.Other,
                "현재 Claude 계정의 기록이 아직 없습니다. Claude Code에서 응답을 한 번 받으면 표시됩니다.", SourceKind.ClaudeStatusline) with { Account = currentAccount };

        var windows = new List<UsageWindow>();
        foreach (var id in StatuslineWindows)
        {
            if (!rec.Windows.TryGetValue(id, out var w)) continue;
            windows.Add(new UsageWindow
            {
                Id = id,
                DisplayName = DisplayName(id),
                DurationMinutes = Duration(id),
                UsedPercent = w.UsedPercent,
                ResetsAtUtc = w.ResetsAtUtc,
                ObservedAtUtc = w.ObservedAtUtc,
            });
        }
        if (windows.Count == 0)
            return CollectResult.Fail(CollectErrorKind.Other, "아직 Claude 한도 기록이 없습니다.", SourceKind.ClaudeStatusline);

        var observed = windows.Max(w => w.ObservedAtUtc ?? DateTimeOffset.MinValue);
        var account = currentAccount ?? new AccountInfo { Key = rec.AccountKey };
        if (rec.AccountKey != null && currentAccount?.Key == null) account = account with { Key = rec.AccountKey };
        return CollectResult.Ok(SourceKind.ClaudeStatusline, account, windows, observed);
    }

    /// <summary>
    /// Parses the response of the endpoint Claude Code's own <c>/usage</c> command reads
    /// (<c>GET /api/oauth/usage</c>). Undocumented: used only when the user opts in.
    /// Shape: { "five_hour": { "utilization": 23.0, "resets_at": "ISO" }, "seven_day": {...}, ... }.
    /// </summary>
    public static CollectResult ParseOAuthUsage(string json, AccountInfo? account, DateTimeOffset nowUtc)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return CollectResult.Fail(CollectErrorKind.FormatChanged, "Claude 응답 형식을 해석할 수 없습니다.", SourceKind.ClaudeOAuthUsage); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return CollectResult.Fail(CollectErrorKind.FormatChanged, "Claude 응답 형식을 해석할 수 없습니다.", SourceKind.ClaudeOAuthUsage);
            var order = new[] { "five_hour", "seven_day", "seven_day_opus", "seven_day_sonnet" };
            var windows = new List<UsageWindow>();
            foreach (var id in order)
            {
                if (root.Prop(id) is not JsonElement w || w.ValueKind != JsonValueKind.Object) continue;
                var used = JsonHelpers.Percent(w.Prop("utilization").Num());
                var reset = w.Prop("resets_at").Time();
                if (used == null && reset == null) continue;
                windows.Add(new UsageWindow
                {
                    Id = id, DisplayName = DisplayName(id), DurationMinutes = Duration(id),
                    UsedPercent = used, ResetsAtUtc = reset, ObservedAtUtc = nowUtc,
                });
            }
            if (windows.Count == 0)
                return CollectResult.Fail(CollectErrorKind.Unsupported, "이 Claude 계정은 구독 한도 정보를 제공하지 않습니다.", SourceKind.ClaudeOAuthUsage);
            return CollectResult.Ok(SourceKind.ClaudeOAuthUsage, account, windows, nowUtc);
        }
    }

    /// <summary>Reads the non-secret account profile Claude Code keeps in <c>.claude.json</c> (<c>oauthAccount</c>).</summary>
    public static AccountInfo? ParseClaudeAccount(string claudeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(claudeJson, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.Prop("oauthAccount") is not JsonElement o || o.ValueKind != JsonValueKind.Object) return null;
            var key = o.Prop("accountUuid").Str();
            var email = o.Prop("emailAddress").Str();
            var orgType = o.Prop("organizationType").Str();
            if (key == null && email == null) return null;
            return new AccountInfo { Key = key, Email = email, Plan = WindowNames.PlanDisplay(orgType), Verified = key != null };
        }
        catch (JsonException) { return null; }
    }

    public static string? ParseAccountKeyOnly(string claudeJson) => ParseClaudeAccount(claudeJson)?.Key;
}

[JsonSerializable(typeof(ClaudeBridgeRecord))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class BridgeJsonContext : JsonSerializerContext { }
