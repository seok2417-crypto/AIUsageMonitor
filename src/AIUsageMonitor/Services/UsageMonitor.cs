using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;

namespace AIUsageMonitor.Services;

/// <summary>
/// 제공자별 독립 갱신 관리. 화면과 트레이는 이 객체의 같은 스냅샷만 본다.
/// - 벽시계 기준 예약: 절전 복귀 후 밀린 타이머를 한꺼번에 실행하지 않고 한 번만 갱신한다.
/// - 단일 진행: 수동·자동·이벤트 요청을 합치고 최소 간격을 둔다.
/// - 순번 확인: 늦게 도착한 이전 응답이 최신 값을 덮어쓰지 않는다.
/// </summary>
public sealed class UsageMonitor : IAsyncDisposable
{
    sealed class Runtime
    {
        public required IUsageCollector Collector;
        public required ProviderStateMachine State;
        public Task? InFlight;
        public CancellationTokenSource? RequestCts;
        public DateTimeOffset NextDueUtc = DateTimeOffset.MinValue;
        public DateTimeOffset LastStartUtc = DateTimeOffset.MinValue;
        public CancellationTokenSource? Debounce;
        public bool PendingLocalRefresh;
        /// <summary>진행 중 요청이 끝난 뒤 원격 재확인(로그인 연장 완료)을 한 번 더 해야 함.</summary>
        public bool PendingRemoteRecheck;
        /// <summary>CLI 업데이트 중 일시 중지 참조 수. 0보다 크면 새 수집을 시작하지 않는다.</summary>
        public int SuspendCount;
    }

    public static readonly TimeSpan ForegroundInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan BackgroundInterval = TimeSpan.FromSeconds(180);
    public static readonly TimeSpan ManualMinGap = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan ClaudeDirectMinGap = TimeSpan.FromMinutes(2);
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

    readonly Dictionary<ProviderId, Runtime> _rt = new();
    readonly object _lock = new();
    readonly object _persistLock = new();
    readonly CancellationTokenSource _cts = new();
    readonly Func<AppSettings> _settings;
    readonly NotificationState _notifyState;
    readonly QuotaForecast _quotaForecast;
    readonly bool _persist;
    Timer? _timer;

    public bool Foreground { get; private set; }

    /// <summary>창이 보이면 1분, 트레이 대기 중이면 3분 간격. 앞으로 나올 때 오래된 예약은 앞당긴다.</summary>
    public void SetForeground(bool fg)
    {
        lock (_lock)
        {
            if (fg && !Foreground)
                foreach (var rt in _rt.Values)
                {
                    var due = rt.LastStartUtc + IntervalForUnlocked(rt, true);
                    if (due < rt.NextDueUtc && rt.State.Current.NextRetryUtc is null) rt.NextDueUtc = due;
                }
            var wentBackground = Foreground && !fg;
            Foreground = fg;
            if (_rt.TryGetValue(ProviderId.Codex, out var c) && c.Collector is CodexCollector cc)
            {
                cc.KeepAlive = fg;
                // 대기 상태로 30초 이상 머물면 보조 프로세스를 닫는다(팝업을 잠깐 여닫을 때 재시작 반복 방지).
                if (wentBackground)
                    _ = Task.Delay(TimeSpan.FromSeconds(30), _cts.Token).ContinueWith(t => { if (!t.IsCanceled && !Foreground) return cc.ReleaseIfIdleAsync(); return Task.CompletedTask; }, TaskScheduler.Default).Unwrap();
            }
        }
    }
    public event Action<ProviderId>? Changed;
    public event Action<IReadOnlyList<AlertEvent>>? Alerts;

