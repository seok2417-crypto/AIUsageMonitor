namespace AIUsageMonitor.Core;

public enum CollectErrorKind
{
    None,
    NotConfigured,
    NotInstalled,
    AuthRequired,
    Unsupported,
    RateLimited,
    Timeout,
    Network,
    Server,
    FormatChanged,
    Other,
}

/// <summary>Outcome of one collection attempt by a provider collector.</summary>
public sealed record CollectResult
{
    public CollectErrorKind Error { get; init; }
    public string? Message { get; init; }
    public SourceKind Source { get; init; }
    public AccountInfo? Account { get; init; }
    public IReadOnlyList<UsageWindow> Windows { get; init; } = Array.Empty<UsageWindow>();
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public bool? UsageBlocked { get; init; }
    public TimeSpan? RetryAfter { get; init; }
    /// <summary>Remote retry deadline, also retained when local bridge data can be shown after a remote failure.</summary>
    public DateTimeOffset? NextRetryUtc { get; init; }
    public CollectErrorKind? RetryError { get; init; }

    public bool Success => Error == CollectErrorKind.None;

    public static CollectResult Ok(SourceKind source, AccountInfo? account, IReadOnlyList<UsageWindow> windows,
        DateTimeOffset observedAtUtc, bool? usageBlocked = null) =>
        new() { Source = source, Account = account, Windows = windows, ObservedAtUtc = observedAtUtc, UsageBlocked = usageBlocked };

    public static CollectResult Fail(CollectErrorKind kind, string message, SourceKind source = SourceKind.None, TimeSpan? retryAfter = null) =>
        new() { Error = kind, Message = message, Source = source, RetryAfter = retryAfter };
}

public interface IUsageCollector : IAsyncDisposable
{
    ProviderId Provider { get; }
    /// <summary>True when the source can be actively queried (polling makes sense).</summary>
    bool SupportsPolling { get; }
    /// <summary>Raised when the source signals that new data may be available (push/file change).</summary>
    event EventHandler? DataMayHaveChanged;
    Task<CollectResult> CollectAsync(CancellationToken ct);
}
