using System.IO;
using System.Text.Json;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;

namespace AIUsageMonitor.Tests;

public class CodexParserTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1792891500);

    // 실제 응답(2026-10-25, codex-cli 0.164)과 같은 형태. 계정 식별자는 가짜 값.
    const string RealShape = """
    {"ordinaryUsageAllowed":true,"rateLimits":{"limitId":"codex","limitName":null,"primary":{"usedPercent":39,"windowDurationMins":300,"resetsAt":1792908078},"secondary":{"usedPercent":36,"windowDurationMins":10080,"resetsAt":1793437781},"credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"planType":"plus","rateLimitReachedType":null},
     "rateLimitsByLimitId":{"codex":{"limitId":"codex","limitName":null,"primary":{"usedPercent":39,"windowDurationMins":300,"resetsAt":1792908078},"secondary":{"usedPercent":36,"windowDurationMins":10080,"resetsAt":1793437781},"planType":"plus","rateLimitReachedType":null}},
     "rateLimitResetCredits":{"availableCount":2,"credits":null},"accountId":"acc-1","rateLimitUpsell":null}
    """;

    static JsonElement J(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void Parses_real_shape_into_two_windows_named_by_duration()
    {
        var r = CodexRateLimitParser.ParseRateLimits(J(RealShape), new AccountInfo { Email = "a@b.c", Plan = "Plus" }, Now);
        Assert.True(r.Success);
        Assert.Equal(2, r.Windows.Count);
        Assert.Equal("5시간 한도", r.Windows[0].DisplayName);
        Assert.Equal(39, r.Windows[0].UsedPercent);
        Assert.Equal(61, r.Windows[0].RemainingPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1792908078), r.Windows[0].ResetsAtUtc);
        Assert.Equal("주간 한도 (7일)", r.Windows[1].DisplayName);
        Assert.Equal("acc-1", r.Account!.Key);
        Assert.False(r.UsageBlocked);
    }

    [Fact]
    public void Missing_reset_and_duration_stay_null_not_zero()
    {
        var r = CodexRateLimitParser.ParseRateLimits(J("""{"rateLimits":{"primary":{"usedPercent":12}}}"""), null, Now);
        Assert.True(r.Success);
        var w = Assert.Single(r.Windows);
        Assert.Null(w.ResetsAtUtc);
        Assert.Null(w.DurationMinutes);
        Assert.Equal("단기 한도", w.DisplayName);
    }

    [Fact]
    public void No_windows_is_unsupported_not_zero_percent()
    {
        var r = CodexRateLimitParser.ParseRateLimits(J("""{"rateLimits":{"primary":null,"secondary":null}}"""), null, Now);
        Assert.Equal(CollectErrorKind.Unsupported, r.Error);
    }

    [Fact]
    public void Changed_format_is_reported()
    {
        Assert.Equal(CollectErrorKind.FormatChanged, CodexRateLimitParser.ParseRateLimits(J("""{"foo":1}"""), null, Now).Error);
        Assert.Equal(CollectErrorKind.FormatChanged, CodexRateLimitParser.ParseRateLimits(J("[]"), null, Now).Error);
    }

    [Fact]
    public void Abnormal_percent_becomes_unknown()
    {
        var r = CodexRateLimitParser.ParseRateLimits(J("""{"rateLimits":{"primary":{"usedPercent":-5},"secondary":{"usedPercent":"abc"}}}"""), null, Now);
        Assert.All(r.Windows, w => Assert.Null(w.UsedPercent));
        Assert.All(r.Windows, w => Assert.Equal(0, w.BarFraction));
    }

    [Fact]
    public void Usage_blocked_is_reported_even_if_short_window_has_room()
    {
        var r = CodexRateLimitParser.ParseRateLimits(J("""{"ordinaryUsageAllowed":false,"rateLimits":{"primary":{"usedPercent":10},"secondary":{"usedPercent":100}}}"""), null, Now);
        Assert.True(r.UsageBlocked);
    }

    [Fact]
    public void Multiple_buckets_are_grouped_with_main_first()
    {
        var r = CodexRateLimitParser.ParseRateLimits(J("""
            {"rateLimits":{},"rateLimitsByLimitId":{
              "zeta":{"limitName":"Spark","primary":{"usedPercent":5,"windowDurationMins":300}},
              "codex":{"primary":{"usedPercent":10,"windowDurationMins":300}}}}
            """), null, Now);
        Assert.Equal("codex:primary", r.Windows[0].Id);
        Assert.Equal("Spark", r.Windows[1].Group);
    }

    [Fact]
    public void Account_parsing_maps_auth_states()
    {
        Assert.Equal(CollectErrorKind.AuthRequired, CodexRateLimitParser.ParseAccount(J("""{"account":null,"requiresOpenaiAuth":true}""")).Error);
        Assert.Equal(CollectErrorKind.Unsupported, CodexRateLimitParser.ParseAccount(J("""{"account":{"type":"apiKey"}}""")).Error);
        var ok = CodexRateLimitParser.ParseAccount(J("""{"account":{"type":"chatgpt","email":"x@y.z","planType":"plus"},"workspaceRouting":{"chatgptAccountId":"w1"}}"""));
        Assert.Equal("Plus", ok.Account!.Plan);
        Assert.Equal("w1", ok.Account.Key);
    }
}

