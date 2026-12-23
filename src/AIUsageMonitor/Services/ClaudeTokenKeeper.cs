using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AIUsageMonitor.Services;

/// <summary>
/// Claude Code CLI 로그인 토큰이 만료되기 전에 Claude Code 자신이 토큰을 갱신하도록, 화면 없는 대화형 세션을 잠깐 실행한다.
/// - 질문(모델 호출)을 보내지 않는다.
/// - 이 앱은 로그인 파일을 읽기만 하고 쓰지 않는다. 갱신과 저장은 Claude Code가 자체 잠금 규칙으로 처리한다.
/// - 사용자 MCP 서버를 띄우지 않고(--strict-mcp-config), 자동 업데이트를 끈다.
/// </summary>
public sealed class ClaudeTokenKeeper : ITokenRefresher
{
    /// <summary>만료까지 이 시간보다 적게 남으면 갱신 세션을 실행한다.</summary>
    public static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(10);
    /// <summary>실패 후 다시 시도하기까지의 최소 간격.</summary>
    public static readonly TimeSpan RetryGap = TimeSpan.FromMinutes(4);
    const int SessionTimeoutMs = 45_000;
    static readonly string ArrowDown = "\u001b[B";
    static readonly string Enter = "\r";

    readonly JobObject _job;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Func<DateTimeOffset> _now = () => DateTimeOffset.UtcNow;
    readonly Func<ClaudeLogin> _readLogin = ClaudeLogin.Read;
    readonly Func<string?, bool, CancellationToken, Task<Outcome>>? _runSession;
    DateTimeOffset _lastAttemptUtc = DateTimeOffset.MinValue;
    int _suspended;

    public ClaudeTokenKeeper(JobObject job) => _job = job;

    internal ClaudeTokenKeeper(Func<ClaudeLogin> readLogin, Func<DateTimeOffset> now,
        Func<string?, bool, CancellationToken, Task<Outcome>> runSession)
    {
        _job = null!;
        _readLogin = readLogin;
        _now = now;
        _runSession = runSession;
    }

    /// <summary>연장 시도가 끝났을 때(성공·실패 모두). 결과로 인증 상태를 정리하고 필요하면 원격 재확인을 예약하는 데 쓴다.</summary>
    public event EventHandler<Outcome>? AttemptFinished;
    public bool LastAttemptFailed { get; private set; }
    public bool IsRunning => _gate.CurrentCount == 0;

    public sealed record Outcome(bool Refreshed, DateTimeOffset? ExpiresBefore, DateTimeOffset? ExpiresAfter, string Note, int ElapsedMs);

