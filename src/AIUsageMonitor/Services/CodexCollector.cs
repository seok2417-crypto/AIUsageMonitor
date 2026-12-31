using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;

namespace AIUsageMonitor.Services;

/// <summary>공식 Codex App Server의 <c>account/read</c> + <c>account/rateLimits/read</c>로 실제 한도를 읽는다.</summary>
public sealed class CodexCollector : IUsageCollector
{
    readonly JobObject _job;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly string? _exeOverride;
    CodexAppServer? _server;
    DateTimeOffset _nextStartAllowed = DateTimeOffset.MinValue;
    int _startFailures;

    public CodexCollector(JobObject job) => _job = job;

    internal CodexCollector(JobObject job, string exePath) : this(job) => _exeOverride = exePath;

    public ProviderId Provider => ProviderId.Codex;
    public bool SupportsPolling => true;
    public event EventHandler? DataMayHaveChanged;
    public int? HelperProcessId => _server is { HasExited: false } s ? s.ProcessId : null;
    public string? ExePath { get; private set; }

    /// <summary>
    /// 창이 보일 때만 app-server를 계속 띄워 두고(갱신 이벤트 수신), 트레이 대기 중에는 조회 후 바로 닫아
    /// 보조 프로세스 메모리(약 120MB)를 상시 점유하지 않는다.
    /// </summary>
    public bool KeepAlive { get; set; } = true;

    async Task<CodexAppServer?> EnsureServerAsync(CancellationToken ct)
    {
        if (_server is { HasExited: false }) return _server;
        if (_server != null) { await _server.DisposeAsync(); _server = null; }
        if (DateTimeOffset.UtcNow < _nextStartAllowed) return null;

        ExePath = _exeOverride ?? CodexLocator.Find();
        if (ExePath == null) return null;
        try
        {
            _server = await CodexAppServer.StartAsync(ExePath, _job, ct);
            _serverStartedUtc = DateTimeOffset.UtcNow;
            _server.Notification += OnNotification;
            _startFailures = 0;
            return _server;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _startFailures++;
            _nextStartAllowed = DateTimeOffset.UtcNow + Backoff.Next(_startFailures, null);
            Log.Error("Codex app-server 시작 실패", ex);
            throw;
        }
    }

    DateTimeOffset _serverStartedUtc;
    string? _lastAccountSignature;

