using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;

namespace AIUsageMonitor.Services;

/// <summary>
/// Claude 구독 한도 수집.
/// 기본: 공식 Claude Code 상태줄(<c>rate_limits</c>)을 브리지가 기록한 파일을 읽는다(Claude Code 사용 중에만 갱신).
/// 선택: 사용자가 켠 경우에만 Claude Code CLI 로그인으로 사용량 엔드포인트를 읽기 전용 조회한다(토큰 갱신·저장 안 함).
/// </summary>
/// <summary>Claude 로그인 문제 알림을 한 번만 보낸다. 연장 중에는 기다리고, 정상으로 돌아오면 다시 알릴 수 있게 초기화한다.</summary>
internal sealed class ClaudeAuthAlertGate
{
    bool _notified;

    public bool ShouldNotify(ClaudeCollector.AuthState state, string? problem)
    {
        if (state == ClaudeCollector.AuthState.Healthy) { _notified = false; return false; }
        if (state != ClaudeCollector.AuthState.Failed || problem == null || _notified) return false;
        _notified = true;
        return true;
    }
}

public sealed class ClaudeCollector : IUsageCollector
{
    internal enum AuthState { Unknown, Refreshing, Healthy, Failed }
    readonly Func<AppSettings> _settings;
    readonly FileSystemWatcher? _watcher;
    readonly HttpClient _http;
    (DateTime stamp, AccountInfo? acc) _accountCache;
    readonly ITokenRefresher? _keeper;
    readonly Func<DateTimeOffset> _now = () => DateTimeOffset.UtcNow;
    readonly Func<AccountInfo?, CancellationToken, Task<CollectResult>>? _directQuery;
    readonly Func<AccountInfo?, CollectResult>? _bridgeQuery;
    readonly Func<AccountInfo?>? _accountQuery;
    readonly Func<ClaudeLogin> _readLogin = ClaudeLogin.Read;
    /// <summary>원격 백오프·인증 상태를 직접 조회 결과와 연장 완료(다른 스레드)가 함께 바꾸므로 묶어서 갱신한다.</summary>
    readonly object _remoteLock = new();
    static readonly TimeSpan CycleTolerance = TimeSpan.FromMinutes(5);
    static readonly TimeSpan ShortWindowDivergenceRecency = TimeSpan.FromMinutes(2);
    static readonly TimeSpan WeeklyWindowDivergenceRecency = TimeSpan.FromMinutes(30);
    const double DivergenceJumpThreshold = 20;
    const double ConvergenceTolerance = 5;
    /// <summary>
    /// 같은 리셋 주기 안에서 공식 상태줄이 비공식 직접 조회보다 크게 낮게(예: 사용량 리셋권 적용) 보고된 구간을 기억한다.
    /// 해당 주기가 끝나거나 직접 조회 값이 수렴할 때까지 비공식 직접 조회가 공식 상태줄 값을 높은 구값으로 덮어쓰지 않는다.
    /// </summary>
    readonly Dictionary<(string accountKey, string windowId), DateTimeOffset> _divergedDirectCycles = new();
    /// <summary>
    /// 같은 리셋 주기 안에서 오래 켜둔 구 Claude Code 세션이 상태줄 브리지에 리셋 전 높은 값을 덮어쓰는 구간을 기억한다.
    /// 해당 주기가 끝나거나 직접 조회 값이 거부한 높은 값에 실제로 도달할 때까지, 거부한 값과 비슷한 상태줄 값을 쓰지 않는다.
    /// 구세션과 새 세션이 번갈아 기록할 수 있으므로 정상 상태줄 값이 한 번 들어왔다고 지우지 않는다.
    /// </summary>
    readonly Dictionary<(string accountKey, string windowId), StatuslineDivergence> _divergedStatuslineCycles = new();
    /// <param name="RejectedHigh">거부한 리셋 전 높은 값.</param>
    /// <param name="Accepted">그 뒤 받아들인 상태줄 값. 직접 조회가 막혀도 점진적 증가를 따라가는 기준이다.</param>
    readonly record struct StatuslineDivergence(DateTimeOffset ResetsAt, double RejectedHigh, double? Accepted);
    /// <summary>불일치가 확인된 주기에서 직접 조회 값을 "최근"으로 보는 한도. 이보다 오래되면 급증만으로는 거부하지 않는다.</summary>
    static readonly TimeSpan DirectBaselineFreshness = TimeSpan.FromMinutes(15);
    DateTimeOffset? _nextDirectRetryUtc;
    CollectResult? _lastDirectFailure;
    CollectResult? _lastDirectSuccess;
    /// <summary>재시작 전에 저장한 마지막 직접 조회 값. 같은 계정이 확인되면 <see cref="_lastDirectSuccess"/>로 옮긴다.</summary>
    CollectResult? _restoredDirect;
    int _directFailures;
    string? _failedCredential;
    /// <summary>쓸 수 있는 토큰으로 끝난 연장 횟수. 연장 전 토큰으로 받은 인증 오류를 가려내는 데 쓴다.</summary>
    int _authRenewals;

