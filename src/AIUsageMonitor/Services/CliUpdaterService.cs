using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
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
    public int? ProgressPercent { get; init; }
    public string? ProgressLabel { get; init; }
    public string? DownloadPageUrl { get; init; }
    internal AppReleaseInfo? AppRelease { get; init; }
    internal string? AppExpectedSha256 { get; init; }
}

public sealed record CliUpdateSnapshot
{
    public required IReadOnlyList<CliToolState> Tools { get; init; }
    public TimeSpan Elapsed { get; init; }
    public DateTimeOffset? CheckedAtUtc { get; init; }
    public bool IsAdmin { get; init; }
    public bool IsBusy { get; init; }
    public int BadgeCount { get; init; }
    /// <summary>탭 배지 숫자: 자동 업데이트 가능 항목 + 수동으로만 받을 수 있는 이 앱의 새 버전.</summary>
    public int ActionableCount => UpgradeableCount + Tools.Count(t => t.Tool == CliToolId.AIUsageMonitor && t.Status == CliUpdateStatus.ManualOnly);
    public int UpgradeableCount => Tools.Count(t => t.Status == CliUpdateStatus.Available && t.CanAutoUpgrade && (t.Tool == CliToolId.AIUsageMonitor || !IsAdmin));
    public CliUpdateSummary Summary => CliUpdateLogic.Summarize(Tools.Select(t => t.Status));

