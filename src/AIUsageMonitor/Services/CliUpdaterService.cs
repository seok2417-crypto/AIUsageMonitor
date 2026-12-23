using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;

namespace AIUsageMonitor.Services;

public sealed record CliToolState
{
    public required CliToolId Tool { get; init; }
    public string Name => CliUpdateLogic.DisplayName(Tool);
    public CliSemVer? InstalledVersion { get; init; }
    public CliSemVer? LatestVersion { get; init; }
    public CliUpdateStatus Status { get; init; } = CliUpdateStatus.Unknown;
    public string? Detail { get; init; }
    public bool CanAutoUpgrade { get; init; }
    public string? ExecutablePath { get; init; }
    public string? NpmPrefix { get; init; }
}

public sealed record CliUpdateSnapshot
{
    public required IReadOnlyList<CliToolState> Tools { get; init; }
    public TimeSpan Elapsed { get; init; }
    public DateTimeOffset? CheckedAtUtc { get; init; }
    public bool IsAdmin { get; init; }
    public bool IsBusy { get; init; }
    public int BadgeCount { get; init; }
    public int UpgradeableCount => Tools.Count(t => t.Status == CliUpdateStatus.Available && t.CanAutoUpgrade && !IsAdmin);
    public CliUpdateSummary Summary => CliUpdateLogic.Summarize(Tools.Select(t => t.Status));

    public static CliUpdateSnapshot Initial(bool isAdmin) => new()
    {
        Tools =
        [
            new CliToolState { Tool = CliToolId.Codex },
            new CliToolState { Tool = CliToolId.ClaudeCode },
            new CliToolState { Tool = CliToolId.Antigravity },
        ],
        IsAdmin = isAdmin,
    };
}

internal sealed record DetectedCliInstall(
    string? ExePath,
    bool CanAutoUpgrade,
    string? NpmPrefix = null,
    string? ManualReason = null);

internal readonly record struct ProcessRunResult(int ExitCode, string Output, bool TimedOut);