    public UsageMonitor(IEnumerable<IUsageCollector> collectors, Func<AppSettings> settings, bool persist)
    {
        _settings = settings;
        _persist = persist;
        _notifyState = persist ? JsonStore.Load(AppPaths.NotificationState, () => new NotificationState(), Log.Warn) : new NotificationState();
        var cache = persist ? JsonStore.Load(AppPaths.Cache, () => new SnapshotCache(), Log.Warn) : new SnapshotCache();
        _quotaForecast = new QuotaForecast(cache.QuotaObservations);
        foreach (var c in collectors)
        {
            var sm = new ProviderStateMachine(ProviderSnapshot.Empty(c.Provider, SourceStatus.Loading));
            var cached = cache.Snapshots.FirstOrDefault(s => s.Provider == c.Provider);
            if (cached != null) sm.Restore(cached);
            var rt = new Runtime { Collector = c, State = sm };
            if (c.Provider == ProviderId.Claude && sm.Current.RetryError == CollectErrorKind.RateLimited)
            {
                rt.LastStartUtc = sm.Current.LastAttemptUtc ?? DateTimeOffset.MinValue;
                rt.NextDueUtc = Max(sm.Current.NextRetryUtc ?? DateTimeOffset.MinValue, ClaudeDirectAllowedAt(rt));
            }
            _rt[c.Provider] = rt;
            c.DataMayHaveChanged += (_, _) => OnSourceSignal(rt);
            if (c is ClaudeCollector claude)
            {
                claude.RestoreDivergedCycles(cache.ClaudeDivergedCycles, DateTimeOffset.UtcNow);
                claude.RemoteRecheckRequested += (_, _) => OnRemoteRecheck(rt);
            }
        }
    }

    public void Start()
    {
        _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    public IEnumerable<ProviderId> Providers => _rt.Keys;

    public ProviderSnapshot Get(ProviderId p)
    {
        lock (_lock) return _rt[p].State.Current;
    }

    public bool Has(ProviderId p) => _rt.ContainsKey(p);

    internal (ProviderSnapshot Snapshot, DateTimeOffset? RateLimitRetry, Dictionary<string, QuotaOutlook>? Forecasts)
        GetDisplayState(ProviderId provider, DateTimeOffset now, bool includeForecasts)
    {
        lock (_lock)
        {
            var rt = _rt[provider];
            var snapshot = rt.State.Current;
            DateTimeOffset? retry = null;
            if (snapshot.RetryError == CollectErrorKind.RateLimited && snapshot.NextRetryUtc is DateTimeOffset requested)
                retry = snapshot.IsRefreshing && rt.LastStartUtc >= requested ? requested : Max(requested, rt.NextDueUtc);
            return (snapshot, retry, includeForecasts ? _quotaForecast.Estimate(snapshot, now) : null);
        }
    }

    public int? CodexHelperPid => _rt.TryGetValue(ProviderId.Codex, out var r) && r.Collector is CodexCollector cc ? cc.HelperProcessId : null;

    TimeSpan IntervalFor(Runtime rt) => IntervalForUnlocked(rt, Foreground);

    TimeSpan IntervalForUnlocked(Runtime rt, bool fg) => PollInterval(rt.Collector.Provider, fg, _settings().ClaudeDirectQuery);

    /// <summary>
    /// 정기 확인 주기. Antigravity도 Codex와 같은 주기(창 1분·트레이 3분)를 쓴다.
    /// 예전에는 Antigravity만 창 표시 여부와 관계없이 5분 고정이라, 창을 열어도 최대 5분 동안 갱신되지 않았다.
    /// agy 조회 한 번은 약 5초 걸리는 단발 프로세스이고, 수집기·모니터 모두 동시 실행을 한 개로 제한한다.
    /// </summary>
    internal static TimeSpan PollInterval(ProviderId provider, bool foreground, bool claudeDirect)
    {
        if (provider == ProviderId.Claude && claudeDirect)
            return foreground ? ClaudeDirectMinGap : TimeSpan.FromMinutes(5);
        return foreground ? ForegroundInterval : BackgroundInterval;
    }

    /// <summary>
    /// 로컬 활동 신호(Antigravity 대화 기록 변경)로 앞당기는 원격 조회의 최소 간격. 대화 중에는 기록이 몇 초마다 바뀌므로
    /// 신호마다 agy를 띄우지 않고 이 간격으로 묶는다.
    /// </summary>
    internal static readonly TimeSpan AntigravityActivityMinGap = TimeSpan.FromSeconds(30);

    bool Enabled(ProviderId p) => _settings().IsProviderShown(p);

    DateTimeOffset ClaudeDirectAllowedAt(Runtime rt) => rt.Collector.Provider == ProviderId.Claude && _settings().ClaudeDirectQuery
        ? rt.LastStartUtc + ClaudeDirectMinGap : DateTimeOffset.MinValue;

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    void Tick()
    {
        if (_cts.IsCancellationRequested) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var rt in _rt.Values)
        {
            if (!Enabled(rt.Collector.Provider)) continue;
            bool suspended;
            lock (_lock) suspended = rt.SuspendCount > 0;
            if (suspended) continue;
            if (rt.Collector is ClaudeCollector claude && claude.CheckForNewLogin())
            {
                StartRefresh(rt, now, remoteRecheck: true);
                continue;
            }
            bool due;
            lock (_lock) due = rt.SuspendCount == 0 && rt.InFlight == null && now >= rt.NextDueUtc;
            if (due) StartRefresh(rt, now);
        }
        // 카운트다운·오래됨 표시 갱신은 UI 타이머가 담당한다.
    }

