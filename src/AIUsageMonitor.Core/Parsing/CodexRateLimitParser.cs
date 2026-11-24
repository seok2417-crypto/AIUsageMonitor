using System.Text.Json;

namespace AIUsageMonitor.Core.Parsing;

/// <summary>
/// Converts Codex App Server responses (<c>account/read</c>, <c>account/rateLimits/read</c>) into the common model.
/// Schema verified against <c>codex app-server generate-json-schema</c> (codex-cli 0.164).
/// </summary>
public static class CodexRateLimitParser
{
    public sealed record AccountParse(CollectErrorKind Error, string? Message, AccountInfo? Account);

    public static AccountParse ParseAccount(JsonElement result)
    {
        var account = result.Prop("account");
        var requiresAuth = result.Prop("requiresOpenaiAuth").Bool() ?? true;
        if (account is not JsonElement a)
        {
            return requiresAuth
                ? new(CollectErrorKind.AuthRequired, "Codex에 로그인되어 있지 않습니다. Codex 앱에서 ChatGPT 계정으로 로그인해 주세요.", null)
                : new(CollectErrorKind.Unsupported, "Codex 계정 정보가 없어 구독 한도를 확인할 수 없습니다.", null);
        }
        var type = a.Prop("type").Str();
        if (type == "chatgpt")
        {
            var email = a.Prop("email").Str();
            var plan = a.Prop("planType").Str();
            var routingId = result.Prop("workspaceRouting")?.Prop("chatgptAccountId").Str();
            return new(CollectErrorKind.None, null, new AccountInfo
            {
                Key = routingId ?? email,
                Email = email,
                Plan = WindowNames.PlanDisplay(plan),
                Verified = email != null || routingId != null,
            });
        }
        if (type == "apiKey")
            return new(CollectErrorKind.Unsupported, "Codex가 API 키로 로그인되어 있어 구독 한도가 없습니다. ChatGPT 계정으로 로그인하면 표시됩니다.", null);
        return new(CollectErrorKind.Unsupported, "현재 Codex 인증 방식은 구독 한도 정보를 제공하지 않습니다.", null);
    }

    public static CollectResult ParseRateLimits(JsonElement result, AccountInfo? account, DateTimeOffset nowUtc)
    {
        if (result.ValueKind != JsonValueKind.Object)
            return CollectResult.Fail(CollectErrorKind.FormatChanged, "Codex 응답 형식을 해석할 수 없습니다.", SourceKind.CodexAppServer);

        var buckets = new List<(string id, JsonElement snap)>();
        if (result.Prop("rateLimitsByLimitId") is { ValueKind: JsonValueKind.Object } byId)
        {
            foreach (var p in byId.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object) buckets.Add((p.Name, p.Value));
        }
        if (buckets.Count == 0 && result.Prop("rateLimits") is { ValueKind: JsonValueKind.Object } single)
            buckets.Add((single.Prop("limitId").Str() ?? "codex", single));

        if (buckets.Count == 0)
            return CollectResult.Fail(CollectErrorKind.FormatChanged, "Codex 응답에 한도 정보가 없습니다.", SourceKind.CodexAppServer);

        // Main "codex" bucket first, others after, stable order.
        buckets.Sort((x, y) =>
        {
            int rank(string id) => id == "codex" ? 0 : 1;
            var c = rank(x.id).CompareTo(rank(y.id));
            return c != 0 ? c : string.CompareOrdinal(x.id, y.id);
        });
        var multi = buckets.Count > 1;

        var windows = new List<UsageWindow>();
        string? plan = null;
        bool reached = false;
        foreach (var (id, snap) in buckets)
        {
            plan ??= snap.Prop("planType").Str();
            if (snap.Prop("rateLimitReachedType").Str() != null) reached = true;
            var group = multi ? (snap.Prop("limitName").Str() ?? (id == "codex" ? "Codex" : id)) : null;
            foreach (var slot in new[] { "primary", "secondary" })
            {
                if (snap.Prop(slot) is not JsonElement w || w.ValueKind != JsonValueKind.Object) continue;
                var dur = w.Prop("windowDurationMins").Long();
                var fallback = slot == "primary" ? "단기 한도" : "장기 한도";
                windows.Add(new UsageWindow
                {
                    Id = $"{id}:{slot}",
                    DisplayName = WindowNames.FromDuration(dur, fallback),
                    DurationMinutes = dur,
                    UsedPercent = JsonHelpers.Percent(w.Prop("usedPercent").Num()),
                    ResetsAtUtc = w.Prop("resetsAt").Time(),
                    ObservedAtUtc = nowUtc,
                    Group = group,
                });
            }
        }

        if (windows.Count == 0)
            return CollectResult.Fail(CollectErrorKind.Unsupported, "이 Codex 계정은 기간별 사용 한도 정보를 제공하지 않습니다.", SourceKind.CodexAppServer);

        var accountId = result.Prop("accountId").Str();
        var acc = account ?? new AccountInfo();
        if (accountId != null) acc = acc with { Key = accountId, Verified = true };
        if (string.IsNullOrEmpty(acc.Plan) && plan != null) acc = acc with { Plan = WindowNames.PlanDisplay(plan) };

        bool? blocked = result.Prop("ordinaryUsageAllowed").Bool() is bool allowed ? !allowed : (reached ? true : null);
        return CollectResult.Ok(SourceKind.CodexAppServer, acc, windows, nowUtc, blocked);
    }
}
