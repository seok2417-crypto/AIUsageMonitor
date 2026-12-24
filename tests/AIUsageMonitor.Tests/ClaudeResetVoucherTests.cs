using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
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
        Assert.Single(collector.CopyDivergedCycles(now));

        // 다음 주 새 리셋 주기가 시작되면 불일치 기록이 자동 해제되고 직접 조회 값을 정상 사용한다.
        now = WeeklyReset.AddHours(1);
        directReset = WeeklyReset.AddDays(7);
        directSeven = 35;
        var nextCycle = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(35, nextCycle.Windows.Single(w => w.Id == "seven_day").UsedPercent);
        Assert.Empty(collector.CopyDivergedCycles(now));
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
        Assert.Empty(collector.CopyDivergedCycles(now));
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
}
