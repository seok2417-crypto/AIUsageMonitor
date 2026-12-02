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
            {"id":"3p-5h","window":"5h","remaining_fraction":1.0,"reset_time":"1970-01-01T00:00:00Z"},
            {"id":"3p-weekly","window":"weekly","remaining_fraction":0.0}]}]}}}
        """, now);

        Assert.True(result.Success);
        Assert.Equal(SourceKind.AntigravityCli, result.Source);
        Assert.Null(result.Account);
        Assert.Equal(new[] { "gemini-5h", "3p-5h", "gemini-weekly", "3p-weekly" }, result.Windows.Select(w => w.Id));
        Assert.Equal(27, result.Windows[0].UsedPercent);
        Assert.Equal("Claude·GPT", result.Windows[1].Group);
        // 아직 시작되지 않은 5시간 창은 agy가 epoch 0을 보낸다. 1970년으로 표시하지 말고 시각 없음으로 둔다.
        Assert.Null(result.Windows[1].ResetsAtUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-11-30T18:54:47Z"), result.Windows[2].ResetsAtUtc);
        Assert.Equal(100, result.Windows[3].UsedPercent);
        Assert.Equal(CollectErrorKind.FormatChanged, AntigravityQuotaParser.Parse("""{"status":"SUCCESS","response":"text"}""", now).Error);
    }

    [Fact]
    public void Antigravity_poll_interval_matches_codex_for_foreground_and_background()
    {
        Assert.Equal(UsageMonitor.ForegroundInterval, UsageMonitor.PollInterval(ProviderId.Antigravity, foreground: true, claudeDirect: false));
        Assert.Equal(UsageMonitor.BackgroundInterval, UsageMonitor.PollInterval(ProviderId.Antigravity, foreground: false, claudeDirect: false));
        Assert.Equal(UsageMonitor.ClaudeDirectMinGap, UsageMonitor.PollInterval(ProviderId.Claude, foreground: true, claudeDirect: true));
    }

    [Theory]
    [InlineData("conv.db", true)]
    [InlineData("conv.db-wal", true)]
    [InlineData("conv.pb", true)]
    [InlineData("conv.db-shm", false)]
    [InlineData("cli.log", false)]
    [InlineData(null, false)]
    public void Antigravity_activity_filter_tracks_only_conversation_files(string? fileName, bool expected) =>
        Assert.Equal(expected, AntigravityCollector.IsConversationFile(fileName));

    [Fact]
    public async Task Antigravity_activity_signals_are_throttled_and_stopped_after_dispose()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var signals = 0;
        var collector = new AntigravityCollector([], () => now);
        collector.DataMayHaveChanged += (_, _) => signals++;

        Assert.True(collector.SignalActivity());
        Assert.False(collector.SignalActivity());
        now = now.AddSeconds(9);
        Assert.False(collector.SignalActivity());
        now = now.AddSeconds(1);
        Assert.True(collector.SignalActivity());
        Assert.Equal(2, signals);

        await collector.DisposeAsync();
        now = now.AddMinutes(1);
        Assert.False(collector.SignalActivity());
        Assert.Equal(2, signals);
    }

    [Fact]
    public async Task Antigravity_ignores_activity_during_self_collection_and_grace_period()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var signals = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new AntigravityCollector([], () => now, async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return CollectResult.Ok(SourceKind.AntigravityCli, null,
                [new UsageWindow { Id = "gemini-5h", Group = "Gemini", DisplayName = "5시간 한도", UsedPercent = 10 }], now);
        });
        collector.DataMayHaveChanged += (_, _) => signals++;

        // 자기 조회 진행 중에는 파일 이벤트가 와도 신호를 보내지 않는다.
        var collectTask = collector.CollectAsync(CancellationToken.None);
        await entered.Task;
        Assert.False(collector.SignalActivity());
        now = now.AddSeconds(20);
        Assert.False(collector.SignalActivity());
        Assert.Equal(0, signals);

        // 조회 종료 직후 유예 시간(SelfActivityGrace) 안에서도 신호를 무시한다.
        release.SetResult();
        var result = await collectTask;
        Assert.True(result.Success);
        Assert.False(collector.SignalActivity());
        now = now.Add(AntigravityCollector.SelfActivityGrace - TimeSpan.FromMilliseconds(1));
        Assert.False(collector.SignalActivity());
        Assert.Equal(0, signals);

        // 유예 시간이 지난 뒤 들어온 이벤트는 정상적으로 신호를 보낸다.
        now = now.AddMilliseconds(1);
        Assert.True(collector.SignalActivity());
        Assert.Equal(1, signals);

        await collector.DisposeAsync();
    }

    [Theory]
    [InlineData(1, "", "Error: 429 Too Many Requests", CollectErrorKind.RateLimited)]
    [InlineData(1, "", "RESOURCE_EXHAUSTED: quota check rate limited", CollectErrorKind.RateLimited)]
    [InlineData(1, "", "Authentication required. Please log in.", CollectErrorKind.AuthRequired)]
    public void Antigravity_interpret_classifies_rate_limit_and_auth_errors(int code, string output, string error, CollectErrorKind expected)
    {
        var result = AntigravityCollector.Interpret(code, output, error, DateTimeOffset.UtcNow);
        Assert.False(result.Success);
        Assert.Equal(expected, result.Error);
        if (expected == CollectErrorKind.RateLimited)
            Assert.True(result.RetryAfter > TimeSpan.Zero);
    }

    [Fact]
    public async Task Antigravity_monitor_coalesces_signals_and_prevents_concurrent_runs()
    {
        var inFlight = 0;
        var maxConcurrent = 0;
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new FakeAntigravityCollector(async ct =>
        {
            var current = Interlocked.Increment(ref inFlight);
            Interlocked.Exchange(ref maxConcurrent, Math.Max(Volatile.Read(ref maxConcurrent), current));
            var n = Interlocked.Increment(ref calls);
            if (n == 1) await gate.Task.WaitAsync(ct);
            Interlocked.Decrement(ref inFlight);
            return CollectResult.Ok(SourceKind.AntigravityCli, null,
                [new UsageWindow { Id = "gemini-5h", Group = "Gemini", DisplayName = "5시간 한도", UsedPercent = 20 }],
                DateTimeOffset.UtcNow);
        });
        var settings = new AppSettings { ShowAntigravity = true };
        await using var monitor = new UsageMonitor([collector], () => settings, persist: false);

        // 첫 조회가 진행 중일 때 수동 새로고침·활동 신호가 와도 동시 실행하지 않는다.
        Assert.True(monitor.RefreshAll(manual: false));
        await UntilAsync(() => Volatile.Read(ref calls) == 1);
        Assert.False(monitor.RefreshAll(manual: false));
        collector.EmitChange();
        gate.SetResult();
        await UntilAsync(() => monitor.Get(ProviderId.Antigravity).HasData);

        // 직후 활동 신호가 와도 최소 간격(30초) 안에서는 즉시 CLI를 다시 띄우지 않는다.
        collector.EmitChange();
        await Task.Delay(2000);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
    }

    sealed class FakeAntigravityCollector(Func<CancellationToken, Task<CollectResult>> collect) : IUsageCollector
    {
        public ProviderId Provider => ProviderId.Antigravity;
        public bool SupportsPolling => true;
        public event EventHandler? DataMayHaveChanged;
        public Task<CollectResult> CollectAsync(CancellationToken ct) => collect(ct);
        public void EmitChange() => DataMayHaveChanged?.Invoke(this, EventArgs.Empty);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