    /// <summary>수동 새로고침. 진행 중이면 합치고, 최소 간격 안이면 무시한다. 시작된 경우 true.</summary>
    public bool RefreshAll(bool manual = true)
    {
        var now = DateTimeOffset.UtcNow;
        var started = false;
        foreach (var rt in _rt.Values)
        {
            if (!Enabled(rt.Collector.Provider)) continue;
            bool suspended;
            lock (_lock) suspended = rt.SuspendCount > 0;
            if (suspended) continue;
            if (rt.Collector is ClaudeCollector claude && claude.CheckForNewLogin())
            {
                started |= StartRefresh(rt, now, remoteRecheck: true);
                continue;
            }
            lock (_lock)
            {
                if (rt.SuspendCount > 0 || rt.InFlight != null) continue;
                if (manual && now - rt.LastStartUtc < ManualMinGap) continue;
            }
            started |= StartRefresh(rt, now, bypassBackoff: manual);
        }
        return started;
    }

    /// <summary>절전 복귀·시각 변경: 밀린 예약을 버리고 제공자당 한 번만 갱신한다.</summary>
    public void OnResume()
    {
        lock (_lock)
            foreach (var rt in _rt.Values)
            {
                var due = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
                rt.NextDueUtc = Max(Max(due, rt.State.Current.NextRetryUtc ?? due), ClaudeDirectAllowedAt(rt));
            }
    }