public class ClaudeParserTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-25T01:00:00Z");

    const string Statusline = """
    {"session_id":"s","model":{"display_name":"Opus"},"version":"2.1.308",
     "rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":1792893600},"seven_day":{"used_percentage":41.2,"resets_at":1793300000}}}
    """;

    [Fact]
    public void Statusline_without_rate_limits_writes_nothing()
    {
        Assert.Null(ClaudeParsers.MergeStatusline(null, """{"session_id":"s"}""", "acc", Now));
        Assert.Null(ClaudeParsers.MergeStatusline(null, "not json", "acc", Now));
    }

    [Fact]
    public void Statusline_records_windows_with_decimals()
    {
        var rec = ClaudeParsers.MergeStatusline(null, Statusline, "acc", Now)!;
        Assert.Equal(23.5, rec.Windows["five_hour"].UsedPercent);
        Assert.Equal("2.1.308", rec.ClaudeCodeVersion);
        var r = ClaudeParsers.FromBridgeRecord(rec, new AccountInfo { Key = "acc" });
        Assert.True(r.Success);
        Assert.Equal(2, r.Windows.Count);
        Assert.Equal("5시간 한도", r.Windows[0].DisplayName);
    }

    [Fact]
    public void Independently_missing_window_keeps_previous_observation()
    {
        var first = ClaudeParsers.MergeStatusline(null, Statusline, "acc", Now)!;
        var later = Now.AddMinutes(10);
        var second = ClaudeParsers.MergeStatusline(first, """{"rate_limits":{"five_hour":{"used_percentage":30,"resets_at":1792893600}}}""", "acc", later)!;
        Assert.Equal(30, second.Windows["five_hour"].UsedPercent);
        Assert.Equal(later, second.Windows["five_hour"].ObservedAtUtc);
        Assert.Equal(41.2, second.Windows["seven_day"].UsedPercent);
        Assert.Equal(Now, second.Windows["seven_day"].ObservedAtUtc); // 관측 시각을 새로 쓰지 않는다
    }

    [Fact]
    public void Account_change_drops_previous_account_windows()
    {
        var first = ClaudeParsers.MergeStatusline(null, Statusline, "old", Now)!;
        var second = ClaudeParsers.MergeStatusline(first, """{"rate_limits":{"five_hour":{"used_percentage":5}}}""", "new", Now.AddMinutes(1))!;
        Assert.False(second.Windows.ContainsKey("seven_day"));
        Assert.Equal("new", second.AccountKey);
    }

    [Fact]
    public void Record_of_other_account_is_not_shown_as_current()
    {
        var rec = ClaudeParsers.MergeStatusline(null, Statusline, "old", Now)!;
        var r = ClaudeParsers.FromBridgeRecord(rec, new AccountInfo { Key = "new" });
        Assert.False(r.Success);
        Assert.Empty(r.Windows);
    }

    [Fact]
    public void Account_mismatch_clears_previously_cached_usage()
    {
        var rec = ClaudeParsers.MergeStatusline(null, Statusline, "old", Now)!;
        var state = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        state.Apply(state.BeginRequest(), ClaudeParsers.FromBridgeRecord(rec, new AccountInfo { Key = "old" }), Now);
        Assert.True(state.Current.HasData);

        var account = new AccountInfo { Key = "new" };
        var result = ClaudeParsers.FromBridgeRecord(rec, account);
        Assert.False(result.Success);
        Assert.Same(account, result.Account);
        state.Apply(state.BeginRequest(), result, Now.AddMinutes(1));
        Assert.Same(account, state.Current.Account);
        Assert.Empty(state.Current.Windows);
        Assert.Null(state.Current.ObservedAtUtc);
        Assert.False(state.Current.IsLastKnown);
    }

    [Fact]
    public void OAuth_usage_shape_parses_iso_reset()
    {
        var r = ClaudeParsers.ParseOAuthUsage("""{"five_hour":{"utilization":7.0,"resets_at":"2026-10-25T05:00:00+00:00"},"seven_day":{"utilization":100,"resets_at":null},"seven_day_opus":null}""", null, Now);
        Assert.True(r.Success);
        Assert.Equal(DateTimeOffset.Parse("2026-10-25T05:00:00Z"), r.Windows[0].ResetsAtUtc);
        Assert.Null(r.Windows[1].ResetsAtUtc);
        Assert.Equal(0, r.Windows[1].RemainingPercent);
        Assert.Equal(CollectErrorKind.FormatChanged, ClaudeParsers.ParseOAuthUsage("<html>", null, Now).Error);
        Assert.Equal(CollectErrorKind.Unsupported, ClaudeParsers.ParseOAuthUsage("{}", null, Now).Error);
    }

    [Fact]
    public void Claude_account_profile_reads_only_public_fields()
    {
        var acc = ClaudeParsers.ParseClaudeAccount("""{"oauthAccount":{"accountUuid":"u1","emailAddress":"a@b.c","organizationType":"claude_max"}}""")!;
        Assert.Equal("u1", acc.Key);
        Assert.Equal("Max", acc.Plan);
        Assert.Null(ClaudeParsers.ParseClaudeAccount("""{"other":1}"""));
        Assert.Null(ClaudeParsers.ParseClaudeAccount("{broken"));
    }

    [Fact]
    public void Epoch_millis_and_seconds_are_both_accepted()
    {
        var rec = ClaudeParsers.MergeStatusline(null, """{"rate_limits":{"five_hour":{"used_percentage":1,"resets_at":1792893600000}}}""", null, Now)!;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1792893600), rec.Windows["five_hour"].ResetsAtUtc);
    }
}
