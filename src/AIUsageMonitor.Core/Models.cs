namespace AIUsageMonitor.Core;

public enum ProviderId { Codex, Claude, Antigravity }

/// <summary>Trust state of one provider's data, independent of the other provider.</summary>
public enum SourceStatus
{
    /// <summary>Nothing configured yet (e.g. Claude statusline bridge not linked).</summary>
    NotConfigured,
    /// <summary>The provider client could not be found on this PC.</summary>
    NotInstalled,
    /// <summary>First query in flight, no data yet.</summary>
    Loading,
    Ok,
    /// <summary>Last successful data is older than the source's freshness threshold.</summary>
    Stale,
    AuthRequired,
    /// <summary>The connected account/plan does not expose subscription limits.</summary>
    Unsupported,
    /// <summary>Provider asked us to slow down (429).</summary>
    RateLimited,
    Failed,
}

public enum SourceKind
{
    None,
    CodexAppServer,
    ClaudeStatusline,
    ClaudeOAuthUsage,
    DevSimulation,
    AntigravityCli,
}

/// <summary>One limit window (e.g. 5-hour, weekly). Values are nullable on purpose: missing is not zero.</summary>
public sealed record UsageWindow
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public long? DurationMinutes { get; init; }
    /// <summary>Used percent as reported by the provider (0..100, may exceed 100 for spend limits).</summary>
    public double? UsedPercent { get; init; }
    public DateTimeOffset? ResetsAtUtc { get; init; }
    /// <summary>When this specific window was last observed (sources may update windows independently).</summary>
    public DateTimeOffset? ObservedAtUtc { get; init; }
    /// <summary>Overrides the snapshot source for a window carried over from another source.</summary>
    public SourceKind? ObservationSource { get; init; }
    /// <summary>Optional group label when a provider has more than one metered bucket.</summary>
    public string? Group { get; init; }

    public double? RemainingPercent => UsedPercent is double u ? Math.Max(0, 100 - u) : null;
    public double BarFraction => UsedPercent is double u ? Math.Clamp(u / 100.0, 0, 1) : 0;
}

public sealed record AccountInfo
{
    /// <summary>Stable identifier used only to keep caches of different accounts apart. Never shown.</summary>
    public string? Key { get; init; }
    public string? Email { get; init; }
    public string? Plan { get; init; }
    public bool Verified { get; init; }
}

/// <summary>Immutable state of one provider shown identically by the dashboard and the tray.</summary>
public sealed record ProviderSnapshot
{
    public required ProviderId Provider { get; init; }
    public SourceKind Source { get; init; }
    public SourceStatus Status { get; init; }
    /// <summary>Short user-facing message for non-OK states (Korean). Never contains raw errors.</summary>
    public string? Message { get; init; }
    public AccountInfo? Account { get; init; }
    public IReadOnlyList<UsageWindow> Windows { get; init; } = Array.Empty<UsageWindow>();
    /// <summary>When the numbers in <see cref="Windows"/> were observed. Not rewritten on failure.</summary>
    public DateTimeOffset? ObservedAtUtc { get; init; }
    /// <summary>When the last query attempt finished (success or not).</summary>
    public DateTimeOffset? LastAttemptUtc { get; init; }
    /// <summary>True when the windows are a previous successful result shown during a failure or after restart.</summary>
    public bool IsLastKnown { get; init; }
    public bool IsRefreshing { get; init; }
    /// <summary>Provider says ordinary usage is blocked right now (may be true even when a short window has room).</summary>
    public bool? UsageBlocked { get; init; }
    public DateTimeOffset? NextRetryUtc { get; init; }
    public CollectErrorKind? RetryError { get; init; }

    public bool HasData => Windows.Count > 0;

    public static ProviderSnapshot Empty(ProviderId p, SourceStatus status, string? message = null) =>
        new() { Provider = p, Status = status, Message = message };
}

public static class ProviderInfo
{
    public static string Name(ProviderId p) => p.ToString();
}