    internal ClaudeCollector(Func<AppSettings> settings, Func<AccountInfo?, CancellationToken, Task<CollectResult>> directQuery,
        Func<AccountInfo?, CollectResult> bridgeQuery, Func<DateTimeOffset> now, Func<AccountInfo?>? accountQuery = null,
        ITokenRefresher? keeper = null, Func<ClaudeLogin>? readLogin = null)
    {
        _settings = settings;
        _directQuery = directQuery;
        _bridgeQuery = bridgeQuery;
        _accountQuery = accountQuery;
        _now = now;
        _keeper = keeper;
        _readLogin = readLogin ?? (() => new ClaudeLogin());
        if (_keeper != null) _keeper.AttemptFinished += (_, o) => OnRenewalFinished(o);
        _http = new HttpClient();
    }

    public ClaudeCollector(Func<AppSettings> settings, ClaudeTokenKeeper? keeper = null)
    {
        _settings = settings;
        _keeper = keeper;
        // 연장 완료는 상태줄 변경(로컬 재확인)과 다른 경로로 알린다: 인증 상태를 정리하고 원격 재확인을 요청한다.
        if (_keeper != null) _keeper.AttemptFinished += (_, o) => OnRenewalFinished(o);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AIUsageMonitor/1.0");
        try
        {
            _watcher = new FileSystemWatcher(AppPaths.DataDir, Path.GetFileName(AppPaths.ClaudeBridge))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => NotifyBridgeChanged();
            _watcher.Created += (_, _) => NotifyBridgeChanged();
            _watcher.Renamed += (_, _) => NotifyBridgeChanged();
        }
        catch (Exception ex) { Log.Warn($"브리지 파일 감시 실패: {ex.GetType().Name}"); }
    }

    public ProviderId Provider => ProviderId.Claude;
    public bool SupportsPolling => true;
    public event EventHandler? DataMayHaveChanged;
    /// <summary>로그인 연장이 쓸 수 있는 토큰으로 끝나 원격 조회로 인증을 다시 확인해야 할 때.</summary>
    public event EventHandler? RemoteRecheckRequested;
    /// <summary>로그인 연장 실패 등으로 직접 조회 인증 상태가 바뀌어 화면과 알림을 바로 갱신해야 할 때.</summary>
    public event EventHandler? AuthStateChanged;

    /// <summary>상태줄 기록 파일이 바뀜(감시자는 로컬 재확인만 한다).</summary>
    internal void NotifyBridgeChanged() => DataMayHaveChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>원격 조회를 다시 해도 되는 시각(Retry-After·백오프). 연장 완료 재확인도 이 시각을 지킨다.</summary>
    internal DateTimeOffset? RemoteRetryUtc { get { lock (_remoteLock) return _nextDirectRetryUtc; } }

    internal void RestoreDivergedCycles(IEnumerable<ClaudeDivergedCycle>? cycles, DateTimeOffset nowUtc)
    {
        if (cycles == null) return;
        lock (_remoteLock)
        {
            var baseline = new List<UsageWindow>();
            string? baselineKey = null;
            foreach (var c in cycles)
            {
                if (c == null || string.IsNullOrEmpty(c.AccountKey) || string.IsNullOrEmpty(c.WindowId)) continue;
                if (c.ResetsAtUtc <= nowUtc) continue;
                var key = (c.AccountKey, c.WindowId);
                switch (c.Kind)
                {
                    case ClaudeCycleKind.Direct:
                        _divergedDirectCycles[key] = c.ResetsAtUtc;
                        break;
                    case ClaudeCycleKind.Statusline when c.RejectedHighPercent is double high:
                        _divergedStatuslineCycles[key] = new(c.ResetsAtUtc, high, c.AcceptedPercent);
                        break;
                    case ClaudeCycleKind.Baseline when c.ObservedAtUtc is DateTimeOffset at && at <= nowUtc && (baselineKey ??= c.AccountKey) == c.AccountKey:
                        baseline.Add(new UsageWindow
                        {
                            Id = c.WindowId, DisplayName = ClaudeParsers.DisplayName(c.WindowId), DurationMinutes = ClaudeParsers.Duration(c.WindowId),
                            UsedPercent = c.UsedPercent, ResetsAtUtc = c.ResetsAtUtc, ObservedAtUtc = at, ObservationSource = c.Source,
                        });
                        break;
                }
            }
            if (baseline.Count > 0)
                _restoredDirect = CollectResult.Ok(SourceKind.ClaudeOAuthUsage, new AccountInfo { Key = baselineKey }, baseline, baseline.Max(w => w.ObservedAtUtc)!.Value);
        }
    }

