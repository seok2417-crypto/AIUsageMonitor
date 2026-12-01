using System;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;

namespace AIUsageMonitor.Services;

/// <summary>
/// 개발용 상태 시뮬레이션. <c>--dev-sim &lt;시나리오&gt;</c>로 실행할 때만 쓰이며, 화면에 "개발용 시뮬레이션"이 항상 표시된다.
/// 캐시·알림 상태 파일에는 기록하지 않는다.
/// </summary>
public sealed class DevSimulationCollector : IUsageCollector
{
    readonly string _scenario;
    public DevSimulationCollector(ProviderId p, string scenario) { Provider = p; _scenario = scenario; }
    public ProviderId Provider { get; }
    public bool SupportsPolling => true;
    public event EventHandler? DataMayHaveChanged { add { } remove { } }

    public async Task<CollectResult> CollectAsync(CancellationToken ct)
    {
        await Task.Delay(200, ct);
        var now = DateTimeOffset.UtcNow;
        if (Provider == ProviderId.Antigravity)
        {
            var highAg = _scenario == "high";
            UsageWindow Quota(string id, string group, string label, long minutes, double used) => new()
            {
                Id = id, Group = group, DisplayName = label, DurationMinutes = minutes, UsedPercent = used,
                ResetsAtUtc = now + TimeSpan.FromMinutes(minutes / 2), ObservedAtUtc = now,
            };
            return CollectResult.Ok(SourceKind.DevSimulation, null,
            [Quota("gemini-5h", "Gemini", "5시간 한도", 300, highAg ? 84 : 28), Quota("3p-5h", "Claude·GPT", "5시간 한도", 300, highAg ? 96 : 43),
             Quota("gemini-weekly", "Gemini", "주간 한도", 10080, highAg ? 82 : 19), Quota("3p-weekly", "Claude·GPT", "주간 한도", 10080, highAg ? 91 : 68)], now);
        }
        var codex = Provider == ProviderId.Codex;
        switch (_scenario)
        {
            case "empty":
                return codex
                    ? CollectResult.Fail(CollectErrorKind.NotInstalled, "이 PC에서 Codex를 찾지 못했습니다. Codex 앱 또는 Codex CLI를 설치하고 로그인해 주세요.", SourceKind.DevSimulation)
                    : CollectResult.Fail(CollectErrorKind.NotConfigured, "Claude Code 상태줄 연동이 필요합니다.", SourceKind.DevSimulation);
            case "errors":
                return codex
                    ? CollectResult.Fail(CollectErrorKind.AuthRequired, "Codex 로그인이 만료되었습니다. Codex 앱에서 다시 로그인해 주세요.", SourceKind.DevSimulation)
                    : CollectResult.Fail(CollectErrorKind.Network, "네트워크에 연결할 수 없습니다.", SourceKind.DevSimulation);
        }
        var high = _scenario == "high";
        var acc = new AccountInfo { Key = "dev-" + Provider, Email = "developer@example.com", Plan = codex ? "Plus" : "Max", Verified = true };
        UsageWindow W(string id, string name, long dur, double? used, TimeSpan? inT) => new()
        {
            Id = id, DisplayName = name, DurationMinutes = dur, UsedPercent = used,
            ResetsAtUtc = inT is TimeSpan t ? now + t : null, ObservedAtUtc = now,
        };
        var windows = codex
            ? new[]
            {
                W("codex:primary", "5시간 한도", 300, high ? 100 : 0.4, TimeSpan.FromMinutes(163)),
                W("codex:secondary", "주간 한도 (7일)", 10080, high ? 97 : 48, TimeSpan.FromHours(70)),
            }
            : new[]
            {
                W("five_hour", "5시간 한도", 300, high ? 83.5 : 76, TimeSpan.FromMinutes(-4)),
                W("seven_day", "주간 한도 (7일)", 10080, high ? 100 : 61, TimeSpan.FromHours(30)),
            };
        return CollectResult.Ok(SourceKind.DevSimulation, acc, windows, now, usageBlocked: high ? true : null);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