/// <summary>
/// Codex, Claude Code, Antigravity CLI의 버전을 확인하고 공식 배포처에서 안전하게 업데이트한다.
/// 조회는 3개 도구를 병렬로 실행하며, 실제 업데이트는 사용자가 요청했을 때만 하나씩 수행한다.
/// </summary>
public sealed class CliUpdaterService : IDisposable
{
    static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    static readonly TimeSpan UpgradeTimeout = TimeSpan.FromSeconds(300);
    static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);
    static readonly Regex TempFolderNameRegex = new(@"^ai-update-[a-f0-9]{32}$", RegexOptions.Compiled);

    readonly JobObject? _job;
    readonly Func<ProviderId, CancellationToken, Task<IAsyncDisposable>> _suspendProvider;
    readonly Func<CliToolId, DetectedCliInstall> _detectInstall;
    readonly Func<CliToolId, string, CancellationToken, Task<CliSemVer>> _readVersion;
    readonly Func<CliToolId, CancellationToken, Task<CliSemVer>> _fetchLatest;
    readonly Func<CliToolState, string, CancellationToken, Task<ProcessRunResult>> _runUpgrade;
    readonly Func<bool> _isAdmin;
    readonly Func<CliToolId, string, string>? _hashFile;
    readonly string _lockFilePath;
    readonly HttpClient _http;
    readonly SemaphoreSlim _opGate = new(1, 1);
    readonly CancellationTokenSource _lifetimeCts = new();
    readonly object _stateLock = new();
    CliUpdateSnapshot _current;
    Task? _activeUpgrade;
    volatile bool _disposed;

    public CliUpdaterService(JobObject job, UsageMonitor monitor)
    {
        _job = job;
        _http = new HttpClient { Timeout = CheckTimeout, MaxResponseContentBufferSize = 1_048_576 };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AIUsageMonitor/1.0");
        _suspendProvider = (p, ct) => monitor.SuspendProviderAsync(p, ct);
        _detectInstall = DetectInstall;
        _readVersion = ReadInstalledVersionCoreAsync;
        _fetchLatest = FetchLatestCoreAsync;
        _runUpgrade = RunUpgradeCoreAsync;
        _isAdmin = IsAdministrator;
        _hashFile = (_, path) => ComputeSha256(path);
        _lockFilePath = Path.Combine(AppPaths.DataDir, "cli-update.lock");
        _current = CliUpdateSnapshot.Initial(_isAdmin());
        _ = Task.Run(CleanupStaleTempDirs);
    }

    internal CliUpdaterService(
        Func<CliToolId, DetectedCliInstall> detectInstall,
        Func<CliToolId, string, CancellationToken, Task<CliSemVer>> readVersion,
        Func<CliToolId, CancellationToken, Task<CliSemVer>> fetchLatest,
        Func<CliToolState, string, CancellationToken, Task<ProcessRunResult>> runUpgrade,
        Func<bool>? isAdmin = null,
        Func<ProviderId, CancellationToken, Task<IAsyncDisposable>>? suspendProvider = null,
        Func<CliToolId, string, string>? hashFile = null,
        string? lockFilePath = null)
    {
        _http = new HttpClient { Timeout = CheckTimeout, MaxResponseContentBufferSize = 1_048_576 };
        _detectInstall = detectInstall;
        _readVersion = readVersion;
        _fetchLatest = fetchLatest;
        _runUpgrade = runUpgrade;
        _isAdmin = isAdmin ?? (() => false);
        _suspendProvider = suspendProvider ?? ((_, _) => Task.FromResult<IAsyncDisposable>(NoopDisposable.Instance));
        _hashFile = hashFile;
        _lockFilePath = lockFilePath ?? Path.Combine(Path.GetTempPath(), $"ai-update-test-{Guid.NewGuid():N}.lock");
        _current = CliUpdateSnapshot.Initial(_isAdmin());
    }

    public CliUpdateSnapshot Current { get { lock (_stateLock) return _current; } }
    public bool IsUpgrading { get { lock (_stateLock) return _activeUpgrade is { IsCompleted: false }; } }
    public event Action<CliUpdateSnapshot>? SnapshotChanged;

    public static bool IsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    static string ReleaseUrl(CliToolId tool) => tool switch
    {
        CliToolId.Codex => "https://registry.npmjs.org/@openai%2fcodex/latest",
        CliToolId.ClaudeCode => "https://downloads.claude.ai/claude-code-releases/stable",
        CliToolId.Antigravity => "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/windows_amd64.json",
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    void Publish(CliUpdateSnapshot snapshot)
    {
        lock (_stateLock) _current = snapshot;
        SnapshotChanged?.Invoke(snapshot);
    }

    void UpdateSingle(CliToolId tool, Func<CliToolState, CliToolState> map, bool? isBusy = null, TimeSpan? elapsed = null, bool recomputeBadge = false)
    {
        CliUpdateSnapshot next;
        lock (_stateLock)
        {
            var list = _current.Tools.Select(t => t.Tool == tool ? map(t) : t).ToList();
            var busy = isBusy ?? _current.IsBusy;
            var temp = _current with
            {
                Tools = list,
                IsBusy = busy,
                Elapsed = elapsed ?? _current.Elapsed,
            };
            next = recomputeBadge ? temp with { BadgeCount = temp.UpgradeableCount } : temp;
            _current = next;
        }
        SnapshotChanged?.Invoke(next);
    }

    /// <summary>3개 CLI의 설치 버전과 최신 안정판을 병렬로 확인한다(조회 전용, 항상 백그라운드 스레드에서 실행).</summary>
    public Task<CliUpdateSnapshot> CheckAllAsync(CancellationToken ct = default) =>
        Task.Run(() => CheckAllCoreAsync(ct), CancellationToken.None);

    async Task<CliUpdateSnapshot> CheckAllCoreAsync(CancellationToken ct)
    {
        if (_disposed) return Current;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var token = linked.Token;
        if (!await _opGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return Current;

        var sw = Stopwatch.StartNew();
        var isAdmin = _isAdmin();
        var previous = Current;
        try
        {
            // 확인 중에는 이전 배지 숫자를 유지해 깜빡임을 막는다.
            Publish(new CliUpdateSnapshot
            {
                Tools = previous.Tools.Select(t => t with { Status = CliUpdateStatus.Checking, Detail = null }).ToList(),
                IsAdmin = isAdmin,
                IsBusy = true,
                BadgeCount = previous.BadgeCount,
                CheckedAtUtc = previous.CheckedAtUtc,
                Elapsed = previous.Elapsed,
            });

            var results = await Task.WhenAll(
                CheckOneAsync(CliToolId.Codex, token),
                CheckOneAsync(CliToolId.ClaudeCode, token),
                CheckOneAsync(CliToolId.Antigravity, token)).ConfigureAwait(false);
            sw.Stop();

            var next = new CliUpdateSnapshot
            {
                Tools = results,
                Elapsed = sw.Elapsed,
                CheckedAtUtc = DateTimeOffset.UtcNow,
                IsAdmin = isAdmin,
                IsBusy = false,
            };
            next = next with { BadgeCount = next.UpgradeableCount };
            Publish(next);
            return next;
        }
        catch (OperationCanceledException)
        {
            Publish(previous with { IsBusy = false, IsAdmin = isAdmin });
            return Current;
        }
        finally
        {
            if (Current.IsBusy)
            {
                var recovered = previous with { IsBusy = false, IsAdmin = isAdmin };
                Publish(recovered);
            }
            _opGate.Release();
        }
    }

    /// <summary>지정한 도구 하나만 업데이트한다(항상 백그라운드 스레드에서 실행).</summary>
    public Task<CliUpdateSnapshot> UpgradeOneAsync(CliToolId tool) =>
        Task.Run(() => UpgradeToolsCoreAsync([tool]), CancellationToken.None);

    /// <summary>업데이트 가능한 모든 도구를 순서대로 업데이트한다(항상 백그라운드 스레드에서 실행).</summary>
    public Task<CliUpdateSnapshot> UpgradeAllAsync() =>
        Task.Run(() =>
        {
            var targets = Current.Tools
                .Where(t => t.Status == CliUpdateStatus.Available && t.CanAutoUpgrade)
                .Select(t => t.Tool)
                .ToArray();
            return targets.Length == 0 ? Task.FromResult(Current) : UpgradeToolsCoreAsync(targets);
        }, CancellationToken.None);

    /// <summary>앱 종료 시 조회 작업은 취소하고, 진행 중인 CLI 업그레이드는 설치가 깨지지 않도록 완료까지 기다린다.</summary>
    public async Task ShutdownAsync(TimeSpan maxWait)
    {
        _disposed = true;
        try { _lifetimeCts.Cancel(); } catch { }
        Task? active;
        lock (_stateLock) active = _activeUpgrade;
        if (active is { IsCompleted: false })
        {
            try { await active.WaitAsync(maxWait).ConfigureAwait(false); }
            catch (TimeoutException) { Log.Warn("종료 대기 중 CLI 업데이트가 아직 완료되지 않았습니다."); }
            catch { }
        }
    }

    async Task<CliUpdateSnapshot> UpgradeToolsCoreAsync(IReadOnlyList<CliToolId> tools)
    {
        if (_disposed || tools.Count == 0) return Current;
        if (!await _opGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return Current;

        var upgradeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) _activeUpgrade = upgradeTcs.Task;

        var sw = Stopwatch.StartNew();
        var isAdmin = _isAdmin();
        FileStream? lockFile = null;
        try
        {
            if (isAdmin)
            {
                var adminSnap = Current with { IsAdmin = true, IsBusy = false, BadgeCount = 0 };
                Publish(adminSnap);
                return adminSnap;
            }

            lockFile = TryAcquireLockFile(_lockFilePath);
            if (lockFile == null)
            {
                foreach (var tool in tools)
                    UpdateSingle(tool, t => t with { Status = CliUpdateStatus.Failed, Detail = "다른 업데이트 작업이 이미 실행 중입니다." }, isBusy: false, recomputeBadge: true);
                return Current;
            }

            Publish(Current with { IsBusy = true, IsAdmin = false });

            foreach (var tool in tools)
            {
                var snap = Current.Tools.First(t => t.Tool == tool);
                if (snap.Status != CliUpdateStatus.Available || !snap.CanAutoUpgrade ||
                    snap.InstalledVersion is null || snap.LatestVersion is null || string.IsNullOrEmpty(snap.ExecutablePath))
                    continue;

                UpdateSingle(tool, t => t with { Status = CliUpdateStatus.Updating, Detail = null }, isBusy: true);
                var updated = await ExecuteUpgradeAsync(snap).ConfigureAwait(false);
                UpdateSingle(tool, _ => updated, isBusy: true, recomputeBadge: true);
            }

            sw.Stop();
            var done = Current with { IsBusy = false, Elapsed = sw.Elapsed, CheckedAtUtc = DateTimeOffset.UtcNow };
            done = done with { BadgeCount = done.UpgradeableCount };
            Publish(done);
            return done;
        }
        finally
        {
            if (lockFile != null)
            {
                try { lockFile.Dispose(); } catch { }
            }
            // 예외가 나더라도 Updating 상태가 영구히 남지 않도록 정리한다.
            var stuck = Current;
            if (stuck.IsBusy || stuck.Tools.Any(t => t.Status == CliUpdateStatus.Updating))
            {
                var fixedTools = stuck.Tools
                    .Select(t => t.Status == CliUpdateStatus.Updating
                        ? t with { Status = CliUpdateStatus.Failed, Detail = t.Detail ?? "업데이트가 중단되었습니다." }
                        : t)
                    .ToList();
                var recovered = stuck with { Tools = fixedTools, IsBusy = false, Elapsed = sw.Elapsed };
                recovered = recovered with { BadgeCount = recovered.UpgradeableCount };
                Publish(recovered);
            }
            upgradeTcs.TrySetResult();
            _opGate.Release();
        }
    }

    static FileStream? TryAcquireLockFile(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    async Task<CliToolState> CheckOneAsync(CliToolId tool, CancellationToken ct)
    {
        DetectedCliInstall detected;
        try { detected = _detectInstall(tool); }
        catch (Exception ex)
        {
            Log.Warn($"CLI 설치 탐색 실패 ({tool}): {ex.Message}");
            return new CliToolState { Tool = tool, Status = CliUpdateStatus.Failed, Detail = ShortError(ex.Message) };
        }

        // 두 작업을 병렬로 시작하되 예외가 관찰되지 않고 새지 않도록 각각 안전하게 처리한다.
        var latestTask = TryFetchLatestAsync(tool, ct);

        if (detected.ExePath == null)
        {
            var (latestMissing, _) = await latestTask.ConfigureAwait(false);
            return new CliToolState
            {
                Tool = tool,
                LatestVersion = latestMissing,
                Status = CliUpdateStatus.Missing,
            };
        }

        CliSemVer? installed = null;
        string? installedError = null;
        try { installed = await _readVersion(tool, detected.ExePath, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { await ObserveAsync(latestTask).ConfigureAwait(false); throw; }
        catch (Exception ex) { installedError = ShortError(ex.Message); }

        var (latest, latestError) = await latestTask.ConfigureAwait(false);

        if (installed == null)
        {
            return new CliToolState
            {
                Tool = tool,
                LatestVersion = latest,
                ExecutablePath = detected.ExePath,
                Status = CliUpdateStatus.Failed,
                Detail = installedError ?? "설치된 버전을 확인하지 못했습니다.",
            };
        }

        if (latest == null)
        {
            return new CliToolState
            {
                Tool = tool,
                InstalledVersion = installed,
                ExecutablePath = detected.ExePath,
                Status = CliUpdateStatus.Failed,
                Detail = latestError ?? "최신 안정판을 확인하지 못했습니다.",
            };
        }

        var canAuto = detected.CanAutoUpgrade;
        var manualReason = detected.ManualReason;
        if (tool == CliToolId.ClaudeCode && canAuto && _hashFile != null)
        {
            if (!IsClaudeNativeInstall(detected.ExePath, installed))
            {
                canAuto = false;
                manualReason = "네이티브 설치가 아니어서 설치한 방식으로 직접 업데이트해 주세요.";
            }
        }
        else if (tool == CliToolId.Codex && canAuto && detected.NpmPrefix != null && _hashFile != null)
        {
            if (!VerifyCodexNpmManifest(detected.NpmPrefix, installed))
            {
                canAuto = false;
                manualReason = "npm 전역 설치 정보와 일치하지 않아 수동으로 업데이트해 주세요.";
            }
            else if (!CanWriteDirectory(detected.NpmPrefix))
            {
                canAuto = false;
                manualReason = $"설치 폴더 쓰기 권한이 없어 관리자 터미널에서 npm install -g @openai/codex@{latest}를 실행해 주세요.";
            }
        }

        var status = CliUpdateLogic.EvaluateStatus(installed, latest, canAuto);
        return new CliToolState
        {
            Tool = tool,
            InstalledVersion = installed,
            LatestVersion = latest,
            Status = status,
            CanAutoUpgrade = canAuto,
            ExecutablePath = detected.ExePath,
            NpmPrefix = detected.NpmPrefix,
            Detail = status == CliUpdateStatus.ManualOnly ? manualReason : null,
        };
    }

    async Task<(CliSemVer? version, string? error)> TryFetchLatestAsync(CliToolId tool, CancellationToken ct)
    {
        try { return (await _fetchLatest(tool, ct).ConfigureAwait(false), null); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (null, ShortError(ex.Message)); }
    }

    static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { }
    }

    async Task<CliToolState> ExecuteUpgradeAsync(CliToolState item)
    {
        var tool = item.Tool;
        var exe = item.ExecutablePath!;
        var before = item.InstalledVersion!;
        var latest = item.LatestVersion!;
        var dir = Path.GetDirectoryName(exe)!;
        var tempRoot = Path.GetTempPath().TrimEnd('\\', '/');
        var tempPath = Path.Combine(tempRoot, "ai-update-" + Guid.NewGuid().ToString("N"));
        DirectoryInfo? createdTemp = null;
        IAsyncDisposable? suspension = null;

        try
        {
            HashSet<string>? filesBefore = null;
            string? hashBefore = null;
            if (tool is CliToolId.ClaudeCode or CliToolId.Antigravity && _hashFile != null)
            {
                filesBefore = Directory.GetFiles(dir).Select(Path.GetFileName).Where(n => n != null).Cast<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                hashBefore = _hashFile(tool, exe);
            }

            suspension = await _suspendProvider(CliUpdateLogic.ToProvider(tool), CancellationToken.None).ConfigureAwait(false);
            createdTemp = Directory.CreateDirectory(tempPath);

            // 업데이트 직전에 설치 버전과 최신 안정판을 다시 확인한다.
            var verifiedBefore = await _readVersion(tool, exe, CancellationToken.None).ConfigureAwait(false);
            var targetLatest = latest;
            try { targetLatest = await _fetchLatest(tool, CancellationToken.None).ConfigureAwait(false); } catch { }

            if (verifiedBefore >= targetLatest)
            {
                var resolved = CliUpdateLogic.EvaluateStatus(verifiedBefore, targetLatest, item.CanAutoUpgrade);
                return item with
                {
                    InstalledVersion = verifiedBefore,
                    LatestVersion = targetLatest,
                    Status = resolved,
                    Detail = null,
                };
            }
            if (verifiedBefore != before)
            {
                item = item with { InstalledVersion = verifiedBefore, LatestVersion = targetLatest };
                before = verifiedBefore;
            }
            else if (targetLatest != latest)
            {
                item = item with { LatestVersion = targetLatest };
            }
            latest = targetLatest;

            var run = await _runUpgrade(item, tempPath, CancellationToken.None).ConfigureAwait(false);

            // 출력 파이프 대기나 비정상 종료 코드가 있더라도 실제 설치 버전을 다시 읽어 성공 여부를 최종 판정한다.
            CliSemVer? after = null;
            string? verifyErr = null;
            try { after = await _readVersion(tool, exe, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { verifyErr = ShortError(ex.Message); }

            if (after != null && after >= latest)
            {
                if (filesBefore != null && hashBefore != null)
                    CleanupOldBackups(tool, dir, filesBefore, hashBefore);
                Log.Info($"CLI 업데이트 완료 ({tool}): {before} → {after}");
                return item with
                {
                    InstalledVersion = after,
                    LatestVersion = latest,
                    Status = CliUpdateStatus.Updated,
                    Detail = null,
                };
            }

            var reason = FormatUpgradeFailure(tool, run, before, after, latest, verifyErr);
            Log.Warn($"CLI 업데이트 실패 ({tool}): {reason}");
            return item with
            {
                InstalledVersion = after ?? before,
                LatestVersion = latest,
                Status = CliUpdateStatus.Failed,
                Detail = reason,
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"CLI 업데이트 실패 ({tool}): {ex.Message}");
            return item with
            {
                Status = CliUpdateStatus.Failed,
                Detail = ShortError(ex.Message),
            };
        }
        finally
        {
            if (suspension != null)
            {
                try { await suspension.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { Log.Warn($"모니터 재개 실패 ({tool}): {ex.GetType().Name}"); }
            }
            CleanupTempDir(createdTemp, tempRoot);
        }
    }

    static string FormatUpgradeFailure(CliToolId tool, ProcessRunResult run, CliSemVer before, CliSemVer? after, CliSemVer latest, string? verifyErr)
    {
        if (run.TimedOut) return $"응답 시간 초과 ({(int)UpgradeTimeout.TotalSeconds}초)";
        if (tool == CliToolId.Codex && !string.IsNullOrEmpty(run.Output) &&
            (run.Output.Contains("EBUSY", StringComparison.OrdinalIgnoreCase) ||
             run.Output.Contains("EPERM", StringComparison.OrdinalIgnoreCase) ||
             run.Output.Contains("EACCES", StringComparison.OrdinalIgnoreCase)))
        {
            return "파일이 사용 중이거나 권한이 부족합니다. 실행 중인 Codex를 닫고 다시 시도해 주세요.";
        }
        if (run.ExitCode != 0)
            return $"종료 코드 {run.ExitCode}: {ShortError(run.Output)}";
        if (after != null)
            return $"재검증 실패 ({before} → {after}, 목표 {latest})";
        return verifyErr ?? "업데이트 후 버전을 확인하지 못했습니다.";
    }

    async Task<ProcessRunResult> RunUpgradeCoreAsync(CliToolState item, string tempPath, CancellationToken ct)
    {
        var tool = item.Tool;
        var exe = item.ExecutablePath!;
        var before = item.InstalledVersion!;
        var latest = item.LatestVersion!;

        switch (tool)
        {
            case CliToolId.Codex:
            {
                var prefix = item.NpmPrefix ?? throw new InvalidOperationException("npm 설치 경로를 확인할 수 없습니다.");
                if (!VerifyCodexNpmManifest(prefix, before))
                    throw new InvalidOperationException("npm 설치 정보 불일치");
                var (nodeExe, npmCli) = FindNodeAndNpm();
                if (nodeExe == null || npmCli == null)
                    throw new InvalidOperationException("Node.js 또는 npm을 찾지 못했습니다.");
                return await RunProcessAsync(
                    nodeExe,
                    [
                        npmCli, "install", "-g",
                        "--prefix", prefix,
                        "--registry=https://registry.npmjs.org/",
                        "--no-fund", "--no-audit", "--logs-max=0", "--fetch-retries=1",
                        $"@openai/codex@{latest}",
                    ],
                    UpgradeTimeout, tempPath, disableAgyAutoUpdate: false, cleanClaudeEnv: false, bindToJob: false, ct).ConfigureAwait(false);
            }
            case CliToolId.ClaudeCode:
            {
                if (!IsClaudeNativeInstall(exe, before))
                    throw new InvalidOperationException("Claude 네이티브 설치 확인 실패");
                var settingsJson = $"{{\"autoUpdatesChannel\":\"stable\",\"minimumVersion\":\"{before}\"}}";
                return await RunProcessAsync(
                    exe, ["--settings", settingsJson, "update"],
                    UpgradeTimeout, tempPath, disableAgyAutoUpdate: false, cleanClaudeEnv: true, bindToJob: false, ct).ConfigureAwait(false);
            }
            case CliToolId.Antigravity:
                return await RunProcessAsync(
                    exe, ["update"],
                    UpgradeTimeout, tempPath, disableAgyAutoUpdate: false, cleanClaudeEnv: false, bindToJob: false, ct).ConfigureAwait(false);
            default:
                throw new ArgumentOutOfRangeException(nameof(tool));
        }
    }

    static DetectedCliInstall DetectInstall(CliToolId tool) => tool switch
    {
        CliToolId.Codex => DetectCodexFromPaths(PathDirs(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
            CodexLocator.Find),
        CliToolId.ClaudeCode => DetectClaudeFromPaths(PathDirs(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin")),
        CliToolId.Antigravity => DetectAntigravity(),
        _ => new DetectedCliInstall(null, false),
    };

    /// <summary>PATH 폴더 순서대로 codex.exe → codex.cmd를 확인해 실제로 사용자가 실행하는 설치를 우선 감지한다.</summary>
    internal static DetectedCliInstall DetectCodexFromPaths(IEnumerable<string> pathDirs, string appDataNpmDir, Func<string?>? fallbackLocator = null)
    {
        foreach (var dir in pathDirs)
        {
            try
            {
                var exe = Path.Combine(dir, "codex.exe");
                if (File.Exists(exe))
                    return new DetectedCliInstall(exe, false, ManualReason: "npm 전역 설치가 아니어서 설치한 앱에서 직접 업데이트해 주세요.");
                var cmd = Path.Combine(dir, "codex.cmd");
                if (File.Exists(cmd))
                    return ClassifyCodexNpm(cmd);
            }
            catch { }
        }

        var defaultCmd = Path.Combine(appDataNpmDir, "codex.cmd");
        if (File.Exists(defaultCmd))
            return ClassifyCodexNpm(defaultCmd);

        var fallback = fallbackLocator?.Invoke();
        if (fallback != null)
            return new DetectedCliInstall(fallback, false, ManualReason: "npm 전역 설치가 아니어서 Codex 앱에서 직접 업데이트해 주세요.");

        return new DetectedCliInstall(null, false);
    }

    static DetectedCliInstall ClassifyCodexNpm(string cmdPath)
    {
        var prefix = Path.GetDirectoryName(cmdPath)!;
        var hasPkg = File.Exists(Path.Combine(prefix, "node_modules", "@openai", "codex", "package.json"));
        var (nodeExe, npmCli) = FindNodeAndNpm();
        if (hasPkg && nodeExe != null && npmCli != null)
            return new DetectedCliInstall(cmdPath, true, NpmPrefix: prefix);
        return new DetectedCliInstall(cmdPath, false, NpmPrefix: prefix,
            ManualReason: hasPkg ? "Node.js/npm을 찾지 못해 수동 업데이트가 필요합니다." : "npm 전역 설치가 아니어서 수동으로 업데이트해 주세요.");
    }

    /// <summary>PATH 폴더 순서대로 claude.exe → claude.cmd를 확인한다. npm 설치(claude.cmd)는 수동 업데이트로 표시한다.</summary>
    internal static DetectedCliInstall DetectClaudeFromPaths(IEnumerable<string> pathDirs, string localBinDir)
    {
        foreach (var dir in pathDirs)
        {
            try
            {
                var exe = Path.Combine(dir, "claude.exe");
                if (File.Exists(exe))
                    return new DetectedCliInstall(exe, true);
                var cmd = Path.Combine(dir, "claude.cmd");
                if (File.Exists(cmd))
                    return new DetectedCliInstall(cmd, false, ManualReason: "npm 설치는 터미널에서 직접 업데이트해 주세요.");
            }
            catch { }
        }

        var localExe = Path.Combine(localBinDir, "claude.exe");
        return File.Exists(localExe) ? new DetectedCliInstall(localExe, true) : new DetectedCliInstall(null, false);
    }

    static DetectedCliInstall DetectAntigravity()
    {
        var exe = AntigravityCollector.FindExecutable();
        return exe == null ? new DetectedCliInstall(null, false) : new DetectedCliInstall(exe, true);
    }

    static (string? nodeExe, string? npmCli) FindNodeAndNpm()
    {
        string? nodeExe = null;
        foreach (var dir in PathDirs())
        {
            try
            {
                var p = Path.Combine(dir, "node.exe");
                if (File.Exists(p)) { nodeExe = p; break; }
            }
            catch { }
        }
        if (nodeExe == null)
        {
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
            if (File.Exists(pf)) nodeExe = pf;
        }
        if (nodeExe == null) return (null, null);

        var candidates = new List<string>();
        var nodeDir = Path.GetDirectoryName(nodeExe);
        if (nodeDir != null) candidates.Add(Path.Combine(nodeDir, "node_modules", "npm", "bin", "npm-cli.js"));
        foreach (var dir in PathDirs())
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "npm.cmd")))
                    candidates.Add(Path.Combine(dir, "node_modules", "npm", "bin", "npm-cli.js"));
            }
            catch { }
        }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node_modules", "npm", "bin", "npm-cli.js"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "npm", "bin", "npm-cli.js"));

        var npmCli = candidates.FirstOrDefault(File.Exists);
        return (nodeExe, npmCli);
    }

    internal static IEnumerable<string> PathDirs() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(d => d.Trim().Trim('"'))
        .Where(d => d.Length > 0 && Path.IsPathFullyQualified(d));

    static bool CanWriteDirectory(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".aum-write-test-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch { return false; }
    }

    static bool VerifyCodexNpmManifest(string prefix, CliSemVer expected)
    {
        try
        {
            var pkgPath = Path.Combine(prefix, "node_modules", "@openai", "codex", "package.json");
            if (!File.Exists(pkgPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(pkgPath));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var ver = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return string.Equals(name, "@openai/codex", StringComparison.Ordinal) &&
                   string.Equals(ver, expected.ToString(), StringComparison.Ordinal);
        }
        catch { return false; }
    }

    static bool IsClaudeNativeInstall(string exePath, CliSemVer version)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expectedExe = Path.GetFullPath(Path.Combine(userProfile, ".local", "bin", "claude.exe"));
        var actualExe = Path.GetFullPath(exePath);
        if (!string.Equals(actualExe, expectedExe, StringComparison.OrdinalIgnoreCase)) return false;
        var versionFile = Path.Combine(userProfile, ".local", "share", "claude", "versions", version.ToString());
        return File.Exists(versionFile);
    }

    async Task<CliSemVer> ReadInstalledVersionCoreAsync(CliToolId tool, string exePath, CancellationToken ct)
    {
        ProcessRunResult run;
        if (exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            run = await RunCmdRawAsync(cmdExe, $"/d /s /c \"\"{exePath}\" --version\"", CheckTimeout,
                cleanClaudeEnv: tool == CliToolId.ClaudeCode, ct).ConfigureAwait(false);
        }
        else
        {
            run = await RunProcessAsync(
                exePath, ["--version"], CheckTimeout, tempDir: null,
                disableAgyAutoUpdate: tool == CliToolId.Antigravity,
                cleanClaudeEnv: tool == CliToolId.ClaudeCode,
                bindToJob: true, ct).ConfigureAwait(false);
        }

        if (run.TimedOut) throw new TimeoutException($"응답 시간 초과 ({(int)CheckTimeout.TotalSeconds}초)");
        if (run.ExitCode != 0) throw new InvalidOperationException($"종료 코드 {run.ExitCode}: {ShortError(run.Output)}");
        if (!CliUpdateLogic.TryParseInstalledVersion(run.Output, out var ver) || ver == null)
            throw new InvalidOperationException($"버전 해석 실패: {ShortError(run.Output)}");
        return ver;
    }

    async Task<CliSemVer> FetchLatestCoreAsync(CliToolId tool, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(ReleaseUrl(tool), ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!CliUpdateLogic.TryParseReleaseResponse(tool, body, out var ver) || ver == null)
            throw new InvalidOperationException("공식 배포처의 버전 응답을 확인할 수 없습니다.");
        return ver;
    }

    Task<ProcessRunResult> RunCmdRawAsync(string cmdExe, string rawArguments, TimeSpan timeout, bool cleanClaudeEnv, CancellationToken ct)
    {
        var psi = CreateBaseStartInfo(cmdExe, tempDir: null, disableAgyAutoUpdate: false, cleanClaudeEnv);
        psi.Arguments = rawArguments;
        return ExecuteProcessAsync(psi, timeout, bindToJob: true, ct);
    }

    Task<ProcessRunResult> RunProcessAsync(string fileName, IReadOnlyList<string> args, TimeSpan timeout,
        string? tempDir, bool disableAgyAutoUpdate, bool cleanClaudeEnv, bool bindToJob, CancellationToken ct)
    {
        var psi = CreateBaseStartInfo(fileName, tempDir, disableAgyAutoUpdate, cleanClaudeEnv);
        foreach (var a in args) psi.ArgumentList.Add(a);
        return ExecuteProcessAsync(psi, timeout, bindToJob, ct);
    }

    static ProcessStartInfo CreateBaseStartInfo(string fileName, string? tempDir, bool disableAgyAutoUpdate, bool cleanClaudeEnv)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = tempDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        if (cleanClaudeEnv)
        {
            foreach (var key in psi.Environment.Keys.Where(k =>
                k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase)).ToList())
                psi.Environment.Remove(key);
        }
        psi.Environment["NO_COLOR"] = "1";
        if (disableAgyAutoUpdate) psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        if (tempDir != null)
        {
            psi.Environment["TEMP"] = tempDir;
            psi.Environment["TMP"] = tempDir;
            psi.Environment["TMPDIR"] = tempDir;
            psi.Environment["npm_config_cache"] = tempDir;
        }
        return psi;
    }

    async Task<ProcessRunResult> ExecuteProcessAsync(ProcessStartInfo psi, TimeSpan timeout, bool bindToJob, CancellationToken ct)
    {
        using var proc = Process.Start(psi) ?? throw new IOException("프로세스를 시작하지 못했습니다.");
        if (bindToJob && _job != null)
        {
            try { _job.Add(proc); }
            catch
            {
                TryKillTree(proc);
                throw;
            }
        }

        proc.StandardInput.Close();
        var stdoutBuf = new BoundedBuffer();
        var stderrBuf = new BoundedBuffer();
        var stdoutTask = stdoutBuf.PumpAsync(proc.StandardOutput);
        var stderrTask = stderrBuf.PumpAsync(proc.StandardError);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (bindToJob) TryKillTree(proc);
            else TryKillTree(proc);
            return new ProcessRunResult(-1, (stdoutBuf.Snapshot() + " " + stderrBuf.Snapshot()).Trim(), TimedOut: true);
        }
        catch
        {
            TryKillTree(proc);
            throw;
        }

        // 자식 프로세스가 출력 파이프를 물려받아 EOF가 지연되더라도 성공을 실패로 오판하지 않고 그때까지 읽은 출력을 쓴다.
        try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); }
        catch (TimeoutException) { }
        catch { }

        var combined = (stdoutBuf.Snapshot() + " " + stderrBuf.Snapshot()).Trim();
        return new ProcessRunResult(proc.ExitCode, combined, TimedOut: false);
    }

    sealed class BoundedBuffer
    {
        const int MaxChars = 65_536;
        readonly object _lock = new();
        readonly StringBuilder _sb = new();

        public async Task PumpAsync(StreamReader reader)
        {
            var buf = new char[4096];
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    lock (_lock)
                    {
                        if (_sb.Length < MaxChars)
                            _sb.Append(buf, 0, Math.Min(n, MaxChars - _sb.Length));
                    }
                }
            }
            catch { }
        }

        public string Snapshot() { lock (_lock) return _sb.ToString(); }
    }

    static void TryKillTree(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { proc.WaitForExit(3000); } catch { }
    }

    static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    static void CleanupOldBackups(CliToolId tool, string dir, HashSet<string> filesBefore, string expectedHash)
    {
        IEnumerable<FileInfo> files;
        try { files = new DirectoryInfo(dir).EnumerateFiles().ToList(); }
        catch (Exception ex) { Log.Warn($"백업 폴더 목록 조회 실패 ({tool}): {ex.GetType().Name}"); return; }

        foreach (var info in files)
        {
            try
            {
                if (!CliUpdateLogic.IsRemovableBackupFile(tool, info.Name)) continue;
                if (filesBefore.Contains(info.Name)) continue;
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (!string.Equals(ComputeSha256(info.FullName), expectedHash, StringComparison.OrdinalIgnoreCase)) continue;
                info.Delete();
            }
            catch (Exception ex) { Log.Warn($"이전 백업 파일 정리 실패 ({tool}, {info.Name}): {ex.GetType().Name}"); }
        }
    }

    static void CleanupTempDir(DirectoryInfo? created, string expectedParent)
    {
        if (created == null) return;
        try
        {
            var current = new DirectoryInfo(created.FullName);
            if (!current.Exists) return;
            if (!string.Equals(current.FullName, created.FullName, StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(current.Parent?.FullName.TrimEnd('\\', '/'), expectedParent, StringComparison.OrdinalIgnoreCase)) return;
            if (!TempFolderNameRegex.IsMatch(current.Name)) return;
            if (current.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            current.Delete(recursive: true);
        }
        catch (Exception ex) { Log.Warn($"임시 폴더 정리 실패: {ex.GetType().Name}"); }
    }

    static void CleanupStaleTempDirs()
    {
        try
        {
            var tempRoot = Path.GetTempPath().TrimEnd('\\', '/');
            var cutoff = DateTime.UtcNow - StaleTempAge;
            foreach (var dir in new DirectoryInfo(tempRoot).EnumerateDirectories("ai-update-*"))
            {
                try
                {
                    if (!TempFolderNameRegex.IsMatch(dir.Name)) continue;
                    if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (dir.LastWriteTimeUtc > cutoff) continue;
                    dir.Delete(recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    static string ShortError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "알 수 없는 오류";
        var single = Regex.Replace(message.Trim(), @"\s+", " ");
        return single.Length <= 200 ? single : single[..199] + "…";
    }

    sealed class NoopDisposable : IAsyncDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _lifetimeCts.Cancel(); } catch { }
        _http.Dispose();
    }
}