    internal List<ClaudeDivergedCycle> CopyDivergedCycles(DateTimeOffset nowUtc)
    {
        lock (_remoteLock)
        {
            var cycles = _divergedDirectCycles
                .Where(kv => kv.Value > nowUtc)
                .Select(kv => new ClaudeDivergedCycle(kv.Key.accountKey, kv.Key.windowId, kv.Value))
                .Concat(_divergedStatuslineCycles
                    .Where(kv => kv.Value.ResetsAt > nowUtc)
                    .Select(kv => new ClaudeDivergedCycle(kv.Key.accountKey, kv.Key.windowId, kv.Value.ResetsAt)
                    {
                        Kind = ClaudeCycleKind.Statusline, RejectedHighPercent = kv.Value.RejectedHigh, AcceptedPercent = kv.Value.Accepted,
                    }))
                .ToList();
            if ((_lastDirectSuccess ?? _restoredDirect) is { Account.Key: string account } last)
                cycles.AddRange(last.Windows
                    .Where(w => w.ResetsAtUtc > nowUtc && (w.ObservedAtUtc ?? last.ObservedAtUtc) != null)
                    .Select(w => new ClaudeDivergedCycle(account, w.Id, w.ResetsAtUtc!.Value)
                    {
                        Kind = ClaudeCycleKind.Baseline, UsedPercent = w.UsedPercent,
                        ObservedAtUtc = w.ObservedAtUtc ?? last.ObservedAtUtc, Source = w.ObservationSource ?? last.Source,
                    }));
            return cycles;
        }
    }

    // Manual refresh and the scheduler both check this before applying a retry deadline.
    internal bool CheckForNewLogin()
    {
        if (!_settings().ClaudeDirectQuery) return false;
        lock (_remoteLock)
        {
            if (_lastDirectFailure?.Error != CollectErrorKind.AuthRequired || _nextDirectRetryUtc is null) return false;
            var login = _readLogin();
            if (!login.HasUsableAccess(_now()) || CredentialKey(login) == _failedCredential) return false;
            _authRenewals++;
            _nextDirectRetryUtc = null;
            _directFailures = 0;
            return true;
        }
    }