    /// <summary>
    /// 서버가 시작 직후 보내는 상태 알림은 무시한다(조회 → 새 프로세스 → 알림 → 재조회 순환 방지).
    /// 계정 알림은 인증 방식·플랜이 실제로 바뀐 경우에만 재조회한다.
    /// </summary>
    void OnNotification(string method, JsonElement p)
    {
        if (!KeepAlive || DateTimeOffset.UtcNow - _serverStartedUtc < TimeSpan.FromSeconds(10)) return;
        if (method == "account/updated")
        {
            var sig = p.ValueKind == JsonValueKind.Object ? p.GetRawText() : "";
            if (sig == _lastAccountSignature) return;
            _lastAccountSignature = sig;
        }
        if (method is "account/rateLimits/updated" or "account/updated" or "account/login/completed")
            DataMayHaveChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<CollectResult> CollectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            CodexAppServer? server;
            try { server = await EnsureServerAsync(ct); }
            catch (Exception) { return CollectResult.Fail(CollectErrorKind.Other, "Codex 연결을 시작하지 못했습니다. 잠시 후 다시 시도합니다.", SourceKind.CodexAppServer); }
            if (server == null)
            {
                return ExePath == null && CodexLocator.Find() == null
                    ? CollectResult.Fail(CollectErrorKind.NotInstalled, "이 PC에서 Codex를 찾지 못했습니다. Codex 앱 또는 Codex CLI를 설치하고 로그인해 주세요.", SourceKind.CodexAppServer)
                    : CollectResult.Fail(CollectErrorKind.Other, "Codex 연결 재시도 대기 중입니다.", SourceKind.CodexAppServer);
            }

            var timeout = TimeSpan.FromSeconds(25);
            var accRaw = await server.RequestAsync("account/read", new JsonObject { ["refreshToken"] = false }, timeout, ct);
            var acc = CodexRateLimitParser.ParseAccount(accRaw);
            if (acc.Error != CollectErrorKind.None)
                return CollectResult.Fail(acc.Error, acc.Message!, SourceKind.CodexAppServer);

            var rlRaw = await server.RequestAsync("account/rateLimits/read", new JsonObject { ["excludeResetCreditDetails"] = true }, timeout, ct);
            var result = CodexRateLimitParser.ParseRateLimits(rlRaw, acc.Account, DateTimeOffset.UtcNow);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException)
        {
            await ResetServerAsync();
            return CollectResult.Fail(CollectErrorKind.Timeout, "Codex 응답이 늦어 이번 확인을 건너뛰었습니다.", SourceKind.CodexAppServer);
        }
        catch (JsonRpcException ex)
        {
            Log.Warn($"Codex JSON-RPC 오류 code={ex.Code}");
            if (IsAuthErrorMessage(ex.Message))
            {
                await ResetServerAsync();
                return CollectResult.Fail(CollectErrorKind.AuthRequired, "Codex 로그인이 만료되었습니다. Codex 앱 또는 CLI(codex login)에서 다시 로그인해 주세요.", SourceKind.CodexAppServer);
            }
            var m = ex.Message.ToLowerInvariant();
            if (m.Contains("429") || m.Contains("too many") || m.Contains("rate limit"))
                return CollectResult.Fail(CollectErrorKind.RateLimited, "요청이 많아 잠시 후 다시 확인합니다.", SourceKind.CodexAppServer);
            return CollectResult.Fail(CollectErrorKind.Server, "Codex 서버에서 한도를 가져오지 못했습니다.", SourceKind.CodexAppServer);
        }
        catch (IOException)
        {
            await ResetServerAsync();
            return CollectResult.Fail(CollectErrorKind.Network, "Codex 연결이 끊겨 다시 연결합니다.", SourceKind.CodexAppServer);
        }
        catch (Exception ex)
        {
            Log.Error("Codex 수집 오류", ex);
            return CollectResult.Fail(CollectErrorKind.Other, "Codex 한도를 확인하지 못했습니다.", SourceKind.CodexAppServer);
        }
        finally
        {
            try { if (!KeepAlive) await ResetServerAsync(); }
            finally { _gate.Release(); }
        }
    }

    /// <summary>대기 상태에서 진행 중인 조회가 없으면 보조 프로세스를 닫는다.</summary>
    public async Task ReleaseIfIdleAsync()
    {
        if (KeepAlive || !await _gate.WaitAsync(0)) return;
        try { if (!KeepAlive) await ResetServerAsync(); }
        finally { _gate.Release(); }
    }

    /// <summary>CLI 업데이트 전 파일 잠금을 풀기 위해 진행 중인 조회가 끝난 뒤 보조 프로세스를 강제 종료한다.</summary>
    public async Task ForceReleaseAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await ResetServerAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    internal static bool IsAuthErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var m = message.ToLowerInvariant();
        return m.Contains("401") || m.Contains("403") || m.Contains("unauthorized")
            || m.Contains("login") || m.Contains("auth")
            || m.Contains("token_revoked") || m.Contains("revoked")
            || m.Contains("sign in") || m.Contains("log out")
            || m.Contains("refresh token") || m.Contains("access token");
    }

    async Task ResetServerAsync()
    {
        if (_server != null) { _server.Notification -= OnNotification; await _server.DisposeAsync(); _server = null; }
    }

    public async ValueTask DisposeAsync()
    {
        if (await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            try { await ResetServerAsync().ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        else
        {
            await ResetServerAsync().ConfigureAwait(false);
        }
    }
}