    public static CliUpdateSnapshot Initial(bool isAdmin) => new()
    {
        Tools =
        [
            new CliToolState { Tool = CliToolId.AIUsageMonitor, InstalledVersion = CliUpdaterService.ReadCurrentAppVersion() },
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

internal sealed record AppReleaseLookup(AppReleaseInfo? Release, string? ExpectedSha256, bool NotFound);

/// <summary>
/// AIUsageMonitor 자체 및 Codex, Claude Code, Antigravity CLI의 버전을 확인하고 공식 배포처에서 안전하게 업데이트한다.
/// 조회는 4개 대상을 병렬로 실행하며, 실제 업데이트는 사용자가 요청했을 때만 순서대로 수행한다.
/// </summary>
public sealed class CliUpdaterService : IDisposable
{
    public const string GitHubLatestReleaseApi = "https://api.github.com/repos/seok2417-crypto/AIUsageMonitor/releases/latest";
    public const string GitHubReleasesPage = "https://github.com/seok2417-crypto/AIUsageMonitor/releases/latest";

    static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    static readonly TimeSpan UpgradeTimeout = TimeSpan.FromSeconds(300);
    static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);
    const long MaxAppZipBytes = 250L * 1024 * 1024;
    internal const long MaxAppExeBytes = 512L * 1024 * 1024;
    const long MaxNoticesBytes = 4L * 1024 * 1024;
    const string NoticesFileName = "THIRD_PARTY_NOTICES.md";
    static readonly Regex TempFolderNameRegex = new(@"^ai-update-[a-f0-9]{32}$", RegexOptions.Compiled);

    readonly JobObject? _job;
    readonly Func<ProviderId, CancellationToken, Task<IAsyncDisposable>> _suspendProvider;
    readonly Func<CliToolId, DetectedCliInstall> _detectInstall;
    readonly Func<CliToolId, string, CancellationToken, Task<CliSemVer>> _readVersion;
    readonly Func<CliToolId, CancellationToken, Task<CliSemVer>> _fetchLatest;
    readonly Func<CliToolState, string, CancellationToken, Task<ProcessRunResult>> _runUpgrade;
    readonly Func<CancellationToken, Task<AppReleaseLookup>> _fetchAppRelease;
    readonly Func<string, string, Action<int>, CancellationToken, Task> _downloadFile;
    readonly Action<string, string> _moveFile;
    readonly Func<ProcessStartInfo, bool> _startProcess;
    readonly Func<bool> _isAdmin;
    readonly Func<CliToolId, string, string>? _hashFile;
    readonly Func<CliSemVer> _currentAppVersion;
    readonly Func<string?> _currentAppExePath;
    readonly Func<string, bool> _canWriteDir;
    readonly Func<string, bool> _isSingleFileDeploy;
    readonly string _lockFilePath;
    readonly HttpClient _http;
    readonly HttpClient _downloadHttp;
    readonly TimeSpan _downloadTimeout = DownloadTimeout;
    readonly TimeSpan _downloadIdleTimeout = DownloadIdleTimeout;
    readonly SemaphoreSlim _opGate = new(1, 1);
    readonly CancellationTokenSource _lifetimeCts = new();
    readonly object _stateLock = new();
    CliUpdateSnapshot _current;
    Task? _activeUpgrade;
    volatile bool _disposed;
    /// <summary>새 버전을 띄워 재시작이 확정됨. 앱이 끝날 때까지 새 작업을 받지 않는다.</summary>
    volatile bool _restarting;

    // 새 프로세스 실행과 앱 종료 요청 중 먼저 온 쪽만 이기게 한다.
    const int LaunchIdle = 0, LaunchCommitted = 1, LaunchBlocked = 2;
    int _launchState;

    public CliUpdaterService(JobObject job, UsageMonitor monitor)
    {
        _job = job;
        _http = new HttpClient { Timeout = CheckTimeout, MaxResponseContentBufferSize = 1_048_576 };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AIUsageMonitor/1.0");
        _downloadHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // 제한 시간은 DownloadFileCoreAsync가 본문까지 관리한다
        _downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd("AIUsageMonitor/1.0");

        _suspendProvider = (p, ct) => monitor.SuspendProviderAsync(p, ct);
        _detectInstall = DetectInstall;
        _readVersion = ReadInstalledVersionCoreAsync;
        _fetchLatest = FetchLatestCoreAsync;
        _runUpgrade = RunUpgradeCoreAsync;
        _fetchAppRelease = FetchAppReleaseCoreAsync;
        _downloadFile = DownloadFileCoreAsync;
        _moveFile = File.Move;
        _startProcess = StartProcessCore;
        _isAdmin = IsAdministrator;
        _hashFile = (_, path) => ComputeSha256(path);
        _currentAppVersion = ReadCurrentAppVersion;
        _currentAppExePath = () => AppPaths.ExePath;
        _canWriteDir = CanWriteDirectory;
        _isSingleFileDeploy = IsSingleFileAppExe;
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
        string? lockFilePath = null,
        Func<CancellationToken, Task<AppReleaseLookup>>? fetchAppRelease = null,
        Func<string, string, Action<int>, CancellationToken, Task>? downloadFile = null,
        Action<string, string>? moveFile = null,
        Func<ProcessStartInfo, bool>? startProcess = null,
        Func<CliSemVer>? currentAppVersion = null,
        Func<string?>? currentAppExePath = null,
        Func<string, bool>? canWriteDir = null,
        Func<string, bool>? isSingleFileDeploy = null,
        HttpMessageHandler? httpHandler = null,
        TimeSpan? downloadTimeout = null,
        TimeSpan? downloadIdleTimeout = null)
    {
        _http = new HttpClient(httpHandler ?? new HttpClientHandler(), disposeHandler: httpHandler == null) { Timeout = CheckTimeout, MaxResponseContentBufferSize = 1_048_576 };
        _downloadHttp = new HttpClient(httpHandler ?? new HttpClientHandler(), disposeHandler: httpHandler == null) { Timeout = Timeout.InfiniteTimeSpan };
        _downloadTimeout = downloadTimeout ?? DownloadTimeout;
        _downloadIdleTimeout = downloadIdleTimeout ?? DownloadIdleTimeout;
        _detectInstall = detectInstall;
        _readVersion = readVersion;
        _fetchLatest = fetchLatest;
        _runUpgrade = runUpgrade;
        _fetchAppRelease = fetchAppRelease ?? (httpHandler != null ? FetchAppReleaseCoreAsync : _ => Task.FromResult(new AppReleaseLookup(null, null, NotFound: true)));
        _downloadFile = downloadFile ?? DownloadFileCoreAsync;
        _moveFile = moveFile ?? File.Move;
        _startProcess = startProcess ?? StartProcessCore;
        _isAdmin = isAdmin ?? (() => false);
        _suspendProvider = suspendProvider ?? ((_, _) => Task.FromResult<IAsyncDisposable>(NoopDisposable.Instance));
        _hashFile = hashFile;
        _currentAppVersion = currentAppVersion ?? ReadCurrentAppVersion;
        _currentAppExePath = currentAppExePath ?? (() => @"C:\Apps\AIUsageMonitor.exe");
        _canWriteDir = canWriteDir ?? (_ => true);
        _isSingleFileDeploy = isSingleFileDeploy ?? (_ => true);
        _lockFilePath = lockFilePath ?? Path.Combine(Path.GetTempPath(), $"ai-update-test-{Guid.NewGuid():N}.lock");
        _current = CliUpdateSnapshot.Initial(_isAdmin());
    }

    public CliUpdateSnapshot Current { get { lock (_stateLock) return _current; } }
    public bool IsUpgrading { get { lock (_stateLock) return _activeUpgrade is { IsCompleted: false }; } }
    /// <summary>진행 중인 업데이트가 이 앱 자체의 것인지(CLI 업데이트와 종료 안내를 구분하는 데 쓴다).</summary>
    public bool IsSelfUpgrading => IsUpgrading &&
        Current.Tools.Any(t => t.Tool == CliToolId.AIUsageMonitor && t.Status == CliUpdateStatus.Updating);
    public event Action<CliUpdateSnapshot>? SnapshotChanged;
    /// <summary>자체 업데이트가 완료되어 새 프로세스를 띄운 직후, 현재 앱을 정상 종료하도록 요청한다.</summary>
    public event Action? RestartRequested;

    public static CliSemVer ReadCurrentAppVersion()
    {
        var v = typeof(CliUpdaterService).Assembly.GetName().Version;
        return v == null ? new CliSemVer(0, 0, 0) : new CliSemVer(v.Major, v.Minor, Math.Max(0, v.Build));
    }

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
            next = recomputeBadge ? temp with { BadgeCount = temp.ActionableCount } : temp;
            _current = next;
        }
        SnapshotChanged?.Invoke(next);
    }