    static readonly System.Text.RegularExpressions.Regex Ansi = new(@"\x1b(\[[0-9;?>=]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)|[()][A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>가상 콘솔 출력에서 제어 코드와 공백을 지워 문구 비교에 쓴다(단어 사이가 커서 이동으로 표현될 수 있음).</summary>
    public static string Normalize(string screen) =>
        new string(Ansi.Replace(screen, "").Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray());

    public static string? FindClaudeExe()
    {
        foreach (var dir in CliUpdaterService.PathDirs())
        {
            try { var p = Path.Combine(dir, "claude.exe"); if (File.Exists(p)) return p; } catch { }
        }
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        return File.Exists(local) ? local : null;
    }

    /// <summary>CLI 업데이트 중 새 백그라운드 연장을 막고, 이미 실행 중인 세션이 끝날 때까지 기다린다.</summary>
    public async Task<IAsyncDisposable> SuspendAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _suspended);
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            _gate.Release();
            return new KeeperSuspension(this);
        }
        catch
        {
            Interlocked.Decrement(ref _suspended);
            throw;
        }
    }

    sealed class KeeperSuspension(ClaudeTokenKeeper owner) : IAsyncDisposable
    {
        int _disposed;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._suspended);
            return ValueTask.CompletedTask;
        }
    }

    public static DateTimeOffset? ReadExpiry() => ClaudeLogin.Read().AccessExpiresAt;

    /// <summary>필요할 때만 백그라운드로 갱신 세션을 시작한다. 이미 실행 중이거나 최근에 시도했으면 아무것도 하지 않는다.</summary>
    public void EnsureFreshInBackground()
    {
        if (Volatile.Read(ref _suspended) > 0) return;
        var now = _now();
        var login = _readLogin();
        var needsRefresh = !login.HasUsableAccess(now) || (login.AccessExpiresAt is DateTimeOffset e && e - now <= RefreshWindow);
        if (!login.CanRefresh(now) || !needsRefresh) return;
        // 백그라운드 작업이 스케줄되기 전에 호출 직후부터 IsRunning이 true가 되도록 게이트를 먼저 잡는다.
        if (!_gate.Wait(0)) return;
        if (now - _lastAttemptUtc < RetryGap) { _gate.Release(); return; }
        try
        {
            _ = Task.Run(async () =>
            {
                Outcome outcome;
                try { outcome = await RunSessionLockedAsync(null, force: false, CancellationToken.None); }
                finally { _gate.Release(); }
                AttemptFinished?.Invoke(this, outcome);
            });
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    public async Task<Outcome> RunSessionAsync(string? debugFile, bool force, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return new Outcome(false, null, null, "이미 실행 중", 0);
        try { return await RunSessionLockedAsync(debugFile, force, ct); }
        finally { _gate.Release(); }
    }

    async Task<Outcome> RunSessionLockedAsync(string? debugFile, bool force, CancellationToken ct)
    {
        if (_runSession != null)
        {
            _lastAttemptUtc = _now();
            return await _runSession(debugFile, force, ct);
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _lastAttemptUtc = _now();
            var login = _readLogin();
            var before = login.AccessExpiresAt;
            var nowUtc = _now();
            if (!force && !login.CanRefresh(nowUtc))
                return new Outcome(false, before, before, ClaudeLogin.SignInMessage, 0);
            if (!force && login.HasUsableAccess(nowUtc) && before is DateTimeOffset b && b - nowUtc > RefreshWindow)
                return new Outcome(false, before, before, "아직 갱신 시점이 아님", 0);
            var exe = FindClaudeExe();
            if (exe == null) { LastAttemptFailed = true; return new Outcome(false, before, before, "Claude Code CLI를 찾지 못함", 0); }

            var cwd = Path.Combine(AppPaths.DataDir, "claude-refresh");
            Directory.CreateDirectory(cwd);
            var cmd = $"\"{exe}\" --strict-mcp-config";
            if (debugFile != null) cmd += $" --debug-file \"{debugFile}\"";
            var env = HiddenConsoleProcess.BuildEnvironment(("DISABLE_AUTOUPDATER", "1"), ("AIUSAGEMONITOR_TOKEN_KEEPER", "1"));

            Log.Info("Claude 로그인 연장 세션 시작");
            using var proc = HiddenConsoleProcess.Start(cmd, cwd, env, _job);
            var refreshed = false;
            var trustAnswered = false;
            var deadline = Environment.TickCount64 + SessionTimeoutMs;
            while (Environment.TickCount64 < deadline && !proc.HasExited)
            {
                await Task.Delay(500, ct);
                var screen = proc.ScreenTail;
                // 이 앱이 만든 빈 전용 폴더에 대해서만 폴더 신뢰 확인에 "Yes"를 고른다(기본 선택은 "No, exit").
                // 한 번 수락하면 Claude Code가 기억하므로 다음부터는 묻지 않는다.
                if (!trustAnswered && Normalize(screen).Contains("Yes,Itrustthisfolder", StringComparison.Ordinal))
                {
                    await Task.Delay(500, ct);
                    proc.Send(ArrowDown);
                    await Task.Delay(300, ct);
                    proc.Send(Enter);
                    trustAnswered = true;
                    Log.Info("전용 폴더 신뢰 확인에 응답");
                }
                var now = ReadExpiry();
                if (now is DateTimeOffset n && (before is not DateTimeOffset bb || n > bb + TimeSpan.FromMinutes(1)))
                {
                    refreshed = true;
                    await Task.Delay(2000, ct); // 저장이 끝나도록 잠시 대기
                    break;
                }
                // 강제 시험 모드에서는 시작 완료 후 몇 초 더 관찰하고 끝낸다.
                if (force && Environment.TickCount64 > deadline - SessionTimeoutMs + 20_000) break;
            }
            // 정상 종료: Ctrl+C 두 번, 안 되면 강제 종료
            proc.Send("\u0003"); await Task.Delay(300, ct); proc.Send("\u0003");
            if (!proc.WaitForExit(5000)) proc.Kill();
            if (debugFile != null) try { File.WriteAllText(debugFile + ".screen.txt", proc.ScreenTail); } catch { }

            var after = ReadExpiry();
            LastAttemptFailed = !refreshed && !force;
            var note = refreshed ? "Claude Code가 토큰을 갱신함" : "토큰 변화 없음";
            Log.Info($"Claude 로그인 연장 세션 종료: {note} ({sw.ElapsedMilliseconds} ms)");
            return new Outcome(refreshed, before, after, note, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastAttemptFailed = true;
            Log.Error("Claude 로그인 연장 세션 실패", ex);
            return new Outcome(false, null, null, "실행 실패: " + ex.GetType().Name, (int)sw.ElapsedMilliseconds);
        }
    }
}

/// <summary>로그인 연장 실행기. 수집기 시험에서 실제 Claude Code 세션 대신 가짜를 넣을 수 있게 분리했다.</summary>
internal interface ITokenRefresher
{
    bool IsRunning { get; }
    void EnsureFreshInBackground();
    event EventHandler<ClaudeTokenKeeper.Outcome>? AttemptFinished;
}
