using System.Security.Cryptography;
using System.Text;

namespace AIUsageMonitor.Core;

public sealed record QuotaObservation(DateTimeOffset AtUtc, double UsedPercent);

public sealed record QuotaSeries(ProviderId Provider, string AccountHash, string WindowId, SourceKind Source,
    long DurationMinutes, DateTimeOffset ResetsAtUtc, List<QuotaObservation> Observations);

/// <summary>Weekly quota outlook: <see cref="ExhaustsAtUtc"/> is null when the current pace lasts until the reset.</summary>
public sealed record QuotaOutlook(DateTimeOffset ResetsAtUtc, DateTimeOffset? ExhaustsAtUtc);

/// <summary>Estimates whether a weekly subscription quota runs out before it resets, at the current pace.</summary>
internal sealed class QuotaForecast(IEnumerable<QuotaSeries>? saved = null)
{
    const long WeeklyMinutes = 10080;
    static readonly TimeSpan MinCycleElapsed = TimeSpan.FromHours(6);
    static readonly TimeSpan MinRecentSpan = TimeSpan.FromHours(1);
    static readonly TimeSpan RecentLookback = TimeSpan.FromDays(1);
    static readonly TimeSpan Bucket = TimeSpan.FromMinutes(10);
    // Providers may report a reset time that drifts by seconds between polls; treat that as the same cycle.
    static readonly TimeSpan ResetTolerance = TimeSpan.FromMinutes(5);

    readonly List<QuotaSeries> _series = saved?.Where(s => s?.Observations is { Count: > 0 } points && points.All(o => o != null) &&
        s.DurationMinutes == WeeklyMinutes).ToList() ?? [];

    public List<QuotaSeries> Copy() => _series.Select(s => s with { Observations = [.. s.Observations] }).ToList();

    public void Observe(ProviderSnapshot snapshot, DateTimeOffset now)
    {
        _series.RemoveAll(s => s.ResetsAtUtc <= now || s.Observations[^1].AtUtc < now - RecentLookback);
        if (AccountHash(snapshot) is not string account) return;
        _series.RemoveAll(s => s.Provider == snapshot.Provider && s.AccountHash != account);

        foreach (var window in snapshot.Windows)
        {
            if (!TryRead(snapshot, window, now, out var current)) continue;
            var source = window.ObservationSource ?? snapshot.Source;
            var reset = window.ResetsAtUtc!.Value;
            var series = Find(snapshot.Provider, window, source);
            if (series == null || !SameCycle(series.ResetsAtUtc, reset) ||
                series.Observations[^1].AtUtc > now ||
                current.AtUtc > series.Observations[^1].AtUtc && current.UsedPercent < series.Observations[^1].UsedPercent)
            {
                if (series != null) _series.Remove(series);
                _series.Add(new(snapshot.Provider, account, window.Id, source, WeeklyMinutes, reset, [current]));
                continue;
            }

            if (series.ResetsAtUtc != reset)
            {
                _series.Remove(series);
                _series.Add(series = series with { ResetsAtUtc = reset });
            }
            var observations = series.Observations;
            var previous = observations[^1];
            if (current.AtUtc <= previous.AtUtc) continue;
            // Keep the newest reading per ten minutes.
            if (current.AtUtc.UtcTicks / Bucket.Ticks == previous.AtUtc.UtcTicks / Bucket.Ticks)
                observations[^1] = current;
            else
                observations.Add(current);
            observations.RemoveAll(o => o.AtUtc < current.AtUtc - RecentLookback);
        }
    }

    public Dictionary<string, QuotaOutlook>? Estimate(ProviderSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.RetryError != null || snapshot.UsageBlocked == true || AccountHash(snapshot) is not string account) return null;
        Dictionary<string, QuotaOutlook>? outlooks = null;
        foreach (var window in snapshot.Windows)
        {
            if (!TryRead(snapshot, window, now, out var current) || current.UsedPercent >= 100) continue;
            var reset = window.ResetsAtUtc!.Value;

            // Primary: average rate since the cycle started (reset − 7 days). Needs only the current reading.
            var cycleElapsed = current.AtUtc - (reset - TimeSpan.FromMinutes(WeeklyMinutes));
            if (cycleElapsed < MinCycleElapsed) continue;
            var perMinute = current.UsedPercent / cycleElapsed.TotalMinutes;

            // Secondary: recent local rate, used only when it is faster (a burst the cycle average hides).
            var series = Find(snapshot.Provider, window, window.ObservationSource ?? snapshot.Source);
            if (series != null && series.AccountHash == account && SameCycle(series.ResetsAtUtc, reset) &&
                series.Observations.Count >= 3 && series.Observations[^1] == current)
            {
                var start = series.Observations[0];
                var span = current.AtUtc - start.AtUtc;
                var growth = current.UsedPercent - start.UsedPercent;
                if (span >= MinRecentSpan && growth >= 1)
                    perMinute = Math.Max(perMinute, growth / span.TotalMinutes);
            }

            DateTimeOffset? exhausts = null;
            if (perMinute > 0)
            {
                var minutesLeft = (100 - current.UsedPercent) / perMinute;
                if (minutesLeft < (reset - current.AtUtc).TotalMinutes)
                {
                    exhausts = current.AtUtc.AddMinutes(minutesLeft);
                    if (exhausts <= now) continue;
                }
            }
            (outlooks ??= new(StringComparer.Ordinal))[window.Id] = new(reset, exhausts);
        }
        return outlooks;
    }

    static bool SameCycle(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= ResetTolerance;

    QuotaSeries? Find(ProviderId provider, UsageWindow window, SourceKind source) =>
        _series.Find(s => s.Provider == provider && s.WindowId == window.Id && s.Source == source);

    static string? AccountHash(ProviderSnapshot snapshot)
    {
        if (snapshot.Status != SourceStatus.Ok || snapshot.IsLastKnown) return null;
        if (snapshot.Provider is ProviderId.Codex or ProviderId.Claude)
            return snapshot.Account is { Key: { Length: > 0 } key } account ? Hash($"{key}\0{account.Plan}") : null;
        if (snapshot.Provider == ProviderId.Antigravity)
            return snapshot.Account is { Key: { Length: > 0 } key } account
                ? Hash($"{key}\0{account.Plan}")
                : Hash("antigravity:local");
        return null;
    }

    static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    static bool TryRead(ProviderSnapshot snapshot, UsageWindow window, DateTimeOffset now, out QuotaObservation observation)
    {
        observation = default!;
        if (window.DurationMinutes != WeeklyMinutes || window.UsedPercent is not double used || !double.IsFinite(used) || used is < 0 or > 100 ||
            window.ResetsAtUtc is not DateTimeOffset reset || reset <= now ||
            (window.ObservedAtUtc ?? snapshot.ObservedAtUtc) is not DateTimeOffset at ||
            at > now || now - at > Freshness.For(window.ObservationSource ?? snapshot.Source) ||
            reset - at > TimeSpan.FromMinutes(WeeklyMinutes) + ResetTolerance) return false;
        observation = new(at, used);
        return true;
    }
}