    /// <summary>AIUsageMonitor와 3개 CLI의 설치 버전 및 최신 안정판을 병렬로 확인한다(조회 전용).</summary>
    public Task<CliUpdateSnapshot> CheckAllAsync(CancellationToken ct = default) =>
        Task.Run(() => CheckAllCoreAsync(ct), CancellationToken.None);

    async Task<CliUpdateSnapshot> CheckAllCoreAsync(CancellationToken ct)
    {
        if (_disposed) return Current;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var token = linked.Token;
        if (!await _opGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return Current;
        if (_disposed || _restarting) { _opGate.Release(); return Current; }

        var sw = Stopwatch.StartNew();
        var isAdmin = _isAdmin();
        var previous = Current;
        try
        {
            Publish(new CliUpdateSnapshot
            {
                Tools = previous.Tools.Select(t => t with { Status = CliUpdateStatus.Checking, Detail = null, ProgressPercent = null, ProgressLabel = null }).ToList(),
                IsAdmin = isAdmin,
                IsBusy = true,
                BadgeCount = previous.BadgeCount,
                CheckedAtUtc = previous.CheckedAtUtc,
                Elapsed = previous.Elapsed,
            });

            var results = await Task.WhenAll(
                CheckAppSelfAsync(token),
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
            next = next with { BadgeCount = next.ActionableCount };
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

    /// <summary>지정한 항목 하나만 업데이트한다(항상 백그라운드 스레드에서 실행).</summary>
    public Task<CliUpdateSnapshot> UpgradeOneAsync(CliToolId tool) =>
        Task.Run(() => UpgradeToolsCoreAsync([tool]), CancellationToken.None);

    /// <summary>업데이트 가능한 항목을 모두 업데이트한다. CLI를 먼저 끝내고, 이 앱 업데이트가 있으면 마지막에 교체 후 재시작한다.</summary>
    public Task<CliUpdateSnapshot> UpgradeAllAsync() =>
        Task.Run(() =>
        {
            var cur = Current;
            var targets = cur.Tools
                .Where(t => t.Status == CliUpdateStatus.Available && t.CanAutoUpgrade && (t.Tool == CliToolId.AIUsageMonitor || !cur.IsAdmin))
                .OrderBy(t => t.Tool == CliToolId.AIUsageMonitor ? 1 : 0)
                .Select(t => t.Tool)
                .ToArray();
            return targets.Length == 0 ? Task.FromResult(cur) : UpgradeToolsCoreAsync(targets);
        }, CancellationToken.None);

    /// <summary>
    /// 앱 종료 시 조회와 자체 업데이트 다운로드는 취소하고, 진행 중인 CLI 업데이트나 실행 파일 교체는
    /// 설치가 깨지지 않도록 완료까지 기다린다. 이후에는 새 버전을 자동으로 실행하지 않는다.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan maxWait)
    {
        _disposed = true;
        Interlocked.CompareExchange(ref _launchState, LaunchBlocked, LaunchIdle);
        try { _lifetimeCts.Cancel(); } catch { }
        Task? active;
        lock (_stateLock) active = _activeUpgrade;
        if (active is { IsCompleted: false })
        {
            try { await active.WaitAsync(maxWait).ConfigureAwait(false); }
            catch (TimeoutException) { Log.Warn("종료 대기 중 업데이트가 아직 완료되지 않았습니다."); }
            catch { }
        }
    }

    async Task<CliUpdateSnapshot> UpgradeToolsCoreAsync(IReadOnlyList<CliToolId> tools)
    {
        if (_disposed || tools.Count == 0) return Current;
        if (!await _opGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return Current;
        if (_disposed || _restarting) { _opGate.Release(); return Current; }

        var upgradeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) _activeUpgrade = upgradeTcs.Task;

        var sw = Stopwatch.StartNew();
        var isAdmin = _isAdmin();
        FileStream? lockFile = null;
        var restartNeeded = false;
        try
        {
            var runnable = tools.Where(t => t == CliToolId.AIUsageMonitor || !isAdmin).ToList();
            if (runnable.Count == 0)
            {
                var adminSnap = Current with { IsAdmin = isAdmin, IsBusy = false };
                adminSnap = adminSnap with { BadgeCount = adminSnap.ActionableCount };
                Publish(adminSnap);
                return adminSnap;
            }

            lockFile = TryAcquireLockFile(_lockFilePath);
            if (lockFile == null)
            {
                foreach (var tool in runnable)
                    UpdateSingle(tool, t => t with { Status = CliUpdateStatus.Failed, Detail = "다른 업데이트 작업이 이미 실행 중입니다." }, isBusy: false, recomputeBadge: true);
                return Current;
            }

            Publish(Current with { IsBusy = true, IsAdmin = isAdmin });

            foreach (var tool in runnable)
            {
                if (_disposed) break; // 종료 요청 후에는 남은 항목을 새로 시작하지 않는다
                var snap = Current.Tools.First(t => t.Tool == tool);
                if (snap.Status != CliUpdateStatus.Available || !snap.CanAutoUpgrade ||
                    snap.InstalledVersion is null || snap.LatestVersion is null)
                    continue;

                UpdateSingle(tool, t => t with { Status = CliUpdateStatus.Updating, Detail = null, ProgressPercent = null, ProgressLabel = null }, isBusy: true);
                if (tool == CliToolId.AIUsageMonitor)
                {
                    var (updated, restarted) = await ExecuteSelfUpgradeAsync(snap).ConfigureAwait(false);
                    UpdateSingle(tool, _ => updated, isBusy: true, recomputeBadge: true);
                    if (restarted) { restartNeeded = true; break; }
                }
                else
                {
                    if (string.IsNullOrEmpty(snap.ExecutablePath)) continue;
                    var updated = await ExecuteCliUpgradeAsync(snap).ConfigureAwait(false);
                    UpdateSingle(tool, _ => updated, isBusy: true, recomputeBadge: true);
                }
            }

            sw.Stop();
            var done = Current with { IsBusy = false, Elapsed = sw.Elapsed, CheckedAtUtc = DateTimeOffset.UtcNow };
            done = done with { BadgeCount = done.ActionableCount };
            Publish(done);
            return done;
        }
        finally
        {
            if (lockFile != null)
            {
                try { lockFile.Dispose(); } catch { }
            }
            var stuck = Current;
            if (stuck.IsBusy || stuck.Tools.Any(t => t.Status == CliUpdateStatus.Updating))
            {
                var fixedTools = stuck.Tools
                    .Select(t => t.Status == CliUpdateStatus.Updating
                        ? t with { Status = CliUpdateStatus.Failed, Detail = t.Detail ?? "업데이트가 중단되었습니다.", ProgressPercent = null, ProgressLabel = null }
                        : t)
                    .ToList();
                var recovered = stuck with { Tools = fixedTools, IsBusy = false, Elapsed = sw.Elapsed };
                recovered = recovered with { BadgeCount = recovered.ActionableCount };
                Publish(recovered);
            }
            upgradeTcs.TrySetResult();
            _opGate.Release();
            if (restartNeeded) RestartRequested?.Invoke();
        }
    }

    async Task<CliToolState> CheckAppSelfAsync(CancellationToken ct)
    {
        var installed = _currentAppVersion();
        var exePath = _currentAppExePath();
        try
        {
            var lookup = await _fetchAppRelease(ct).ConfigureAwait(false);
            if (lookup.NotFound || lookup.Release == null)
            {
                return new CliToolState
                {
                    Tool = CliToolId.AIUsageMonitor,
                    InstalledVersion = installed,
                    ExecutablePath = exePath,
                    Status = CliUpdateStatus.NoRelease,
                    DownloadPageUrl = GitHubReleasesPage,
                };
            }

            var rel = lookup.Release;
            var exeDir = string.IsNullOrEmpty(exePath) ? null : Path.GetDirectoryName(exePath);
            var canAuto = false;
            string? manualReason = null;

            if (installed < rel.Version)
            {
                if (string.IsNullOrEmpty(rel.ZipDownloadUrl) || string.IsNullOrEmpty(lookup.ExpectedSha256))
                {
                    manualReason = "릴리스에 검증용 SHA-256이 없어 다운로드 페이지를 열어 주세요.";
                }
                else if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(exeDir) || !_isSingleFileDeploy(exePath))
                {
                    manualReason = "단일 실행 파일 배포본이 아니어서 수동으로 업데이트해 주세요.";
                }
                else if (!_canWriteDir(exeDir))
                {
                    manualReason = "현재 실행 폴더에 쓰기 권한이 없어 다운로드 페이지를 열어 주세요.";
                }
                else
                {
                    canAuto = true;
                }
            }

            var status = CliUpdateLogic.EvaluateStatus(installed, rel.Version, canAuto);
            return new CliToolState
            {
                Tool = CliToolId.AIUsageMonitor,
                InstalledVersion = installed,
                LatestVersion = rel.Version,
                Status = status,
                CanAutoUpgrade = canAuto,
                ExecutablePath = exePath,
                DownloadPageUrl = rel.HtmlUrl,
                AppRelease = rel,
                AppExpectedSha256 = lookup.ExpectedSha256,
                Detail = status == CliUpdateStatus.ManualOnly ? manualReason : null,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warn($"AIUsageMonitor 자체 업데이트 확인 실패: {ex.Message}");
            return new CliToolState
            {
                Tool = CliToolId.AIUsageMonitor,
                InstalledVersion = installed,
                ExecutablePath = exePath,
                Status = CliUpdateStatus.Failed,
                Detail = ShortError(ex.Message),
                DownloadPageUrl = GitHubReleasesPage,
            };
        }
    }

    async Task<(CliToolState state, bool restarted)> ExecuteSelfUpgradeAsync(CliToolState item)
    {
        // 실행 파일 교체를 시작하기 전까지는 앱 종료 시 바로 취소할 수 있다.
        var ct = _lifetimeCts.Token;
        var tempRoot = Path.GetTempPath().TrimEnd('\\', '/');
        DirectoryInfo? createdTemp = null;
        string? exePath = null, newPath = null;
        try
        {
            // 트레이에 오래 떠 있던 동안 릴리스가 바뀌었을 수 있으므로 설치 직전에 다시 조회한다.
            item = await CheckAppSelfAsync(ct).ConfigureAwait(false);
            if (item.Status != CliUpdateStatus.Available) return (item, false);

            exePath = item.ExecutablePath;
            var rel = item.AppRelease;
            var expectedSha = item.AppExpectedSha256;
            if (string.IsNullOrEmpty(exePath) || rel == null || string.IsNullOrEmpty(rel.ZipDownloadUrl) || string.IsNullOrEmpty(expectedSha))
                throw new InvalidOperationException("업데이트 패키지 정보가 부족합니다.");
            if (!CliUpdateLogic.IsTrustedGitHubUrl(rel.ZipDownloadUrl))
                throw new InvalidOperationException("신뢰할 수 없는 다운로드 주소입니다.");

            createdTemp = Directory.CreateDirectory(Path.Combine(tempRoot, "ai-update-" + Guid.NewGuid().ToString("N")));
            var zipPath = Path.Combine(createdTemp.FullName, CliUpdateLogic.AppZipAssetName);

            var lastReported = -1;
            UpdateSingle(CliToolId.AIUsageMonitor, t => t with { LatestVersion = rel.Version, ProgressPercent = 0, ProgressLabel = "다운로드 중 0%" }, isBusy: true);
            await _downloadFile(rel.ZipDownloadUrl, zipPath, pct =>
            {
                if (pct == lastReported) return;
                lastReported = pct;
                UpdateSingle(CliToolId.AIUsageMonitor, t => t with { ProgressPercent = pct, ProgressLabel = $"다운로드 중 {pct}%" }, isBusy: true);
            }, ct).ConfigureAwait(false);

            UpdateSingle(CliToolId.AIUsageMonitor, t => t with { ProgressPercent = 100, ProgressLabel = "SHA-256 검증 중…" }, isBusy: true);
            newPath = $"{exePath}.new.{Guid.NewGuid():N}";
            byte[]? notices;
            await using (var zip = await OpenVerifiedZipAsync(zipPath, expectedSha, ct).ConfigureAwait(false))
                notices = await ExtractNewExeAsync(zip, newPath, MaxAppExeBytes, ct).ConfigureAwait(false);
            VerifyPeVersion(newPath, rel.Version);

            ct.ThrowIfCancellationRequested();
            UpdateSingle(CliToolId.AIUsageMonitor, t => t with { ProgressPercent = 100, ProgressLabel = "교체 후 재시작 중…" }, isBusy: true);
            var restarted = SwapExeAndRestart(exePath, newPath);
            UpdateNotices(exePath, notices);

            Log.Info($"AIUsageMonitor 자체 업데이트 완료: {item.InstalledVersion} → {rel.Version} ({(restarted ? "재시작 요청" : "종료 중이라 재시작 안 함")})");
            return (item with
            {
                InstalledVersion = rel.Version,
                Status = CliUpdateStatus.Updated,
                Detail = null,
                ProgressPercent = null,
                ProgressLabel = null,
            }, restarted);
        }
        catch (Exception ex)
        {
            var cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
            if (cancelled) Log.Info("앱 종료로 자체 업데이트를 취소했습니다.");
            else Log.Warn($"AIUsageMonitor 자체 업데이트 실패: {ex.Message}");
            return (item with
            {
                Status = CliUpdateStatus.Failed,
                Detail = cancelled ? "앱 종료로 업데이트를 취소했습니다." : ShortError(ex.Message),
                ProgressPercent = null,
                ProgressLabel = null,
            }, false);
        }
        finally
        {
            // 복구까지 실패해 실행 파일이 비어 있다면, 검증을 마친 새 파일이라도 남겨 둔다.
            if (newPath != null && File.Exists(exePath)) TryDeletePendingExe(newPath);
            CleanupTempDir(createdTemp, tempRoot);
        }
    }

    async Task<AppReleaseLookup> FetchAppReleaseCoreAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, GitHubLatestReleaseApi);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new AppReleaseLookup(null, null, NotFound: true);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!CliUpdateLogic.TryParseGitHubRelease(json, out var rel) || rel == null)
            throw new InvalidOperationException("GitHub 릴리스 정보를 해석할 수 없습니다.");
        if (rel.Version <= _currentAppVersion())
            return new AppReleaseLookup(rel, null, NotFound: false); // 받을 것이 없으면 해시도 필요 없다

        string? sumsHash = null;
        if (!string.IsNullOrEmpty(rel.Sha256AssetUrl))
        {
            using var shaResp = await _http.GetAsync(rel.Sha256AssetUrl, ct).ConfigureAwait(false);
            EnsureTrustedFinalUrl(shaResp);
            shaResp.EnsureSuccessStatusCode();
            var shaText = await shaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!CliUpdateLogic.TryParseSha256Sums(shaText, CliUpdateLogic.AppZipAssetName, out sumsHash))
                throw new InvalidOperationException("SHA256SUMS.txt에서 ZIP 해시를 찾지 못했습니다.");
        }
        if (!CliUpdateLogic.TryResolveExpectedSha256(rel.InlineSha256, sumsHash, out var expected))
            throw new InvalidOperationException("GitHub digest와 SHA256SUMS.txt의 SHA-256이 서로 다릅니다.");
        return new AppReleaseLookup(rel, expected, NotFound: false);
    }

