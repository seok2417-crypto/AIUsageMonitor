namespace AIUsageMonitor.Core;

/// <summary>Freshness thresholds per source. A stale value is still the last known value, not an error.</summary>
public static class Freshness
{
    /// <summary>Codex is polled every 1–3 minutes; 10 minutes without success means something is off.</summary>
    public static readonly TimeSpan CodexStaleAfter = TimeSpan.FromMinutes(10);
    /// <summary>The Claude statusline only updates while Claude Code is in use, so idle periods are normal.</summary>
    public static readonly TimeSpan ClaudeStatuslineStaleAfter = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ClaudeDirectStaleAfter = TimeSpan.FromMinutes(15);

    public static TimeSpan For(SourceKind k) => k switch
    {
        SourceKind.CodexAppServer => CodexStaleAfter,
        SourceKind.ClaudeStatusline => ClaudeStatuslineStaleAfter,
        SourceKind.ClaudeOAuthUsage => ClaudeDirectStaleAfter,
        SourceKind.AntigravityCli => TimeSpan.FromMinutes(15),
        _ => CodexStaleAfter,
    };
}

/// <summary>Exponential backoff with cap; honours Retry-After.</summary>
public static class Backoff
{
    public static readonly TimeSpan Base = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(30);

    public static TimeSpan Next(int consecutiveFailures, TimeSpan? retryAfter)
    {
        if (retryAfter is TimeSpan ra && ra > TimeSpan.Zero)
            return ra > TimeSpan.FromHours(6) ? TimeSpan.FromHours(6) : ra;
        var n = Math.Clamp(consecutiveFailures - 1, 0, 10);
        var t = TimeSpan.FromTicks(Base.Ticks * (1L << n));
        return t > Cap ? Cap : t;
    }
}

/// <summary>
/// Pure state transitions for one provider. Guards against out-of-order responses and cross-account cache leaks.
/// </summary>
public sealed class ProviderStateMachine
{
    long _issued;
    long _applied;
    public ProviderSnapshot Current { get; private set; }
    public int ConsecutiveFailures { get; private set; }

    public ProviderStateMachine(ProviderSnapshot initial) => Current = initial;

    /// <summary>Returns a sequence number to pass back to <see cref="Apply"/>.</summary>
    public long BeginRequest()
    {
        var seq = Interlocked.Increment(ref _issued);
        Current = Current with { IsRefreshing = true };
        return seq;
    }

    /// <summary>Applies a result. Returns false when the result is older than one already applied.</summary>
    public bool Apply(long seq, CollectResult r, DateTimeOffset nowUtc)
    {
        if (seq <= _applied) return false;
        _applied = seq;
        var refreshing = seq < Interlocked.Read(ref _issued);

        if (r.Success)
        {
            ConsecutiveFailures = 0;
            Current = new ProviderSnapshot
            {
                Provider = Current.Provider,
                Source = r.Source,
                Status = SourceStatus.Ok,
                // 대체 데이터 표시 중의 원격 실패 안내(정상 결과에서는 null)
                Message = r.Message,
                Account = r.Account,
                Windows = r.Windows,
                ObservedAtUtc = r.ObservedAtUtc ?? nowUtc,
                LastAttemptUtc = nowUtc,
                IsLastKnown = false,
                IsRefreshing = refreshing,
                UsageBlocked = r.UsageBlocked,
                NextRetryUtc = r.NextRetryUtc,
                RetryError = r.RetryError,
            };
            return true;
        }

        ConsecutiveFailures++;
        var status = r.Error switch
        {
            CollectErrorKind.NotConfigured => SourceStatus.NotConfigured,
            CollectErrorKind.NotInstalled => SourceStatus.NotInstalled,
            CollectErrorKind.AuthRequired => SourceStatus.AuthRequired,
            CollectErrorKind.Unsupported => SourceStatus.Unsupported,
            CollectErrorKind.RateLimited => SourceStatus.RateLimited,
            _ => SourceStatus.Failed,
        };
        // Keep last known numbers only when they can still be attributed to the same account.
        var keep = Current.HasData && (r.Account?.Key == null || r.Account.Key == Current.Account?.Key)
                   && status is not (SourceStatus.NotConfigured or SourceStatus.NotInstalled);
        var retry = r.NextRetryUtc ?? (status is SourceStatus.Failed or SourceStatus.RateLimited
            ? nowUtc + Backoff.Next(ConsecutiveFailures, r.RetryAfter)
            : (DateTimeOffset?)null);
        Current = Current with
        {
            Source = r.Source == SourceKind.None ? Current.Source : r.Source,
            Status = status,
            Message = r.Message,
            Windows = keep ? Current.Windows : Array.Empty<UsageWindow>(),
            Account = keep ? Current.Account : r.Account,
            ObservedAtUtc = keep ? Current.ObservedAtUtc : null,
            UsageBlocked = keep ? Current.UsageBlocked : null,
            IsLastKnown = keep,
            LastAttemptUtc = nowUtc,
            IsRefreshing = refreshing,
            NextRetryUtc = retry,
            RetryError = r.RetryError ?? (retry.HasValue ? r.Error : null),
        };
        return true;
    }

    /// <summary>Restores a cached snapshot at startup; always marked as last known until refreshed.</summary>
    public void Restore(ProviderSnapshot cached)
    {
        if (!cached.HasData && cached.Status != SourceStatus.RateLimited && cached.RetryError != CollectErrorKind.RateLimited) return;
        // Recheck the credentials at startup. For older snapshots the fallback stored only the error text.
        var retryWasClaudeAuth = cached.Provider == ProviderId.Claude && (cached.RetryError == CollectErrorKind.AuthRequired ||
            (cached.RetryError is null && (cached.Status == SourceStatus.AuthRequired ||
                cached.Message?.StartsWith("계정 직접 조회 실패: Claude Code 로그인 토큰이 만료", StringComparison.Ordinal) == true ||
                cached.Message?.StartsWith("계정 직접 조회 실패: Claude Code CLI 로그인이 없습니다", StringComparison.Ordinal) == true ||
                cached.Message?.StartsWith("계정 직접 조회 실패: Claude 인증이 거부", StringComparison.Ordinal) == true)));
        var retryError = cached.RetryError ?? (cached.Status == SourceStatus.RateLimited ? CollectErrorKind.RateLimited : (CollectErrorKind?)null);
        Current = cached with { IsLastKnown = cached.HasData, IsRefreshing = false,
            Status = cached.HasData ? SourceStatus.Ok : SourceStatus.RateLimited, Message = cached.HasData ? null : cached.Message,
            NextRetryUtc = retryWasClaudeAuth ? null : cached.NextRetryUtc, RetryError = retryWasClaudeAuth ? null : retryError };
    }

    /// <summary>Status to display at <paramref name="nowUtc"/>: Ok data older than the source threshold becomes Stale.</summary>
    public static SourceStatus EffectiveStatus(ProviderSnapshot s, DateTimeOffset nowUtc)
    {
        if (s.Status == SourceStatus.Ok && s.ObservedAtUtc is DateTimeOffset o && nowUtc - o > Freshness.For(s.Source))
            return SourceStatus.Stale;
        return s.Status;
    }
}