    void OnSourceSignal(Runtime rt)
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            rt.Debounce?.Cancel();
            rt.Debounce = cts = new CancellationTokenSource();
        }
        _ = Task.Delay(TimeSpan.FromSeconds(1.5), cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _cts.IsCancellationRequested) return;
            if (!Enabled(rt.Collector.Provider)) return;
            if (rt.Collector is ClaudeCollector)
            {
                StartRefresh(rt, DateTimeOffset.UtcNow, localOnly: true);
                return;
            }
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow;
                if (rt.Collector.Provider == ProviderId.Antigravity)
                {
                    // 진행 중이거나 최근에 조회했으면 다음 예약만 최소 간격 시점으로 앞당긴다(백오프·재시도 시각보다 앞당기지는 않는다).
                    var allowed = Max(rt.LastStartUtc + AntigravityActivityMinGap, now);
                    if (rt.State.Current.NextRetryUtc is DateTimeOffset retry) allowed = Max(allowed, retry);
                    if (rt.InFlight != null || allowed > now)
                    {
                        if (allowed < rt.NextDueUtc) rt.NextDueUtc = allowed;
                        return;
                    }
                }
                else
                {
                    if (rt.InFlight != null) { rt.NextDueUtc = now; return; }
                    if (now - rt.LastStartUtc < TimeSpan.FromSeconds(3)) { rt.NextDueUtc = now + TimeSpan.FromSeconds(3); return; }
                }
            }
            StartRefresh(rt, DateTimeOffset.UtcNow);
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 로그인 연장 완료 후 원격 재확인. 상태줄 변경과 달리 원격 조회를 하지만, 진행 중이면 끝난 뒤로 합치고
    /// 수집기의 원격 재시도 시각(429 Retry-After 포함)은 넘지 않는다. 막히면 정규 예약이 그 시각에 확인한다.
    /// </summary>
    void OnRemoteRecheck(Runtime rt)
    {
        if (_cts.IsCancellationRequested || !Enabled(rt.Collector.Provider)) return;
        StartRefresh(rt, DateTimeOffset.UtcNow, remoteRecheck: true);
    }

    bool StartRefresh(Runtime rt, DateTimeOffset now, bool localOnly = false, bool remoteRecheck = false, bool bypassBackoff = false)
    {
        long seq;
        CancellationTokenSource reqCts;
        lock (_lock)
        {
            if (_cts.IsCancellationRequested) return false;
            if (rt.SuspendCount > 0)
            {
                rt.PendingLocalRefresh |= localOnly;
                rt.PendingRemoteRecheck |= remoteRecheck;
                return false;
            }
            if (rt.InFlight != null) { rt.PendingLocalRefresh |= localOnly; rt.PendingRemoteRecheck |= remoteRecheck; return false; }
            if (!localOnly)
            {
                // 연장 완료 재확인은 인증 오류 백오프가 풀린 수집기 기준 시각을 쓴다(화면 상태의 시각은 이전 백오프일 수 있음).
                var retryAt = remoteRecheck && rt.Collector is ClaudeCollector claude ? claude.RemoteRetryUtc : rt.State.Current.NextRetryUtc;
                // A local statusline event can update the display during a cooldown without allowing another remote request.
                if (rt.State.Current.RetryError == CollectErrorKind.RateLimited && rt.State.Current.NextRetryUtc is DateTimeOffset limit)
                    retryAt = Max(retryAt ?? limit, limit);
                // 수동 새로고침은 429(RateLimited)와 Claude 미갱신 인증 오류를 제외한 일반/Codex 인증 백오프를 즉시 풀어 재시도한다.
                var canBypass = bypassBackoff
                    && rt.State.Current.RetryError != CollectErrorKind.RateLimited
                    && !(rt.Collector.Provider == ProviderId.Claude && rt.State.Current.RetryError == CollectErrorKind.AuthRequired);
                if (!canBypass && retryAt is DateTimeOffset retry && now < retry) return false;
                if (!remoteRecheck && now < ClaudeDirectAllowedAt(rt)) return false;
                rt.LastStartUtc = now;
                rt.NextDueUtc = now + IntervalFor(rt); // 실패 시 아래에서 백오프로 덮어쓴다.
            }
            seq = rt.State.BeginRequest();
            reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            rt.RequestCts = reqCts;
            rt.InFlight = Task.Run(() => RunAsync(rt, seq, localOnly, reqCts));
        }
        Changed?.Invoke(rt.Collector.Provider);
        return true;
    }

    async Task RunAsync(Runtime rt, long seq, bool localOnly, CancellationTokenSource reqCts)
    {
        CollectResult result;
        var cancelledBySuspend = false;
        try
        {
            using (reqCts)
            {
                reqCts.CancelAfter(RequestTimeout);
                result = await (localOnly && rt.Collector is ClaudeCollector claude
                    ? claude.CollectLocalAsync(reqCts.Token) : rt.Collector.CollectAsync(reqCts.Token)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        {
            lock (_lock) cancelledBySuspend = rt.SuspendCount > 0;
            if (cancelledBySuspend)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(rt.RequestCts, reqCts)) rt.RequestCts = null;
                    rt.InFlight = null;
                    rt.PendingLocalRefresh |= localOnly;
                }
                return;
            }
            result = CollectResult.Fail(CollectErrorKind.Timeout, "응답이 늦어 이번 확인을 건너뛰었습니다.");
        }
        catch (Exception ex)
        {
            Log.Error($"{rt.Collector.Provider} 수집 중 예외", ex);
            result = CollectResult.Fail(CollectErrorKind.Other, "한도를 확인하지 못했습니다.");
        }

        List<AlertEvent>? alerts = null;
        ProviderSnapshot snap;
        bool pendingLocal, pendingRemote;
        bool suspended;
        lock (_lock)
        {
            if (ReferenceEquals(rt.RequestCts, reqCts)) rt.RequestCts = null;
            rt.InFlight = null;
            suspended = rt.SuspendCount > 0;
            pendingLocal = !suspended && rt.PendingLocalRefresh;
            if (!suspended) rt.PendingLocalRefresh = false;
            pendingRemote = !suspended && rt.PendingRemoteRecheck;
            if (!suspended) rt.PendingRemoteRecheck = false;
            var previous = rt.State.Current;
            var now = DateTimeOffset.UtcNow;
            if (localOnly && previous.RetryError == CollectErrorKind.RateLimited && previous.NextRetryUtc > now)
                result = result with { NextRetryUtc = previous.NextRetryUtc, RetryError = CollectErrorKind.RateLimited };
            var applied = rt.State.Apply(seq, result, now);
            snap = rt.State.Current;
            if (snap.NextRetryUtc is DateTimeOffset retry && retry > rt.NextDueUtc)
                rt.NextDueUtc = retry;
            if (applied && result.Success)
            {
                var s = _settings();
                _quotaForecast.Observe(snap, now);
                alerts = NotificationPolicy.Evaluate(_notifyState, snap, new AlertSettings(s.UsageAlerts, s.ResetAlerts, new[] { 80, 95 }), now);
            }
        }
        if (!result.Success) Log.Info($"{rt.Collector.Provider}: {result.Error}");
        if (_persist) Persist();
        Changed?.Invoke(rt.Collector.Provider);
        if (alerts is { Count: > 0 }) Alerts?.Invoke(alerts);
        if (suspended) return;
        // 원격 재확인은 상태줄 기록도 함께 읽으므로, 시작되면 대기 중인 로컬 재확인을 대신한다.
        if (pendingRemote && StartRefresh(rt, DateTimeOffset.UtcNow, remoteRecheck: true)) return;
        if (pendingLocal) OnSourceSignal(rt);
    }

    void Persist() => Persist((cache, state) =>
    {
        JsonStore.Save(AppPaths.Cache, cache);
        JsonStore.Save(AppPaths.NotificationState, state);
    });

    internal void Persist(Action<SnapshotCache, NotificationState> save)
    {
        try
        {
            lock (_persistLock)
            {
                SnapshotCache cache;
                NotificationState ns;
                lock (_lock)
                {
                    var nowUtc = DateTimeOffset.UtcNow;
                    var diverged = _rt.TryGetValue(ProviderId.Claude, out var claudeRt) && claudeRt.Collector is ClaudeCollector cc
                        ? cc.CopyDivergedCycles(nowUtc) : new List<ClaudeDivergedCycle>();
                    cache = new SnapshotCache
                    {
                        Snapshots = _rt.Values.Select(r => r.State.Current)
                            .Where(s => s.HasData || s.Provider == ProviderId.Claude && s.RetryError == CollectErrorKind.RateLimited)
                            .Select(s => s with { IsRefreshing = false }).ToList(),
                        QuotaObservations = _quotaForecast.Copy(),
                        ClaudeDivergedCycles = diverged,
                    };
                    ns = new NotificationState { Windows = new(_notifyState.Windows.ToDictionary(k => k.Key, v => new WindowAlertState { LastUsed = v.Value.LastUsed, LastResetsAt = v.Value.LastResetsAt, LastObservedAtUtc = v.Value.LastObservedAtUtc, HighestFired = v.Value.HighestFired, MidCycleResetResetsAt = v.Value.MidCycleResetResetsAt, UpdatedAtUtc = v.Value.UpdatedAtUtc })) };
                }
                save(cache, ns);
            }
        }
        catch (Exception ex) { Log.Warn($"캐시 저장 실패: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// CLI 업데이트 중 파일 잠금·프로세스 충돌을 막기 위해 해당 제공자의 수집을 일시 중지하고
    /// 진행 중인 수집·보조 프로세스(Codex app-server, Claude 토큰 연장)가 정리될 때까지 기다린다.
    /// 반환된 핸들을 해제하면 보류된 신호와 함께 수집을 재개한다.
    /// </summary>
    public async Task<IAsyncDisposable> SuspendProviderAsync(ProviderId provider, CancellationToken ct = default)
    {
        Runtime? rt;
        Task? inFlight;
        CancellationTokenSource? reqCts;
        lock (_lock)
        {
            if (!_rt.TryGetValue(provider, out rt)) return NoopAsyncDisposable.Instance;
            rt.SuspendCount++;
            inFlight = rt.InFlight;
            reqCts = rt.RequestCts;
        }
        IAsyncDisposable? keeperSuspension = null;
        try
        {
            if (inFlight != null)
            {
                try { await inFlight.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    try { reqCts?.Cancel(); } catch { }
                    try { await inFlight.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
            }
            if (rt.Collector is CodexCollector cc)
                await cc.ForceReleaseAsync(ct).ConfigureAwait(false);
            else if (rt.Collector is ClaudeCollector claude && claude.SuspendTokenKeeperAsync(ct) is { } suspendKeeper)
                keeperSuspension = await suspendKeeper.ConfigureAwait(false);
            return new ProviderSuspension(this, rt, keeperSuspension);
        }
        catch
        {
            if (keeperSuspension != null) { try { await keeperSuspension.DisposeAsync().ConfigureAwait(false); } catch { } }
            ResumeProvider(rt);
            throw;
        }
    }

    void ResumeProvider(Runtime rt)
    {
        bool pendingRemote = false, pendingLocal = false;
        var resumed = false;
        lock (_lock)
        {
            if (rt.SuspendCount > 0) rt.SuspendCount--;
            if (rt.SuspendCount == 0)
            {
                resumed = true;
                pendingRemote = rt.PendingRemoteRecheck;
                rt.PendingRemoteRecheck = false;
                pendingLocal = rt.PendingLocalRefresh;
                rt.PendingLocalRefresh = false;
                if (rt.State.Current.NextRetryUtc is null)
                    rt.NextDueUtc = DateTimeOffset.UtcNow;
            }
        }
        if (!resumed || _cts.IsCancellationRequested || !Enabled(rt.Collector.Provider)) return;
        if (rt.Collector is ClaudeCollector claude && claude.CheckForNewLogin())
        {
            StartRefresh(rt, DateTimeOffset.UtcNow, remoteRecheck: true);
            return;
        }
        if (pendingRemote && StartRefresh(rt, DateTimeOffset.UtcNow, remoteRecheck: true)) return;
        if (pendingLocal) OnSourceSignal(rt);
    }

    sealed class ProviderSuspension(UsageMonitor owner, Runtime rt, IAsyncDisposable? extra) : IAsyncDisposable
    {
        int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (extra != null) { try { await extra.DisposeAsync().ConfigureAwait(false); } catch { } }
                owner.ResumeProvider(rt);
            }
        }
    }

    sealed class NoopAsyncDisposable : IAsyncDisposable
    {
        public static readonly NoopAsyncDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _timer?.Dispose();
        Task[] pending;
        lock (_lock) pending = _rt.Values.Select(r => r.InFlight).Where(t => t != null).Cast<Task>().ToArray();
        try { await Task.WhenAny(Task.WhenAll(pending), Task.Delay(2000)).ConfigureAwait(false); } catch { }
        foreach (var rt in _rt.Values)
        {
            try { await rt.Collector.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
