namespace AIUsageMonitor.Core;

public enum AlertKind { Threshold, Reset }

public sealed record AlertEvent(AlertKind Kind, ProviderId Provider, string WindowId, string WindowName, double? UsedPercent, int Threshold, bool Initial);

public sealed class WindowAlertState
{
    public double? LastUsed { get; set; }
    public DateTimeOffset? LastResetsAt { get; set; }
    public DateTimeOffset? LastObservedAtUtc { get; set; }
    /// <summary>Highest threshold already announced in the current window cycle (0 = none).</summary>
    public int HighestFired { get; set; }
    /// <summary>ResetsAtUtc of a cycle where a mid-cycle drop reset was already confirmed, preventing cross-source ping-pong alerts.</summary>
    public DateTimeOffset? MidCycleResetResetsAt { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class NotificationState
{
    public Dictionary<string, WindowAlertState> Windows { get; set; } = new();
}

public sealed record AlertSettings(bool UsageAlerts, bool ResetAlerts, IReadOnlyList<int> Thresholds)
{
    public static AlertSettings Default => new(true, true, new[] { 80, 95 });
}

/// <summary>
/// Decides which notifications to raise from fresh provider data. Dedups per provider/account/window, survives restarts
/// through <see cref="NotificationState"/>, and only announces a reset once new data confirms it.
/// </summary>
public static class NotificationPolicy
{
    public static string Key(ProviderId p, string? accountKey, string windowId) => $"{p}|{accountKey ?? "-"}|{windowId}";

    /// <param name="snapshot">Must be a fresh successful observation (not a cache restore).</param>
    public static List<AlertEvent> Evaluate(NotificationState state, ProviderSnapshot snapshot, AlertSettings settings, DateTimeOffset nowUtc)
    {
        var events = new List<AlertEvent>();
        if (snapshot.Status != SourceStatus.Ok || snapshot.IsLastKnown) return events;
        var thresholds = settings.Thresholds.Where(t => t > 0 && t <= 100).OrderBy(t => t).ToArray();

        foreach (var w in snapshot.Windows)
        {
            if (w.UsedPercent is not double used) continue;
            var observed = w.ObservedAtUtc ?? snapshot.ObservedAtUtc ?? nowUtc;
            if (nowUtc - observed > Freshness.For(w.ObservationSource ?? snapshot.Source)) continue;
            var key = Key(snapshot.Provider, snapshot.Account?.Key, w.Id);
            if (state.Windows.TryGetValue(key, out var previous) && observed <= (previous.LastObservedAtUtc ?? previous.UpdatedAtUtc)) continue;
            var crossed = thresholds.Where(t => used >= t).DefaultIfEmpty(0).Max();

            if (!state.Windows.TryGetValue(key, out var st))
            {
                // First time we see this window: at most one notice for the current level, never a backlog.
                st = new WindowAlertState { HighestFired = crossed };
                state.Windows[key] = st;
                if (crossed > 0 && settings.UsageAlerts)
                    events.Add(new AlertEvent(AlertKind.Threshold, snapshot.Provider, w.Id, w.DisplayName, used, crossed, Initial: true));
            }
            else
            {
                var resetKind = ClassifyReset(st, used, w.ResetsAtUtc, observed);
                if (resetKind != ResetConfirmation.None)
                {
                    if (resetKind == ResetConfirmation.CycleBoundary)
                        st.MidCycleResetResetsAt = null;
                    else
                        st.MidCycleResetResetsAt = w.ResetsAtUtc ?? st.LastResetsAt;
                    if (st.HighestFired > 0 && settings.ResetAlerts)
                        events.Add(new AlertEvent(AlertKind.Reset, snapshot.Provider, w.Id, w.DisplayName, used, 0, false));
                    st.HighestFired = 0;
                }
                if (crossed > st.HighestFired)
                {
                    if (settings.UsageAlerts)
                        events.Add(new AlertEvent(AlertKind.Threshold, snapshot.Provider, w.Id, w.DisplayName, used, crossed, false));
                    st.HighestFired = crossed;
                }
            }
            st.LastUsed = used;
            st.LastResetsAt = w.ResetsAtUtc ?? st.LastResetsAt;
            st.LastObservedAtUtc = observed;
            st.UpdatedAtUtc = nowUtc;
        }

        // Forget windows not seen for a long time so the state file cannot grow without bound.
        foreach (var k in state.Windows.Where(kv => nowUtc - kv.Value.UpdatedAtUtc > TimeSpan.FromDays(30)).Select(kv => kv.Key).ToList())
            state.Windows.Remove(k);
        return events;
    }

    enum ResetConfirmation { None, CycleBoundary, MidCycleDrop }

    static bool SameResetCycle(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= TimeSpan.FromMinutes(5);

    /// <summary>
    /// A later reset boundary identifies a new cycle even if usage is already higher.
    /// Otherwise lower usage must confirm the elapsed boundary or a large drop (at most once per cycle to avoid ping-pong alerts).
    /// </summary>
    public static bool IsResetConfirmed(WindowAlertState st, double used, DateTimeOffset? newReset, DateTimeOffset nowUtc) =>
        ClassifyReset(st, used, newReset, nowUtc) != ResetConfirmation.None;

    static ResetConfirmation ClassifyReset(WindowAlertState st, double used, DateTimeOffset? newReset, DateTimeOffset nowUtc)
    {
        if (st.LastResetsAt is DateTimeOffset previousReset && newReset is DateTimeOffset nextReset && nextReset > previousReset + TimeSpan.FromMinutes(30))
            return ResetConfirmation.CycleBoundary;
        if (st.LastUsed is not double last || used >= last - 0.5) return ResetConfirmation.None;
        if (st.LastResetsAt is DateTimeOffset oldReset)
        {
            if (nowUtc >= oldReset - TimeSpan.FromMinutes(1)) return ResetConfirmation.CycleBoundary;
            if (newReset is DateTimeOffset nr && nr > oldReset + TimeSpan.FromMinutes(30)) return ResetConfirmation.CycleBoundary;
        }
        if (last - used < 20) return ResetConfirmation.None;
        var cycleReset = newReset ?? st.LastResetsAt;
        if (cycleReset is DateTimeOffset cr && st.MidCycleResetResetsAt is DateTimeOffset prevMid && SameResetCycle(cr, prevMid))
            return ResetConfirmation.None;
        return ResetConfirmation.MidCycleDrop;
    }
}
