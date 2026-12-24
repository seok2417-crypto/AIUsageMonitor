using System.Security.Cryptography;
using System.Text;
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
    /// <summary>
    /// Last values each Claude Code session reported, keyed by a hash of its session id. An idle session keeps re-sending
    /// the limits cached from its last response, so an identical report is not a new observation. Bounded; null in older files.
    /// </summary>
    public Dictionary<string, BridgeSession>? Sessions { get; set; }
}

public sealed class BridgeWindow
{
    public double? UsedPercent { get; set; }
    public DateTimeOffset? ResetsAtUtc { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
    /// <summary>Claude Code version that reported this window; null in files written before it was tracked per window.</summary>
    public string? ClaudeCodeVersion { get; set; }
}

public sealed class BridgeSession
{
    public DateTimeOffset LastSeenUtc { get; set; }
    public Dictionary<string, BridgeSessionWindow> Windows { get; set; } = new();
}

public sealed class BridgeSessionWindow
{
    public double? UsedPercent { get; set; }
    public DateTimeOffset? ResetsAtUtc { get; set; }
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

    public static long? Duration(string id) => id switch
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

            var incomingVer = root.Prop("version").Str();
            var rec = new ClaudeBridgeRecord { AccountKey = accountKey, UpdatedAtUtc = nowUtc, ClaudeCodeVersion = incomingVer };
            // Keep previous windows only when they belong to the same account.
            var sameAccount = existing != null && existing.AccountKey == accountKey ? existing : null;
            if (sameAccount != null)
            {
                foreach (var kv in sameAccount.Windows ?? new())
                {
                    if (kv.Value == null) continue;
                    // Older files only have the record-level version: pin it now, before another session replaces it.
                    kv.Value.ClaudeCodeVersion ??= sameAccount.ClaudeCodeVersion;
                    rec.Windows[kv.Key] = kv.Value;
                }
                rec.Sessions = sameAccount.Sessions;
                if (sameAccount.UpdatedAtUtc > nowUtc) KeepHeader(rec, sameAccount);
            }

            var sessionKey = SessionKey(root.Prop("session_id").Str());
            BridgeSession? session = null;
            if (sessionKey != null) rec.Sessions?.TryGetValue(sessionKey, out session);
            var reported = new Dictionary<string, BridgeSessionWindow>();

            var accepted = false;
            foreach (var id in StatuslineWindows)
            {
                if (rl.Prop(id) is not JsonElement w || w.ValueKind != JsonValueKind.Object) continue;
                var used = JsonHelpers.Percent(w.Prop("used_percentage").Num());
                var reset = w.Prop("resets_at").Time();
                if (used == null && reset == null) continue;

                reported[id] = new BridgeSessionWindow { UsedPercent = used, ResetsAtUtc = reset };
                BridgeSessionWindow? lastReport = null;
                session?.Windows?.TryGetValue(id, out lastReport);
                if (rec.Windows.TryGetValue(id, out var previous) &&
                    (previous.ObservedAtUtc >= nowUtc ||
                     IsRepeatOfSupersededReport(lastReport, previous, used, reset) ||
                     IsStaleJump(id, previous, used, reset, incomingVer, firstReport: sessionKey != null && lastReport == null, nowUtc)))
                    continue;

                rec.Windows[id] = new BridgeWindow { UsedPercent = used, ResetsAtUtc = reset, ObservedAtUtc = nowUtc, ClaudeCodeVersion = incomingVer };
                accepted = true;
            }