    static void EnsureTrustedFinalUrl(HttpResponseMessage resp)
    {
        if (!CliUpdateLogic.IsTrustedGitHubUrl(resp.RequestMessage?.RequestUri?.AbsoluteUri))
            throw new InvalidOperationException("리다이렉트된 다운로드 주소가 신뢰할 수 없습니다.");
    }

    /// <summary>전체 제한 시간과 무응답 제한 시간을 함께 걸어 내려받는다. 본문 전송이 멈춰도 끝없이 기다리지 않는다.</summary>
    internal async Task DownloadFileCoreAsync(string url, string destinationPath, Action<int> onProgress, CancellationToken ct)
    {
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(_downloadTimeout);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        try
        {
            idle.CancelAfter(_downloadIdleTimeout);
            using var resp = await _downloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
            EnsureTrustedFinalUrl(resp);
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength;
            if (total is > MaxAppZipBytes)
                throw new InvalidOperationException("다운로드 파일 크기가 허용 한도를 초과했습니다.");

            await using var src = await resp.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buf = new byte[81920];
            long readTotal = 0;
            while (true)
            {
                idle.CancelAfter(_downloadIdleTimeout); // 읽을 때마다 무응답 시간을 다시 잰다
                var n = await src.ReadAsync(buf, idle.Token).ConfigureAwait(false);
                if (n == 0) break;
                readTotal += n;
                if (readTotal > MaxAppZipBytes)
                    throw new InvalidOperationException("다운로드 파일 크기가 허용 한도를 초과했습니다.");
                await dst.WriteAsync(buf.AsMemory(0, n), overall.Token).ConfigureAwait(false);
                if (total is > 0)
                    onProgress((int)Math.Clamp(readTotal * 100 / total.Value, 0, 99));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(overall.IsCancellationRequested
                ? "다운로드 제한 시간을 초과했습니다. 다시 시도해 주세요."
                : "다운로드 응답이 멈춰 중단했습니다. 다시 시도해 주세요.");
        }
    }

    /// <summary>ZIP을 쓰기·삭제 공유 없이 한 번만 열어 해시를 확인하고, 같은 핸들을 처음으로 되감아 돌려준다.</summary>
    internal static async Task<FileStream> OpenVerifiedZipAsync(string zipPath, string expectedSha256, CancellationToken ct)
    {
        var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        try
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("다운로드 파일의 SHA-256 해시가 일치하지 않아 업데이트를 취소했습니다.");
            fs.Position = 0;
            return fs;
        }
        catch
        {
            await fs.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 검증된 ZIP 핸들에서 실행 파일을 실행 폴더의 새 파일로 바로 풀고 디스크에 기록한 뒤, 다시 읽어 내용이 같은지 확인한다.
    /// 함께 들어 있는 고지 파일 내용을 돌려준다(없으면 null).
    /// </summary>
    internal static async Task<byte[]?> ExtractNewExeAsync(FileStream zip, string newExePath, long maxExeBytes, CancellationToken ct)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var exes = archive.Entries.Where(e => string.Equals(e.FullName, CliUpdateLogic.AppExeName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exes.Count != 1)
            throw new InvalidOperationException("ZIP 패키지에서 AIUsageMonitor.exe를 찾지 못했습니다.");

        byte[] written;
        await using (var dst = new FileStream(newExePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            written = await CopyEntryAsync(exes[0], dst, maxExeBytes, ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
            dst.Flush(flushToDisk: true);
        }
        await using (var check = new FileStream(newExePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        {
            var onDisk = await SHA256.HashDataAsync(check, ct).ConfigureAwait(false);
            if (!written.AsSpan().SequenceEqual(onDisk))
                throw new IOException("새 실행 파일이 디스크에 올바르게 기록되지 않았습니다.");
        }

        var noticesEntry = archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, NoticesFileName, StringComparison.OrdinalIgnoreCase));
        if (noticesEntry == null || noticesEntry.Length > MaxNoticesBytes) return null;
        using var ms = new MemoryStream();
        await CopyEntryAsync(noticesEntry, ms, MaxNoticesBytes, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>항목을 복사하고 SHA-256을 돌려준다. 헤더의 크기 표기와 실제로 풀린 크기 모두에 한도를 적용한다.</summary>
    static async Task<byte[]> CopyEntryAsync(ZipArchiveEntry entry, Stream dst, long maxBytes, CancellationToken ct)
    {
        const string tooLarge = "압축을 푼 파일 크기가 허용 한도를 초과했습니다.";
        if (entry.Length > maxBytes) throw new InvalidOperationException(tooLarge);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var src = entry.Open();
        var buf = new byte[81920];
        long total = 0;
        int n;
        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > maxBytes) throw new InvalidOperationException(tooLarge);
            hash.AppendData(buf, 0, n);
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>
    /// 실행 파일의 PE 버전이 목표 릴리스와 정확히 같은지 확인한다.
    /// FileVersion 문자열은 "1.5.0.0"처럼 네 자리이므로 문자열 대신 숫자 필드를 비교한다.
    /// </summary>
    internal static void VerifyPeVersion(string path, CliSemVer expectedVersion)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (string.IsNullOrEmpty(info.FileVersion))
            throw new InvalidOperationException("새 실행 파일의 버전 정보를 읽을 수 없습니다.");
        var actual = new CliSemVer(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        if (actual != expectedVersion)
            throw new InvalidOperationException($"새 실행 파일 버전({actual})이 릴리스 버전({expectedVersion})과 다릅니다.");
    }

    /// <summary>
    /// 같은 폴더 안에서 이름만 두 번 바꿔(exe → old, new → exe) 교체하고 새 버전을 실행한다. 어느 단계든 실패하면 이전 파일로 되돌린다.
    /// 앱 종료가 먼저 요청되었으면 교체만 마치고 실행하지 않는다(false 반환).
    /// </summary>
    bool SwapExeAndRestart(string exePath, string newPath)
    {
        var backupPath = $"{exePath}.old.{Environment.ProcessId}.{Guid.NewGuid():N}";
        // 실행 중인 exe도 같은 볼륨 안에서는 이름을 바꿀 수 있다(상태줄 브리지가 찰나 실행 중일 수 있어 짧게 재시도).
        MoveWithRetry(exePath, backupPath, attempts: 6, delayMs: 250);

        var newInPlace = false;
        try
        {
            MoveWithRetry(newPath, exePath, attempts: 4, delayMs: 100);
            newInPlace = true;
            return LaunchNewVersion(exePath);
        }
        catch (Exception ex)
        {
            Log.Warn($"실행 파일 교체 실패, 이전 버전으로 되돌립니다: {ex.Message}");
            RollbackSwap(exePath, backupPath, newPath, newInPlace, ex);
            throw;
        }
    }

    void RollbackSwap(string exePath, string backupPath, string newPath, bool newInPlace, Exception cause)
    {
        try
        {
            if (newInPlace) MoveWithRetry(exePath, newPath, attempts: 6, delayMs: 250);
            try { MoveWithRetry(backupPath, exePath, attempts: 6, delayMs: 250); }
            catch when (newInPlace)
            {
                // 실행 파일이 아예 없는 것보다는 검증을 마친 새 파일이 있는 편이 낫다.
                try { _moveFile(newPath, exePath); }
                catch (Exception ex) { Log.Error("새 실행 파일 재배치 실패", ex); }
                throw;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"자체 업데이트 복구 실패 (백업: {backupPath})", ex);
            throw new InvalidOperationException(File.Exists(exePath)
                ? $"업데이트와 이전 버전 복구에 모두 실패했습니다. 다운로드 페이지에서 다시 받아 주세요. ({cause.Message})"
                : $"업데이트와 복구에 모두 실패했습니다. 실행 폴더의 {Path.GetFileName(backupPath)} 이름을 {CliUpdateLogic.AppExeName}로 바꿔 주세요.", ex);
        }
    }

    void MoveWithRetry(string from, string to, int attempts, int delayMs)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { _moveFile(from, to); return; }
            catch (Exception ex) when (attempt < attempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    bool LaunchNewVersion(string exePath)
    {
        if (Interlocked.CompareExchange(ref _launchState, LaunchCommitted, LaunchIdle) != LaunchIdle) return false;
        try
        {
            var started = _startProcess(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath),
                Arguments = $"--wait-pid {Environment.ProcessId}",
            });
            if (!started) throw new IOException("프로세스가 시작되지 않았습니다.");
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _launchState, _disposed ? LaunchBlocked : LaunchIdle);
            throw new InvalidOperationException($"새 버전을 실행하지 못해 업데이트를 취소했습니다: {ex.Message}", ex);
        }
        _restarting = true;
        return true;
    }

    static bool StartProcessCore(ProcessStartInfo psi)
    {
        using var proc = Process.Start(psi);
        return proc != null;
    }

    static void UpdateNotices(string exePath, byte[]? notices)
    {
        if (notices == null) return;
        try
        {
            var target = Path.Combine(Path.GetDirectoryName(exePath)!, NoticesFileName);
            if (File.Exists(target)) File.WriteAllBytes(target, notices);
        }
        catch (Exception ex) { Log.Warn($"고지 파일 갱신 실패: {ex.GetType().Name}"); }
    }

    static void TryDeletePendingExe(string path)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try { File.Delete(path); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2) Log.Warn($"임시 실행 파일 정리 실패: {ex.GetType().Name}");
                else Thread.Sleep(100);
            }
        }
    }

    /// <summary>
    /// 이전 자체 업데이트가 남긴 백업(.old)과 중단된 임시 파일(.new)을 지운다.
    /// 새 버전이 정상 시작된 뒤에만 호출해야 한다. 그 전에 지우면 시작 실패 시 되돌릴 파일이 없다.
    /// </summary>
    internal static void CleanupSelfUpdateLeftovers(string? exePath)
    {
        try
        {
            if (!string.Equals(Path.GetFileName(exePath), CliUpdateLogic.AppExeName, StringComparison.OrdinalIgnoreCase)) return;
            var pendingCutoff = DateTime.UtcNow - StaleTempAge;
            foreach (var info in new DirectoryInfo(Path.GetDirectoryName(exePath)!).EnumerateFiles(CliUpdateLogic.AppExeName + ".*"))
            {
                try
                {
                    var removable = CliUpdateLogic.IsRemovableBackupFile(CliToolId.AIUsageMonitor, info.Name) ||
                                    (CliUpdateLogic.IsPendingAppFile(info.Name) && info.LastWriteTimeUtc < pendingCutoff);
                    if (!removable || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    info.Delete();
                }
                catch (Exception ex) { Log.Warn($"이전 업데이트 파일 정리 실패 ({info.Name}): {ex.GetType().Name}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"이전 업데이트 파일 정리 실패: {ex.GetType().Name}"); }
    }


    static bool IsSingleFileAppExe(string exePath)
    {
        if (!string.Equals(Path.GetFileName(exePath), "AIUsageMonitor.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        var dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir)) return false;
        // 개발 빌드(bin\Debug, bin\Release)에는 AIUsageMonitor.dll이 함께 존재하므로 단일 파일 배포본으로 보지 않는다.
        return !File.Exists(Path.Combine(dir, "AIUsageMonitor.dll"));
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
            else if (!_canWriteDir(detected.NpmPrefix))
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

    async Task<CliToolState> ExecuteCliUpgradeAsync(CliToolState item)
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

            if (CliUpdateLogic.ToProvider(tool) is ProviderId pid)
                suspension = await _suspendProvider(pid, CancellationToken.None).ConfigureAwait(false);
            createdTemp = Directory.CreateDirectory(tempPath);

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
            TryKillTree(proc);
            return new ProcessRunResult(-1, (stdoutBuf.Snapshot() + " " + stderrBuf.Snapshot()).Trim(), TimedOut: true);
        }
        catch
        {
            TryKillTree(proc);
            throw;
        }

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
        Interlocked.CompareExchange(ref _launchState, LaunchBlocked, LaunchIdle);
        try { _lifetimeCts.Cancel(); } catch { }
        _http.Dispose();
        _downloadHttp.Dispose();
    }
}
