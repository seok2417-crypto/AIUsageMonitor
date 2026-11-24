using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Tests;

public sealed class ProviderUpdateTests
{
    [Theory]
    [InlineData("\"loginEnded\":\"time_limit\"", false, false)]
    [InlineData("\"refreshTokenExpiresAt\":1", true, false)]
    [InlineData("\"expiresAt\":0", false, true)]
    public void Claude_distinguishes_access_expiry_from_session_expiry(string extra, bool usable, bool refreshable)
    {
        var login = ClaudeLogin.Parse("{\"claudeAiOauth\":{\"accessToken\":\"test\",\"refreshToken\":\"test\"," + extra + "}}");
        Assert.Equal(usable, login.HasUsableAccess(DateTimeOffset.UtcNow));
        Assert.Equal(refreshable, login.CanRefresh(DateTimeOffset.UtcNow));
        Assert.False(ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"","refreshToken":"","expiresAt":0}}""")
            .CanRefresh(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_Claude_login_rechecks_before_the_retry_deadline(bool automatic)
    {
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var login = ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"old","expiresAt":0}}""");
        var calls = 0;
        var now = DateTimeOffset.UtcNow;
        var windows = new[] { new UsageWindow { Id = "five_hour", DisplayName = "5시간", UsedPercent = 40 } };
        var collector = new ClaudeCollector(() => settings,
            (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? CollectResult.Fail(CollectErrorKind.AuthRequired, "다시 로그인", SourceKind.ClaudeOAuthUsage)
                : CollectResult.Ok(SourceKind.ClaudeOAuthUsage, null, windows, DateTimeOffset.UtcNow)),
            _ => CollectResult.Ok(SourceKind.ClaudeStatusline, null, windows, now.AddDays(-2)), () => DateTimeOffset.UtcNow,
            readLogin: () => Volatile.Read(ref login));
        await using var monitor = new UsageMonitor([collector], () => settings, persist: false);

        Assert.True(monitor.RefreshAll());
        await UntilAsync(() => monitor.Get(ProviderId.Claude).NextRetryUtc.HasValue);
        var snapshot = monitor.Get(ProviderId.Claude);
        Assert.Equal(SourceKind.ClaudeStatusline, snapshot.Source);
        Assert.Equal(CollectErrorKind.AuthRequired, snapshot.RetryError);
        Assert.False(monitor.RefreshAll());
        var card = new ProviderCardViewModel(ProviderId.Claude);
        card.Update(snapshot, now, TimeZoneInfo.Utc, true, true, claudeLoginNeeded: true);
        Assert.Equal("login-claude", card.ActionId);

        Volatile.Write(ref login, ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"new"}}"""));
        if (automatic) monitor.Start();
        else Assert.True(monitor.RefreshAll());

        await UntilAsync(() => monitor.Get(ProviderId.Claude).Source == SourceKind.ClaudeOAuthUsage);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Null(monitor.Get(ProviderId.Claude).NextRetryUtc);
        Assert.Null(monitor.Get(ProviderId.Claude).RetryError);
    }

    [Theory]
    [InlineData("1.1.10", false)]
    [InlineData("agy 1.1.11-beta.1", false)]
    [InlineData("1.1.11", true)]
    [InlineData("Antigravity CLI v1.2.2", true)]
    [InlineData("Diagnostic: client build 1.2.2", false)]
    public void Antigravity_checks_version_before_running_the_command(string output, bool supported) =>
        Assert.Equal(supported, AntigravityCollector.SupportsUsage(output));

    [Fact]
    public void Antigravity_uses_grouped_quota_and_skips_disabled_buckets()
    {
        var now = DateTimeOffset.UtcNow;
        var result = AntigravityQuotaParser.Parse("""
        {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.8,"reset_time":"2026-11-30T18:54:47Z"},
            {"id":"gemini-5h","window":"5h","remaining_fraction":0.73},
            {"id":"disabled","window":"5h","remaining_fraction":null}]},
          {"name":"Claude and GPT models","buckets":[
            {"id":"3p-5h","window":"5h","remaining_fraction":1.0},
            {"id":"3p-weekly","window":"weekly","remaining_fraction":0.0}]}]}}}
        """, now);

        Assert.True(result.Success);
        Assert.Equal(SourceKind.AntigravityCli, result.Source);
        Assert.Null(result.Account);
        Assert.Equal(new[] { "gemini-5h", "3p-5h", "gemini-weekly", "3p-weekly" }, result.Windows.Select(w => w.Id));
        Assert.Equal(27, result.Windows[0].UsedPercent);
        Assert.Equal("Claude·GPT", result.Windows[1].Group);
        Assert.Equal(DateTimeOffset.Parse("2026-11-30T18:54:47Z"), result.Windows[2].ResetsAtUtc);
        Assert.Equal(100, result.Windows[3].UsedPercent);
        Assert.Equal(CollectErrorKind.FormatChanged, AntigravityQuotaParser.Parse("""{"status":"SUCCESS","response":"text"}""", now).Error);
    }

    [Theory]
    [InlineData(CollectErrorKind.AuthRequired, false)]
    [InlineData(CollectErrorKind.RateLimited, true)]
    public void Restore_keeps_rate_limit_deadlines_and_rechecks_auth(CollectErrorKind reason, bool keep)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        var state = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        state.Restore(new ProviderSnapshot
        {
            Provider = ProviderId.Claude, Status = SourceStatus.Ok, NextRetryUtc = deadline, RetryError = reason,
            Windows = [new UsageWindow { Id = "five_hour", DisplayName = "5시간", UsedPercent = 10 }],
        });
        Assert.Equal(keep ? deadline : (DateTimeOffset?)null, state.Current.NextRetryUtc);
    }

    static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, limit.Token);
    }
}