            var tracked = sessionKey != null && reported.Count > 0 && TrackSession(rec, sessionKey, session, reported, nowUtc);
            if (!accepted && !tracked) return null;
            // Only the session's own report changed: the shown windows were not observed again.
            if (!accepted && sameAccount != null) KeepHeader(rec, sameAccount);
            return rec;
        }
    }

    static void KeepHeader(ClaudeBridgeRecord rec, ClaudeBridgeRecord existing)
    {
        rec.UpdatedAtUtc = existing.UpdatedAtUtc;
        rec.ClaudeCodeVersion = existing.ClaudeCodeVersion;
    }

    const int MaxTrackedSessions = 64;
    static readonly TimeSpan SessionRetention = TimeSpan.FromDays(8); // 가장 긴 한도 주기(7일)보다 길게
    static readonly TimeSpan SessionTouchInterval = TimeSpan.FromMinutes(10);
    static readonly TimeSpan CycleTolerance = TimeSpan.FromMinutes(5);

    static string? SessionKey(string? sessionId) => string.IsNullOrWhiteSpace(sessionId) ? null
        : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)), 0, 8);

    /// <summary>
    /// 유휴 세션은 마지막 응답 때 받은 한도를 상태줄이 그려질 때마다 그대로 다시 보낸다. 그 사이 다른 세션이 기록한 값이 있으면
    /// 반복 보고는 새 관측이 아니므로, 시간이 얼마나 지났든 덮어쓰지 않는다.
    /// </summary>
    static bool IsRepeatOfSupersededReport(BridgeSessionWindow? last, BridgeWindow current, double? used, DateTimeOffset? reset) =>
        last != null && last.UsedPercent == used && last.ResetsAtUtc == reset &&
        (current.UsedPercent != used || current.ResetsAtUtc != reset);

    /// <summary>리셋권 적용 이후에도 오래 켜둔 구세션(이전 버전 등)이 같은 주기의 리셋 전 높은 값을 덮어쓰는 현상을 막는다.</summary>
    static bool IsStaleJump(string id, BridgeWindow previous, double? used, DateTimeOffset? reset, string? incomingVer, bool firstReport, DateTimeOffset nowUtc)
    {
        if (used is not double u || previous.UsedPercent is not double prevU || u - prevU < 25) return false;
        if (reset is not DateTimeOffset r || previous.ResetsAtUtc is not DateTimeOffset prevR || (r - prevR).Duration() > CycleTolerance) return false;
        var age = nowUtc - previous.ObservedAtUtc;
        if ((Duration(id) ?? 0) < 10080) return age <= TimeSpan.FromMinutes(2);
        if (age <= TimeSpan.FromMinutes(30)) return true;
        var isOlderClient = CliUpdateLogic.TryParseInstalledVersion(incomingVer, out var inV) && inV != null &&
                            CliUpdateLogic.TryParseInstalledVersion(previous.ClaudeCodeVersion, out var exV) && exV != null && inV < exV;
        // 처음 보는 구버전 세션은 값이 실제로 바뀌는 것을 확인하기 전까지 시간과 관계없이 믿지 않는다.
        return isOlderClient && (firstReport || age <= TimeSpan.FromHours(2));
    }

    /// <summary>세션이 마지막으로 보고한 값을 기록한다. 파일에 쓸 변화가 있으면 true.</summary>
    static bool TrackSession(ClaudeBridgeRecord rec, string key, BridgeSession? session, Dictionary<string, BridgeSessionWindow> reported, DateTimeOffset nowUtc)
    {
        if (session != null && session.LastSeenUtc > nowUtc) return false;
        var changed = session?.Windows == null || reported.Any(kv => !session.Windows.TryGetValue(kv.Key, out var last) || last == null ||
            last.UsedPercent != kv.Value.UsedPercent || last.ResetsAtUtc != kv.Value.ResetsAtUtc);
        // 반복 보고마다 파일을 쓰지 않되, 살아 있는 유휴 세션이 정리 대상이 되지 않게 가끔 시각만 갱신한다.
        if (!changed && nowUtc - session!.LastSeenUtc < SessionTouchInterval) return false;

        var windows = session?.Windows != null ? new Dictionary<string, BridgeSessionWindow>(session.Windows) : new();
        foreach (var kv in reported) windows[kv.Key] = kv.Value;
        var all = (rec.Sessions ?? new()).Where(kv => kv.Key != key && kv.Value != null && nowUtc - kv.Value.LastSeenUtc <= SessionRetention)
            .OrderByDescending(kv => kv.Value.LastSeenUtc).Take(MaxTrackedSessions - 1).ToDictionary(kv => kv.Key, kv => kv.Value);
        all[key] = new BridgeSession { LastSeenUtc = nowUtc, Windows = windows };
        rec.Sessions = all;
        return true;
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
