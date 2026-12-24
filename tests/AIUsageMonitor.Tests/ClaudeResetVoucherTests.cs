using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Tests;

public sealed class ClaudeResetVoucherTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-24T13:55:00Z");
    static readonly DateTimeOffset WeeklyReset = DateTimeOffset.Parse("2026-12-27T16:00:00Z");
    static readonly DateTimeOffset ShortReset = DateTimeOffset.Parse("2026-12-24T18:50:00Z");
    static readonly AccountInfo Acc = new() { Key = "acc-1", Email = "u@example.com", Plan = "Pro", Verified = true };

    static CollectResult Make(SourceKind src, DateTimeOffset observed, double fiveHour, double sevenDay, DateTimeOffset? weeklyReset = null) =>
        CollectResult.Ok(src, Acc,
        [
            new UsageWindow { Id = "five_hour", DisplayName = "5시간 한도", DurationMinutes = 300, UsedPercent = fiveHour, ResetsAtUtc = ShortReset, ObservedAtUtc = observed },
            new UsageWindow { Id = "seven_day", DisplayName = "주간 한도 (7일)", DurationMinutes = 10080, UsedPercent = sevenDay, ResetsAtUtc = weeklyReset ?? WeeklyReset, ObservedAtUtc = observed },
        ], observed);

    static List<ClaudeDivergedCycle> Diverged(ClaudeCollector collector, DateTimeOffset now) =>
        collector.CopyDivergedCycles(now).Where(c => c.Kind != ClaudeCycleKind.Baseline).ToList();

    static double? Weekly(CollectResult r) => r.Windows.Single(w => w.Id == "seven_day").UsedPercent;

    static string Payload(string version, string? session, double fiveHour, double sevenDay) =>
        $"{{{(session == null ? "" : $"\"session_id\":\"{session}\",")}\"version\":\"{version}\",\"rate_limits\":{{" +
        $"\"five_hour\":{{\"used_percentage\":{fiveHour},\"resets_at\":{ShortReset.ToUnixTimeSeconds()}}}," +
        $"\"seven_day\":{{\"used_percentage\":{sevenDay},\"resets_at\":{WeeklyReset.ToUnixTimeSeconds()}}}}}}}";

    /// <summary>브리지처럼 파일 JSON을 거쳐 병합한다. 쓸 것이 없으면 기존 기록을 그대로 둔다.</summary>
    static ClaudeBridgeRecord Merge(ClaudeBridgeRecord? rec, string payload, DateTimeOffset at)
    {
        var merged = ClaudeParsers.MergeStatusline(rec, payload, "acc-1", at) ?? rec!;
        return JsonSerializer.Deserialize(JsonSerializer.Serialize(merged, BridgeJsonContext.Default.ClaudeBridgeRecord), BridgeJsonContext.Default.ClaudeBridgeRecord)!;
    }

    [Fact]
    public async Task Reset_voucher_on_weekly_window_does_not_ping_pong_with_stale_direct_value_or_repeat_alerts()
    {
        var now = T0;
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var directFive = 50.0;
        var directSeven = 87.0;
        var bridge = Make(SourceKind.ClaudeStatusline, T0.AddMinutes(-1), 50, 87);

        await using var collector = new ClaudeCollector(
            () => settings,
            (_, _) => Task.FromResult(Make(SourceKind.ClaudeOAuthUsage, now, directFive, directSeven)),
            _ => bridge,
            () => now,
            () => Acc);

        var notify = new NotificationState();
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        var fired = new List<AlertEvent>();

        void Apply(CollectResult r)
        {
            sm.Apply(sm.BeginRequest(), r, now);
            fired.AddRange(NotificationPolicy.Evaluate(notify, sm.Current, AlertSettings.Default, now));
        }

        // 1) 리셋권 사용 전: 직접 조회가 주간 87% 보고 → 초기 80% 알림 1회
        Apply(await collector.CollectAsync(CancellationToken.None));
        Assert.Equal(87, sm.Current.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Single(fired, e => e.WindowId == "seven_day" && e.Kind == AlertKind.Threshold);

        // 2) 리셋권 사용 후 Claude Code 응답: 공식 상태줄이 같은 주기에서 주간 0% 보고 → 초기화 알림 1회
        now = T0.AddMinutes(2);
        bridge = Make(SourceKind.ClaudeStatusline, now, 52, 0);
        Apply(await collector.CollectLocalAsync(CancellationToken.None));
        Assert.Equal(0, sm.Current.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Single(fired, e => e.WindowId == "seven_day" && e.Kind == AlertKind.Reset);

        // 3) 몇 분 뒤 직접 조회가 여전히 리셋 전 87%를 반환해도 주간은 0% 유지, 5시간은 최신 직접 조회(60%) 사용
        now = T0.AddMinutes(6);
        directFive = 60;
        directSeven = 87;
        Apply(await collector.CollectAsync(CancellationToken.None));
        Assert.Equal(60, sm.Current.Windows.Single(w => w.Id == "five_hour").UsedPercent);
        Assert.Equal(0, sm.Current.Windows.Single(w => w.Id == "seven_day").UsedPercent);

        // 4) 이후 상태줄 1% → 직접 조회 87% → 상태줄 12% → 직접 조회 87% 반복해도 87%로 튀지 않고 추가 알람 0건
        now = T0.AddMinutes(7);
        bridge = Make(SourceKind.ClaudeStatusline, now, 62, 1);
        Apply(await collector.CollectLocalAsync(CancellationToken.None));
        now = T0.AddMinutes(12);
        directFive = 65;
        Apply(await collector.CollectAsync(CancellationToken.None));
        Assert.Equal(1, sm.Current.Windows.Single(w => w.Id == "seven_day").UsedPercent);

        now = T0.AddMinutes(40);
        bridge = Make(SourceKind.ClaudeStatusline, now, 92, 12);
        Apply(await collector.CollectLocalAsync(CancellationToken.None));
        now = T0.AddMinutes(45);
        directFive = 93;
        Apply(await collector.CollectAsync(CancellationToken.None));
        Assert.Equal(12, sm.Current.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Equal(93, sm.Current.Windows.Single(w => w.Id == "five_hour").UsedPercent);

        // 주간 한도 알림은 최초 80% 1건 + 리셋권 초기화 1건뿐(핑퐁 없음)
        Assert.Equal(2, fired.Count(e => e.WindowId == "seven_day"));
    }

    [Fact]
    public async Task Restart_after_reset_voucher_keeps_recent_statusline_value_and_recovers_on_next_cycle()
    {
        var now = T0.AddMinutes(10);
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var directSeven = 87.0;
        var directReset = WeeklyReset;
        var bridge = Make(SourceKind.ClaudeStatusline, now.AddMinutes(-5), 90, 12);

        // 재시작 직후(메모리 불일치 기록 없음): 최근 5분 전 공식 상태줄(12%)과 직접 조회(87%)가 충돌하면 즉시 12% 유지
        await using var collector = new ClaudeCollector(
            () => settings,
            (_, _) => Task.FromResult(Make(SourceKind.ClaudeOAuthUsage, now, 92, directSeven, directReset)),
            _ => bridge,
            () => now,
            () => Acc);

        var first = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(12, first.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Single(Diverged(collector, now), c => c.Kind == ClaudeCycleKind.Direct);

        // 다음 주 새 리셋 주기가 시작되면 불일치 기록이 자동 해제되고 직접 조회 값을 정상 사용한다.
        now = WeeklyReset.AddHours(1);
        directReset = WeeklyReset.AddDays(7);
        directSeven = 35;
        var nextCycle = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(35, nextCycle.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Empty(Diverged(collector, now));
    }

    [Fact]
    public async Task Normal_web_usage_increase_without_recent_conflict_uses_direct_value()
    {
        var now = T0.AddHours(2);
        var settings = new AppSettings { ClaudeDirectQuery = true };
        // 2시간 전 상태줄(15%) 이후 웹에서만 사용해 5시간 45%, 주간 40%로 증가한 정상 케이스
        var bridge = Make(SourceKind.ClaudeStatusline, T0, 15, 15);
        await using var collector = new ClaudeCollector(
            () => settings,
            (_, _) => Task.FromResult(Make(SourceKind.ClaudeOAuthUsage, now, 45, 40)),
            _ => bridge,
            () => now,
            () => Acc);

        var result = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(45, result.Windows.Single(w => w.Id == "five_hour").UsedPercent);
        Assert.Equal(40, result.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Empty(Diverged(collector, now));
    }

    [Fact]
    public void NotificationPolicy_blocks_repeated_mid_cycle_drop_resets_but_allows_real_next_cycle_reset()
    {
        var state = new NotificationState();
        var t = T0;
        ProviderSnapshot Snap(double used, DateTimeOffset at, DateTimeOffset reset) => new()
        {
            Provider = ProviderId.Claude, Status = SourceStatus.Ok, Source = SourceKind.ClaudeStatusline,
            Account = Acc, ObservedAtUtc = at,
            Windows = [new UsageWindow { Id = "seven_day", DisplayName = "주간 한도 (7일)", DurationMinutes = 10080, UsedPercent = used, ResetsAtUtc = reset, ObservedAtUtc = at }],
        };

        // 87% → 0% (첫 리셋권 사용): 초기화 알림 1회
        NotificationPolicy.Evaluate(state, Snap(87, t, WeeklyReset), AlertSettings.Default, t);
        var firstReset = NotificationPolicy.Evaluate(state, Snap(0, t.AddMinutes(1), WeeklyReset), AlertSettings.Default, t.AddMinutes(1));
        Assert.Contains(firstReset, e => e.Kind == AlertKind.Reset);

        // 같은 주기에서 87% → 12% 핑퐁이 들어와도 중복 초기화 알림은 막힌다.
        NotificationPolicy.Evaluate(state, Snap(87, t.AddMinutes(2), WeeklyReset), AlertSettings.Default, t.AddMinutes(2));
        var secondDrop = NotificationPolicy.Evaluate(state, Snap(12, t.AddMinutes(3), WeeklyReset), AlertSettings.Default, t.AddMinutes(3));
        Assert.DoesNotContain(secondDrop, e => e.Kind == AlertKind.Reset);

        // 실제 다음 주 리셋 주기가 오면 정상적으로 초기화 알림이 다시 동작한다.
        var nextWeek = WeeklyReset.AddMinutes(5);
        var realReset = NotificationPolicy.Evaluate(state, Snap(0, nextWeek, WeeklyReset.AddDays(7)), AlertSettings.Default, nextWeek);
        Assert.Contains(realReset, e => e.Kind == AlertKind.Reset);
    }

    [Fact]
    public async Task Stale_old_claude_session_writing_high_bridge_value_does_not_overwrite_direct_reset_value()
    {
        var now = T0;
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var bridge = Make(SourceKind.ClaudeStatusline, T0.AddMinutes(-1), 97, 87);

        await using var collector = new ClaudeCollector(
            () => settings,
            (_, _) => Task.FromResult(Make(SourceKind.ClaudeOAuthUsage, now, 97, 13)),
            _ => bridge,
            () => now,
            () => Acc);

        // 직접 조회가 리셋권 반영된 13%를 보고(브리지는 구세션 87%) → 13% 채택 + 상태줄 불일치 주기 기록
        var first = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(13, first.Windows.Single(w => w.Id == "seven_day").UsedPercent);

        // 몇 분 뒤 구세션(2.1.357)이 다시 87%를 브리지에 써서 로컬 이벤트가 와도 13%를 유지한다.
        now = T0.AddMinutes(5);
        bridge = Make(SourceKind.ClaudeStatusline, now, 97, 87);
        var local = await collector.CollectLocalAsync(CancellationToken.None);
        Assert.Equal(13, local.Windows.Single(w => w.Id == "seven_day").UsedPercent);

        // 새 세션이 정상값 14%를 쓰면 상태줄 불일치가 해소되고 14%로 갱신된다.
        now = T0.AddMinutes(6);
        bridge = Make(SourceKind.ClaudeStatusline, now, 98, 14);
        var recovered = await collector.CollectLocalAsync(CancellationToken.None);
        Assert.Equal(14, recovered.Windows.Single(w => w.Id == "seven_day").UsedPercent);
    }

    [Fact]
    public void MergeStatusline_rejects_older_claude_session_jumping_weekly_usage_back_up()
    {
        var resetUnix = WeeklyReset.ToUnixTimeSeconds();
        var freshJson = $"{{\"version\":\"2.1.358\",\"rate_limits\":{{\"seven_day\":{{\"used_percentage\":13,\"resets_at\":{resetUnix}}}}}}}";
        var staleOldJson = $"{{\"version\":\"2.1.357\",\"rate_limits\":{{\"seven_day\":{{\"used_percentage\":87,\"resets_at\":{resetUnix}}}}}}}";

        var rec1 = AIUsageMonitor.Core.Parsing.ClaudeParsers.MergeStatusline(null, freshJson, "acc-1", T0);
        Assert.NotNull(rec1);
        Assert.Equal(13, rec1!.Windows["seven_day"].UsedPercent);

        // 50분 뒤 구버전 세션(2.1.357)이 같은 주기에 87%를 덮어쓰려 해도 거부된다.
        var rec2 = AIUsageMonitor.Core.Parsing.ClaudeParsers.MergeStatusline(rec1, staleOldJson, "acc-1", T0.AddMinutes(50));
        Assert.Null(rec2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("old-session")]
    public void H3_old_client_reporting_both_windows_never_restores_weekly_high(string? oldSession)
    {
        var rec = Merge(null, Payload("2.1.358", "new-session", 40, 13), T0);

        // +10분: 5시간 값은 받아들여도 주간 87%는 거부하고, 주간 창에 기록된 버전은 낮아지지 않는다.
        rec = Merge(rec, Payload("2.1.357", oldSession, 41, 87), T0.AddMinutes(10));
        Assert.Equal(41, rec.Windows["five_hour"].UsedPercent);
        Assert.Equal(13, rec.Windows["seven_day"].UsedPercent);
        Assert.Equal("2.1.358", rec.Windows["seven_day"].ClaudeCodeVersion);
        Assert.Equal(T0, rec.Windows["seven_day"].ObservedAtUtc);

        // +50분: 같은 버전 유예(30분)가 지나도 구버전이므로 거부한다.
        rec = Merge(rec, Payload("2.1.357", oldSession, 42, 87), T0.AddMinutes(50));
        Assert.Equal(42, rec.Windows["five_hour"].UsedPercent);
        Assert.Equal(13, rec.Windows["seven_day"].UsedPercent);

        // 새 세션의 정상 증가는 그대로 반영한다.
        rec = Merge(rec, Payload("2.1.358", "new-session", 45, 14), T0.AddMinutes(55));
        Assert.Equal(14, rec.Windows["seven_day"].UsedPercent);
    }

    [Theory]
    [InlineData("2.1.357")]
    [InlineData("2.1.358")]
    public void H3_idle_session_repeating_cached_value_is_not_a_fresh_observation(string idleVersion)
    {
        // 리셋권 사용 전에 두 세션이 87%를 보고했고, 이후 새 세션만 응답을 받아 13%를 보고한다.
        var rec = Merge(null, Payload(idleVersion, "idle", 40, 87), T0);
        rec = Merge(rec, Payload("2.1.358", "active", 41, 13), T0.AddMinutes(5));
        Assert.Equal(13, rec.Windows["seven_day"].UsedPercent);

        // 유휴 세션의 반복 보고는 시간이 아무리 지나도(30분·2시간 유예 뒤에도) 두 창 모두 덮어쓰지 않는다.
        foreach (var after in new[] { TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(50), TimeSpan.FromHours(3), TimeSpan.FromHours(20) })
        {
            rec = Merge(rec, Payload(idleVersion, "idle", 40, 87), T0 + after);
            Assert.Equal(41, rec.Windows["five_hour"].UsedPercent);
            Assert.Equal(13, rec.Windows["seven_day"].UsedPercent);
            Assert.Equal(T0.AddMinutes(5), rec.UpdatedAtUtc);
        }

        // 유휴 세션이 새 응답을 받아 값이 바뀌면 다시 받아들인다.
        rec = Merge(rec, Payload(idleVersion, "idle", 43, 15), T0.AddHours(21));
        Assert.Equal(15, rec.Windows["seven_day"].UsedPercent);
    }

    [Fact]
    public void H3_first_seen_old_client_is_not_trusted_even_after_two_hours()
    {
        var rec = Merge(null, Payload("2.1.358", "active", 40, 13), T0);
        rec = Merge(rec, Payload("2.1.357", "old", 41, 87), T0.AddHours(3));
        rec = Merge(rec, Payload("2.1.357", "old", 41, 87), T0.AddHours(6));
        Assert.Equal(13, rec.Windows["seven_day"].UsedPercent);
    }

    [Fact]
    public void H3_reads_records_written_before_session_tracking()
    {
        var reset = WeeklyReset.ToString("O");
        var legacy = JsonSerializer.Deserialize(
            $"{{\"version\":1,\"updatedAtUtc\":\"{T0:O}\",\"accountKey\":\"acc-1\",\"claudeCodeVersion\":\"2.1.358\",\"windows\":{{" +
            $"\"seven_day\":{{\"usedPercent\":13,\"resetsAtUtc\":\"{reset}\",\"observedAtUtc\":\"{T0:O}\"}}}}}}",
            BridgeJsonContext.Default.ClaudeBridgeRecord)!;
        Assert.Null(legacy.Sessions);

        // 기록 전체에만 있던 버전을 창별 버전으로 옮겨, 구세션이 5시간 값을 쓴 뒤에도 구버전으로 판단한다.
        var rec = Merge(legacy, Payload("2.1.357", null, 41, 87), T0.AddMinutes(10));
        rec = Merge(rec, Payload("2.1.357", null, 42, 87), T0.AddMinutes(50));
        Assert.Equal(13, rec.Windows["seven_day"].UsedPercent);
        Assert.Equal("2.1.358", rec.Windows["seven_day"].ClaudeCodeVersion);
    }

    [Fact]
    public void H3_tracked_sessions_are_bounded_hashed_and_repeats_do_not_rewrite_the_file()
    {
        ClaudeBridgeRecord? rec = null;
        for (var i = 0; i < 200; i++) rec = Merge(rec, Payload("2.1.358", $"session-{i}", 40, 13), T0.AddSeconds(i));
        Assert.Equal(64, rec!.Sessions!.Count);
        Assert.DoesNotContain(rec.Sessions.Keys, k => k.Contains("session"));

        rec = Merge(rec, Payload("2.1.358", "active", 41, 14), T0.AddSeconds(300));
        Assert.Null(ClaudeParsers.MergeStatusline(rec, Payload("2.1.358", "session-199", 40, 13), "acc-1", T0.AddSeconds(400)));

        // 오래 보이지 않은 세션은 정리한다.
        rec = Merge(rec, Payload("2.1.358", "active", 42, 15), T0.AddDays(9));
        Assert.Single(rec.Sessions!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M6_stale_high_stays_blocked_after_restart(bool bridgeEventFirst)
    {
        var now = T0;
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var bridge = Make(SourceKind.ClaudeStatusline, T0.AddMinutes(-1), 97, 87);
        await using var before = new ClaudeCollector(() => settings,
            (_, _) => Task.FromResult(Make(SourceKind.ClaudeOAuthUsage, now, 97, 13)), _ => bridge, () => now, () => Acc);
        Assert.Equal(13, Weekly(await before.CollectAsync(CancellationToken.None)));

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"aum-m6-{Guid.NewGuid():N}.json");
        try
        {
            JsonStore.Save(path, new SnapshotCache { ClaudeDivergedCycles = before.CopyDivergedCycles(now) });
            var cache = JsonStore.Load(path, () => new SnapshotCache());
            Assert.Equal(87, Assert.Single(cache.ClaudeDivergedCycles, c => c.Kind == ClaudeCycleKind.Statusline).RejectedHighPercent);

            // 40분 뒤 재시작: 직접 조회는 실패하고 구세션은 계속 87%를 쓴다.
            now = T0.AddMinutes(40);
            bridge = Make(SourceKind.ClaudeStatusline, now, 98, 87);
            await using var after = new ClaudeCollector(() => settings,
                (_, _) => Task.FromResult(CollectResult.Fail(CollectErrorKind.Network, "offline", SourceKind.ClaudeOAuthUsage)), _ => bridge, () => now, () => Acc);
            after.RestoreDivergedCycles(cache.ClaudeDivergedCycles, now);
            var first = bridgeEventFirst ? await after.CollectLocalAsync(CancellationToken.None) : await after.CollectAsync(CancellationToken.None);
            Assert.Equal(13, Weekly(first));
            Assert.Equal(98, first.Windows.Single(w => w.Id == "five_hour").UsedPercent);
            Assert.Equal(Acc.Plan, first.Account?.Plan);

            // 다시 저장해도 판단 근거가 남는다.
            Assert.Contains(after.CopyDivergedCycles(now), c => c.Kind == ClaudeCycleKind.Statusline && c.WindowId == "seven_day");
            Assert.Contains(after.CopyDivergedCycles(now), c => c.Kind == ClaudeCycleKind.Baseline && c.UsedPercent == 13);
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public async Task M6_restored_baseline_is_ignored_for_another_account_or_expired_cycle()
    {
        var settings = new AppSettings { ClaudeDirectQuery = true };
        ClaudeDivergedCycle Baseline(string account, DateTimeOffset reset) =>
            new(account, "seven_day", reset) { Kind = ClaudeCycleKind.Baseline, UsedPercent = 13, ObservedAtUtc = T0, Source = SourceKind.ClaudeOAuthUsage };
        var now = T0.AddMinutes(5);
        foreach (var cycle in new[] { Baseline("acc-2", WeeklyReset), Baseline("acc-1", T0.AddMinutes(1)) })
        {
            await using var collector = new ClaudeCollector(() => settings,
                (_, _) => Task.FromResult(CollectResult.Fail(CollectErrorKind.Network, "offline", SourceKind.ClaudeOAuthUsage)),
                _ => Make(SourceKind.ClaudeStatusline, now, 50, 87), () => now, () => Acc);
            collector.RestoreDivergedCycles([cycle], now);
            Assert.Equal(87, Weekly(await collector.CollectLocalAsync(CancellationToken.None)));
        }
    }

    [Fact]
    public void M6_cycles_saved_by_previous_version_are_read_as_direct()
    {
        var cycle = JsonSerializer.Deserialize<ClaudeDivergedCycle>(
            $"{{\"accountKey\":\"acc-1\",\"windowId\":\"seven_day\",\"resetsAtUtc\":\"{WeeklyReset:O}\"}}", JsonStore.Options)!;
        Assert.Equal(ClaudeCycleKind.Direct, cycle.Kind);
        Assert.Equal(WeeklyReset, cycle.ResetsAtUtc);
    }

    [Fact]
    public async Task M7_direction_flip_records_statusline_divergence()
    {
        var now = T0;
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var directSeven = 87.0;
        var directOk = true;
        var bridge = Make(SourceKind.ClaudeStatusline, T0.AddMinutes(-1), 50, 12);
        await using var collector = new ClaudeCollector(() => settings,
            (_, _) => Task.FromResult(directOk ? Make(SourceKind.ClaudeOAuthUsage, now, 50, directSeven)
                : CollectResult.Fail(CollectErrorKind.Network, "offline", SourceKind.ClaudeOAuthUsage)), _ => bridge, () => now, () => Acc);

        // 처음에는 직접 조회가 구값(87%)이라 상태줄 12%를 쓴다.
        Assert.Equal(12, Weekly(await collector.CollectAsync(CancellationToken.None)));
        Assert.Single(Diverged(collector, now), c => c.Kind == ClaudeCycleKind.Direct);

        // 같은 조회에서 직접 조회는 13%로 정상화되고 구세션이 상태줄에 87%를 써 방향이 뒤집힌다.
        now = T0.AddMinutes(5);
        directSeven = 13;
        bridge = Make(SourceKind.ClaudeStatusline, now.AddSeconds(-10), 50, 87);
        Assert.Equal(13, Weekly(await collector.CollectAsync(CancellationToken.None)));
        Assert.Equal(87, Assert.Single(Diverged(collector, now), c => c.Kind == ClaudeCycleKind.Statusline).RejectedHighPercent);

        // 급증 유예(30분)가 지난 뒤에도 기억한 구값은 막는다.
        directOk = false;
        now = T0.AddMinutes(50);
        bridge = Make(SourceKind.ClaudeStatusline, now, 50, 87);
        Assert.Equal(13, Weekly(await collector.CollectLocalAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task M8_gradual_growth_is_allowed_while_stale_high_stays_blocked()
    {
        var now = T0;
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var bridge = Make(SourceKind.ClaudeStatusline, T0.AddMinutes(-1), 50, 87);
        await using var collector = new ClaudeCollector(() => settings,
            (_, _) => Task.FromResult(Make(SourceKind.ClaudeOAuthUsage, now, 50, 13)), _ => bridge, () => now, () => Acc);
        Assert.Equal(13, Weekly(await collector.CollectAsync(CancellationToken.None)));

        async Task<double?> Local(double minutes, double weekly)
        {
            now = T0.AddMinutes(minutes);
            bridge = Make(SourceKind.ClaudeStatusline, now, 50, weekly);
            return Weekly(await collector.CollectLocalAsync(CancellationToken.None));
        }

        // 직접 조회가 최근이면 정상 증가는 허용하고, 구값과 비슷하거나 20%p 이상 급증한 값은 거부한다.
        Assert.Equal(20, await Local(5, 20));
        Assert.Equal(13, await Local(6, 87));
        Assert.Equal(13, await Local(7, 83));
        Assert.Equal(13, await Local(8, 45));

        // 직접 조회가 계속 막혀 기준이 오래되면 급증만으로는 막지 않지만, 구값 반복은 계속 막는다.
        Assert.Equal(45, await Local(60, 45));
        Assert.Equal(13, await Local(61, 87));

        // 점진적으로 실제 87%에 도달한 사용은 막지 않는다.
        foreach (var used in new double[] { 60, 75, 80, 84, 87, 90 })
            Assert.Equal(used, await Local(120 + used, used));
    }
}