    static string? CredentialKey(ClaudeLogin login) => string.IsNullOrWhiteSpace(login.AccessToken) ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(login.AccessToken)));

    /// <summary>
    /// 연장 결과 반영. 토큰이 갱신됐거나 아직 유효하면 인증 오류로 생긴 백오프만 풀고(429 Retry-After는 유지)
    /// 원격 재확인을 요청한다. 연장에 실패하면 "연장 중"을 바로 "실패"로 바꿔 알림이 다음 조회까지 밀리지 않게 한다.
    /// </summary>
    internal void OnRenewalFinished(ClaudeTokenKeeper.Outcome outcome)
    {
        var usable = outcome.Refreshed || outcome.ExpiresAfter > _now();
        bool recheck;
        var stateChanged = false;
        lock (_remoteLock)
        {
            if (usable)
            {
                _authRenewals++;
                if (_lastDirectFailure?.Error == CollectErrorKind.AuthRequired) { _nextDirectRetryUtc = null; _directFailures = 0; }
            }
            else if (_directAuthState == AuthState.Refreshing)
            {
                _directAuthState = AuthState.Failed;
                stateChanged = true;
            }
            recheck = usable && _directAuthState is AuthState.Refreshing or AuthState.Failed;
        }
        Log.Info($"Claude 로그인 연장 결과 반영: 사용 가능={usable}, 재확인={recheck}");
        if (recheck) RemoteRecheckRequested?.Invoke(this, EventArgs.Empty);
        else if (stateChanged) AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 직접 조회가 켜져 있는데 로그인 문제로 조회하지 못하는 상태의 안내 문구(정상이면 null).
    /// 상태줄 기록으로 화면이 대체되더라도 알림을 보낼 수 있도록 따로 보관한다.
    /// </summary>
    public string? DirectQueryProblem { get; private set; }
    AuthState _directAuthState;
    internal AuthState DirectAuthState { get { lock (_remoteLock) return _directAuthState; } private set => _directAuthState = value; }

    public static bool IsStatuslineLinked()
    {
        try
        {
            if (!File.Exists(AppPaths.ClaudeSettings)) return false;
            var text = File.ReadAllText(AppPaths.ClaudeSettings);
            string? saved = null;
            try { saved = ClaudeLinkService.ReadActive(AppPaths.ClaudeSettings, AppPaths.ClaudeOriginalStatusLine, text)?.Command; }
            catch (Exception ex) when (ex is JsonException or IOException) { }
            return ClaudeStatuslineLink.IsLinked(text, AppPaths.ExePath, saved);
        }
        catch { return false; }
    }

    /// <summary>연동 명령이 현재 실행 파일 경로와 다르거나(파일 이동) 이전 명령 형식이면 재연동이 필요하다.</summary>
    public static bool IsLinkPathCurrent()
    {
        try
        {
            var cmd = ClaudeStatuslineLink.CurrentCommand(File.ReadAllText(AppPaths.ClaudeSettings));
            return ClaudeStatuslineLink.IsOurCommand(cmd, AppPaths.ExePath) && ClaudeStatuslineLink.IsPortableCommand(cmd);
        }
        catch { return false; }
    }

    AccountInfo? ReadAccount()
    {
        try
        {
            var path = AppPaths.ClaudeGlobalConfig;
            if (!File.Exists(path)) return null;
            var stamp = File.GetLastWriteTimeUtc(path);
            if (_accountCache.stamp == stamp) return _accountCache.acc;
            var acc = ClaudeParsers.ParseClaudeAccount(File.ReadAllText(path));
            _accountCache = (stamp, acc);
            return acc;
        }
        catch (Exception ex) { Log.Warn($"Claude 계정 프로필 읽기 실패: {ex.GetType().Name}"); return null; }
    }

    public Task<CollectResult> CollectAsync(CancellationToken ct) => CollectAsync(ct, localOnly: false);

    internal Task<CollectResult> CollectLocalAsync(CancellationToken ct) => CollectAsync(ct, localOnly: true);

    async Task<CollectResult> CollectAsync(CancellationToken ct, bool localOnly)
    {
        var account = _accountQuery != null ? _accountQuery() : _bridgeQuery != null ? null : await Task.Run(ReadAccount, ct);
        CollectResult Bridge() => _bridgeQuery?.Invoke(account) ?? CollectStatusline(account);
        if (_settings().ClaudeDirectQuery)
        {
            if (localOnly || RemoteRetryUtc > _now())
                return Fallback(await Task.Run(Bridge, ct), account);
            int renewals;
            var staleAuthFailure = false;
            lock (_remoteLock) renewals = _authRenewals;
            // 로그인 만료가 가까우면 Claude Code가 스스로 토큰을 연장하도록 숨김 세션을 백그라운드로 시작한다.
            _keeper?.EnsureFreshInBackground();
            var login = _readLogin();
            var direct = await (_directQuery?.Invoke(account, ct) ?? CollectDirectAsync(account, login, ct));
            CollectResult? bridgeForReconcile = null;
            if (direct.Success)
                bridgeForReconcile = await Task.Run(Bridge, ct);
            lock (_remoteLock)
            {
                // 조회 중에 연장이 끝났다면 이 인증 오류는 이전 토큰의 것일 수 있다: 백오프 없이 대기 중인 재확인에 맡긴다.
                var renewedMeanwhile = _authRenewals != renewals;
                UpdateAuthentication(direct, (_keeper?.IsRunning ?? false) || renewedMeanwhile);
                if (direct.Success)
                {
                    _directFailures = 0;
                    _nextDirectRetryUtc = null;
                    _lastDirectFailure = null;
                    var resolved = bridgeForReconcile != null
                        ? ReconcileDirectWithBridgeLocked(direct, bridgeForReconcile, account)
                        : direct;
                    _lastDirectSuccess = resolved;
                    _restoredDirect = null;
                    return resolved;
                }
                staleAuthFailure = renewedMeanwhile && direct.Error == CollectErrorKind.AuthRequired;
                if (!staleAuthFailure) _nextDirectRetryUtc = _now() + Backoff.Next(++_directFailures, direct.RetryAfter);
                _failedCredential = direct.Error == CollectErrorKind.AuthRequired ? CredentialKey(login) : null;
                direct = direct with { NextRetryUtc = _nextDirectRetryUtc, RetryError = direct.Error };
                _lastDirectFailure = direct;
            }
            // 진행 중인 이 요청이 끝난 뒤 새 토큰으로 한 번 더 확인한다(감시자가 진행 중 요청과 합친다).
            if (staleAuthFailure) RemoteRecheckRequested?.Invoke(this, EventArgs.Empty);
            // 상태줄 변경은 별도 로컬 경로로 반영한다. 429 직후에는 마지막 확인값을 유지한다.
            if (direct.Error is CollectErrorKind.RateLimited) return direct;
            return Fallback(await Task.Run(Bridge, ct), account);
        }
        lock (_remoteLock)
        {
            _nextDirectRetryUtc = null;
            _lastDirectFailure = null;
            _lastDirectSuccess = null;
            _restoredDirect = null;
            _directFailures = 0;
        }
        return await Task.Run(Bridge, ct);
    }

    /// <summary>
    /// 직접 조회를 하지 않았거나 실패했을 때 보여 줄 결과. 같은 계정의 마지막 직접 조회와 상태줄 기록을
    /// 구간별 관측 시각으로 비교해 더 새로운 값만 고른다(상태줄은 구간이 따로 갱신되므로 전체 시각으로 판단하지 않음).
    /// 상태줄이 더 새로운 구간이 없으면 원격 실패를 그대로 돌려줘 화면이 "마지막 확인값"과 실패 사유를 함께 보이게 한다.
    /// 원격 재시도 시각(<see cref="CollectResult.NextRetryUtc"/>)은 어느 경우에도 유지한다.
    /// </summary>
    CollectResult Fallback(CollectResult bridge, AccountInfo? account)
    {
        lock (_remoteLock) return FallbackLocked(bridge, account);
    }

    CollectResult FallbackLocked(CollectResult bridge, AccountInfo? account)
    {
        var key = account?.Key ?? (bridge.Success ? bridge.Account?.Key : null);
        // 다른 계정의 직접 조회 값은 다시 쓰지 않는다.
        if (key != null && _lastDirectSuccess?.Account?.Key is string lastKey && lastKey != key) _lastDirectSuccess = null;
        // 재시작 후 첫 직접 조회 전이거나 실패했다면, 저장해 둔 같은 계정의 마지막 값을 비교 기준으로 쓴다.
        if (_lastDirectSuccess == null && key != null && _restoredDirect is { } restored)
        {
            if (restored.Account?.Key == key) _lastDirectSuccess = restored with { Account = account ?? bridge.Account ?? restored.Account };
            _restoredDirect = null;
        }
        var last = _lastDirectSuccess;
        var failure = _lastDirectFailure is { } f ? f with { Account = f.Account ?? account, NextRetryUtc = _nextDirectRetryUtc } : null;
        bridge = bridge with { NextRetryUtc = _nextDirectRetryUtc, RetryError = failure?.Error };
        if (!bridge.Success) return failure ?? (last != null ? last with { NextRetryUtc = _nextDirectRetryUtc } : bridge);

        var remoteNote = failure?.Message is string m ? $"계정 직접 조회 실패: {m} Claude Code 상태줄의 기록을 표시합니다." : null;
        if (last == null) return bridge with { Message = remoteNote };

        static DateTimeOffset At(UsageWindow w, CollectResult r) => w.ObservedAtUtc ?? r.ObservedAtUtc ?? DateTimeOffset.MinValue;
        RecordBridgeDivergenceLocked(last, bridge, key);
        var acc = DivergeAccountKey(key ?? last.Account?.Key ?? bridge.Account?.Key);
        var newer = bridge.Windows.Where(b =>
        {
            var d = last.Windows.FirstOrDefault(x => x.Id == b.Id);
            if (d == null) return true;
            if (At(b, bridge) <= At(d, last)) return false;
            // 구 Claude Code 세션이 같은 주기에서 리셋 전 높은 값을 상태줄에 써넣은 경우 덮어쓰지 않는다.
            if (ShouldRejectStaleHighBridgeLocked(acc, d, b, At(d, last), At(b, bridge))) return false;
            return true;
        }).ToList();
        if (newer.Count == 0) return failure ?? last with { NextRetryUtc = _nextDirectRetryUtc };
        var windows = last.Windows
            .Select(d => newer.FirstOrDefault(b => b.Id == d.Id) ?? d with { ObservedAtUtc = At(d, last), ObservationSource = d.ObservationSource ?? last.Source })
            .Concat(newer.Where(b => last.Windows.All(d => d.Id != b.Id)))
            .ToList();
        return bridge with { Windows = windows, ObservedAtUtc = windows.Max(w => w.ObservedAtUtc), Message = remoteNote };
    }

    bool ShouldRejectStaleHighBridgeLocked(string acc, UsageWindow directWin, UsageWindow bridgeWin, DateTimeOffset directAt, DateTimeOffset bridgeAt)
    {
        if (directWin.UsedPercent is not double dUsed || bridgeWin.UsedPercent is not double bUsed) return false;
        if (!SameCycle(directWin.ResetsAtUtc, bridgeWin.ResetsAtUtc) || bridgeWin.ResetsAtUtc is not DateTimeOffset resetAt) return false;

        var cycleKey = (acc, bridgeWin.Id);
        var age = bridgeAt - directAt;
        if (_divergedStatuslineCycles.TryGetValue(cycleKey, out var tracked))
        {
            if (SameCycle(tracked.ResetsAt, resetAt))
            {
                // 직접 조회나 이미 받아들인 상태줄 값에서 조금씩 늘어난 값은 정상 사용이다.
                var known = Math.Max(dUsed, tracked.Accepted ?? dUsed);
                var gradual = bUsed <= known + ConvergenceTolerance;
                var resemblesRejected = Math.Abs(bUsed - tracked.RejectedHigh) <= ConvergenceTolerance;
                var freshDirect = age <= DirectBaselineFreshness;
                if (!gradual && (resemblesRejected || freshDirect && (bUsed > tracked.RejectedHigh || bUsed - dUsed >= DivergenceJumpThreshold)))
                    return true;
                _divergedStatuslineCycles[cycleKey] = tracked with { Accepted = bUsed };
                return false;
            }
            _divergedStatuslineCycles.Remove(cycleKey);
        }

        var recencyLimit = (bridgeWin.DurationMinutes ?? 0) >= 10080 ? WeeklyWindowDivergenceRecency : ShortWindowDivergenceRecency;
        if (age <= recencyLimit && bUsed - dUsed >= DivergenceJumpThreshold)
        {
            _divergedStatuslineCycles[cycleKey] = new(resetAt, bUsed, null);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 새 직접 조회와 상태줄을 비교해 상태줄 불일치 기록을 갱신한다. 직접 조회가 20%p 이상 낮으면(구 Claude Code 세션이 리셋 전 값을
    /// 남긴 경우) 그 높은 값을 기억하고, 주기가 바뀌었거나 직접 조회가 거부한 값에 실제로 도달하면 지운다.
    /// </summary>
    void TrackStatuslineDivergenceLocked((string, string) cycleKey, DateTimeOffset resetAt, double dUsed, double bUsed)
    {
        StatuslineDivergence? tracked = _divergedStatuslineCycles.TryGetValue(cycleKey, out var t) && SameCycle(t.ResetsAt, resetAt) ? t : null;
        if (bUsed - dUsed >= DivergenceJumpThreshold)
            _divergedStatuslineCycles[cycleKey] = new(resetAt, Math.Max(bUsed, tracked?.RejectedHigh ?? bUsed), null);
        else if (tracked is not { } current || dUsed >= current.RejectedHigh - ConvergenceTolerance)
            _divergedStatuslineCycles.Remove(cycleKey);
        else
            _divergedStatuslineCycles[cycleKey] = current with { Accepted = null }; // 새 직접 조회 값이 다시 기준이 된다.
    }

    static bool SameCycle(DateTimeOffset? a, DateTimeOffset? b) =>
        a is DateTimeOffset x && b is DateTimeOffset y && (x - y).Duration() <= CycleTolerance;

    static string DivergeAccountKey(string? key) => string.IsNullOrEmpty(key) ? "-" : key;

    void RecordBridgeDivergenceLocked(CollectResult lastDirect, CollectResult bridge, string? accountKey)
    {
        if (!bridge.Success) return;
        static DateTimeOffset At(UsageWindow w, CollectResult r) => w.ObservedAtUtc ?? r.ObservedAtUtc ?? DateTimeOffset.MinValue;
        var acc = DivergeAccountKey(accountKey ?? lastDirect.Account?.Key ?? bridge.Account?.Key);
        foreach (var b in bridge.Windows)
        {
            if (b.UsedPercent is not double bUsed || b.ResetsAtUtc is not DateTimeOffset bReset) continue;
            var d = lastDirect.Windows.FirstOrDefault(w => w.Id == b.Id);
            if (d?.UsedPercent is not double dUsed || !SameCycle(d.ResetsAtUtc, bReset)) continue;
            if (At(b, bridge) <= At(d, lastDirect)) continue;
            if (dUsed - bUsed >= DivergenceJumpThreshold)
                _divergedDirectCycles[(acc, b.Id)] = bReset;
        }
    }

    CollectResult ReconcileDirectWithBridgeLocked(CollectResult direct, CollectResult bridge, AccountInfo? account)
    {
        if (!bridge.Success) return direct;
        var directKey = account?.Key ?? direct.Account?.Key;
        var bridgeKey = bridge.Account?.Key;
        if (directKey != null && bridgeKey != null && directKey != bridgeKey) return direct;

        static DateTimeOffset At(UsageWindow w, CollectResult r) => w.ObservedAtUtc ?? r.ObservedAtUtc ?? DateTimeOffset.MinValue;
        var acc = DivergeAccountKey(directKey ?? bridgeKey);
        var replaced = 0;
        var merged = new List<UsageWindow>(direct.Windows.Count);

        foreach (var d in direct.Windows)
        {
            var b = bridge.Windows.FirstOrDefault(w => w.Id == d.Id);
            if (b == null || d.UsedPercent is not double dUsed || b.UsedPercent is not double bUsed ||
                !SameCycle(d.ResetsAtUtc, b.ResetsAtUtc) || d.ResetsAtUtc is not DateTimeOffset resetAt)
            {
                if (d.ResetsAtUtc is DateTimeOffset dr && _divergedDirectCycles.TryGetValue((acc, d.Id), out var tracked) && !SameCycle(tracked, dr))
                    _divergedDirectCycles.Remove((acc, d.Id));
                merged.Add(d with { ObservationSource = direct.Source });
                continue;
            }

            var cycleKey = (acc, d.Id);
            var alreadyDiverged = _divergedDirectCycles.TryGetValue(cycleKey, out var divergedReset) && SameCycle(divergedReset, resetAt);
            if (alreadyDiverged)
            {
                if (dUsed <= bUsed + ConvergenceTolerance)
                {
                    _divergedDirectCycles.Remove(cycleKey);
                    // 방향이 뒤집혀 상태줄이 크게 높아졌을 수 있다.
                    TrackStatuslineDivergenceLocked(cycleKey, resetAt, dUsed, bUsed);
                    merged.Add(d with { ObservationSource = direct.Source });
                    continue;
                }
                merged.Add(b with { ObservedAtUtc = At(b, bridge), ObservationSource = SourceKind.ClaudeStatusline });
                replaced++;
                continue;
            }

            if (_divergedDirectCycles.ContainsKey(cycleKey))
                _divergedDirectCycles.Remove(cycleKey);

            // 재시작 직후 등 이전 직접 조회 기록이 없어도, 같은 주기에서 최근 공식 상태줄 값보다 비공식 직접 조회가
            // 비정상적으로 크게 높으면(리셋권 미반영 등) 공식 상태줄 값을 우선하고 해당 주기를 기억한다.
            var recencyLimit = (d.DurationMinutes ?? 0) >= 10080 ? WeeklyWindowDivergenceRecency : ShortWindowDivergenceRecency;
            var age = At(d, direct) - At(b, bridge);
            if (age <= recencyLimit && dUsed - bUsed >= DivergenceJumpThreshold)
            {
                _divergedDirectCycles[cycleKey] = resetAt;
                merged.Add(b with { ObservedAtUtc = At(b, bridge), ObservationSource = SourceKind.ClaudeStatusline });
                replaced++;
                continue;
            }

            // 반대 방향: 직접 조회 값을 채택하고 상태줄 불일치를 기억해 다음 로컬 이벤트에서 높은 구값으로 되돌아가지 않게 한다.
            TrackStatuslineDivergenceLocked(cycleKey, resetAt, dUsed, bUsed);

            merged.Add(d with { ObservationSource = direct.Source });
        }

        if (replaced == 0) return direct;
        var allReplaced = replaced == merged.Count;
        return direct with
        {
            Source = allReplaced ? SourceKind.ClaudeStatusline : direct.Source,
            Windows = merged,
            ObservedAtUtc = allReplaced ? merged.Max(w => w.ObservedAtUtc) : direct.ObservedAtUtc,
        };
    }

    internal void UpdateAuthentication(CollectResult result, bool refreshing)
    {
        if (result.Success) { DirectAuthState = AuthState.Healthy; DirectQueryProblem = null; }
        else if (result.Error == CollectErrorKind.AuthRequired)
        {
            DirectQueryProblem = result.Message;
            DirectAuthState = refreshing ? AuthState.Refreshing : AuthState.Failed;
        }
    }

    CollectResult CollectStatusline(AccountInfo? account)
    {
        ClaudeBridgeRecord? rec = null;
        var bridgePath = AppPaths.ClaudeBridgeForRead;
        if (bridgePath != null)
        {
            try { rec = JsonSerializer.Deserialize(File.ReadAllText(bridgePath), BridgeJsonContext.Default.ClaudeBridgeRecord); }
            catch (Exception ex) when (ex is JsonException or IOException) { Log.Warn($"브리지 기록 읽기 실패: {ex.GetType().Name}"); }
        }
        var linked = IsStatuslineLinked();
        if (rec == null)
        {
            return linked
                ? CollectResult.Fail(CollectErrorKind.NotConfigured, "연동되었습니다. 터미널의 Claude Code에서 응답을 한 번 받으면 한도가 표시됩니다.", SourceKind.ClaudeStatusline)
                : CollectResult.Fail(CollectErrorKind.NotConfigured, "Claude Code 상태줄 연동이 필요합니다.", SourceKind.ClaudeStatusline);
        }
        return ClaudeParsers.FromBridgeRecord(rec, account);
    }

    async Task<CollectResult> CollectDirectAsync(AccountInfo? account, ClaudeLogin login, CancellationToken ct)
    {
        if (!login.HasUsableAccess(_now()))
            return CollectResult.Fail(CollectErrorKind.AuthRequired, ClaudeLogin.SignInMessage, SourceKind.ClaudeOAuthUsage);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return CollectResult.Fail(CollectErrorKind.AuthRequired, "Claude 인증이 거부되었습니다. Claude Code에서 다시 로그인해 주세요.", SourceKind.ClaudeOAuthUsage);
            if ((int)resp.StatusCode == 429)
            {
                TimeSpan? ra = resp.Headers.RetryAfter?.Delta ??
                               (resp.Headers.RetryAfter?.Date is DateTimeOffset d ? d - DateTimeOffset.UtcNow : null);
                return CollectResult.Fail(CollectErrorKind.RateLimited, "요청이 많아 잠시 후 다시 확인합니다.", SourceKind.ClaudeOAuthUsage, ra);
            }
            if (!resp.IsSuccessStatusCode)
                return CollectResult.Fail(CollectErrorKind.Server, "Claude 서버에서 한도를 가져오지 못했습니다.", SourceKind.ClaudeOAuthUsage);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return ClaudeParsers.ParseOAuthUsage(body, account, DateTimeOffset.UtcNow);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return CollectResult.Fail(CollectErrorKind.Timeout, "Claude 응답이 늦어 이번 확인을 건너뛰었습니다.", SourceKind.ClaudeOAuthUsage);
        }
        catch (HttpRequestException)
        {
            return CollectResult.Fail(CollectErrorKind.Network, "네트워크에 연결할 수 없습니다.", SourceKind.ClaudeOAuthUsage);
        }
    }

    /// <summary>CLI 업데이트 중 백그라운드 토큰 연장 세션을 일시 중지하고 진행 중인 세션이 끝날 때까지 대기한다.</summary>
    internal Task<IAsyncDisposable>? SuspendTokenKeeperAsync(CancellationToken ct) =>
        _keeper is ClaudeTokenKeeper tk ? tk.SuspendAsync(ct) : null;

    public ValueTask DisposeAsync()
    {
        _watcher?.Dispose();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
