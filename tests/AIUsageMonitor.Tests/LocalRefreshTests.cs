using AIUsageMonitor.Core;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Tests;

/// <summary>2026-10-25 사용자 화면 재현: 직접 조회가 정상인데 로컬 재확인이 "연결 필요"로 덮어쓰던 문제.</summary>
public class LocalRefreshTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-10-25T06:00:00Z");

    static CollectResult Data(double used, DateTimeOffset at, SourceKind source) =>
        CollectResult.Ok(source, new AccountInfo { Key = "a" }, new[]
        {
            new UsageWindow { Id = "five_hour", DisplayName = "5시간 한도", UsedPercent = used, ObservedAtUtc = at, ResetsAtUtc = at.AddHours(5) },
        }, at);

    static AppSettings Direct => new() { ClaudeDirectQuery = true };

    [Fact]
    public async Task Local_refresh_without_bridge_record_keeps_direct_result()
    {
        var notConfigured = CollectResult.Fail(CollectErrorKind.NotConfigured, "연동되었습니다…", SourceKind.ClaudeStatusline);
        await using var c = new ClaudeCollector(() => Direct, (_, _) => Task.FromResult(Data(42, T0, SourceKind.ClaudeOAuthUsage)), _ => notConfigured, () => T0);
        Assert.True((await c.CollectAsync(CancellationToken.None)).Success);
        var local = await c.CollectLocalAsync(CancellationToken.None);
        Assert.True(local.Success);
        Assert.Equal(SourceKind.ClaudeOAuthUsage, local.Source);
        Assert.Equal(42, local.Windows[0].UsedPercent);
    }

    [Fact]
    public async Task Local_refresh_uses_bridge_only_when_newer_than_direct()
    {
        var bridge = Data(30, T0.AddMinutes(-10), SourceKind.ClaudeStatusline);
        await using var c = new ClaudeCollector(() => Direct, (_, _) => Task.FromResult(Data(42, T0, SourceKind.ClaudeOAuthUsage)), _ => bridge, () => T0);
        await c.CollectAsync(CancellationToken.None);
        Assert.Equal(SourceKind.ClaudeOAuthUsage, (await c.CollectLocalAsync(CancellationToken.None)).Source);
        bridge = Data(50, T0.AddMinutes(1), SourceKind.ClaudeStatusline);
        var newer = await c.CollectLocalAsync(CancellationToken.None);
        Assert.Equal(SourceKind.ClaudeStatusline, newer.Source);
        Assert.Equal(50, newer.Windows[0].UsedPercent);
    }
}
