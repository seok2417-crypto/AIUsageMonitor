using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;

namespace AIUsageMonitor.Services;

public sealed class AntigravityCollector : IUsageCollector
{
    static readonly Version MinimumVersion = new(1, 1, 11);
    const SourceKind Source = SourceKind.AntigravityCli;
    /// <summary>활동 신호를 내보내는 최소 간격. 대화 중 기록 파일은 초 단위로 바뀌므로 신호를 묶어 모니터의 지연 타이머가 계속 밀리지 않게 한다.</summary>
    internal static readonly TimeSpan ActivitySignalGap = TimeSpan.FromSeconds(10);
    /// <summary>자기 조회가 끝난 뒤 지연 도착하는 파일 변경 이벤트를 무시하는 유예 시간.</summary>
    internal static readonly TimeSpan SelfActivityGrace = TimeSpan.FromSeconds(5);
    static readonly TimeSpan RateLimitRetry = TimeSpan.FromMinutes(5);

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly object _watchLock = new();
    readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    readonly string? _orcaSessionsRoot;
    readonly Func<DateTimeOffset> _now;
    readonly IReadOnlyList<string> _activityDirs;
    readonly Func<CancellationToken, Task<CollectResult>>? _collectOverride;
    (string path, DateTime stamp, bool supported)? _capability;
    int _collecting;
    long _suppressActivityUntilTicks;
    long _lastSignalTicks;
    volatile bool _disposed;

    public AntigravityCollector() : this(null, null, orcaSessionsRoot: AppPaths.OrcaAgySessions) { }

    internal AntigravityCollector(IReadOnlyList<string>? activityDirs, Func<DateTimeOffset>? now,
        Func<CancellationToken, Task<CollectResult>>? collectOverride = null, string? orcaSessionsRoot = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _orcaSessionsRoot = orcaSessionsRoot;
        _activityDirs = activityDirs ?? Array.ConvertAll(AppPaths.AntigravityHomes, home => Path.Combine(home, "conversations"));
        _collectOverride = collectOverride;
    }

    public ProviderId Provider => ProviderId.Antigravity;
    public bool SupportsPolling => true;

    /// <summary>
    /// Antigravity(CLI·IDE·Orca)에서 대화가 진행되면(conversations 폴더의 대화 파일 변경) 발생한다. 한도 사용량은 대화할 때만
    /// 바뀌므로 이 신호로 다음 확인을 앞당긴다. 자기 조회(<c>agy --print /usage</c>)도 대화 파일을 건드릴 수 있어
    /// 조회 진행 중과 종료 후 <see cref="SelfActivityGrace"/> 동안 들어온 파일 이벤트는 무시한다.
    /// </summary>
    public event EventHandler? DataMayHaveChanged;

    public async Task<CollectResult> CollectAsync(CancellationToken ct)
    {
        EnsureActivityWatchers();
        // 모니터가 이미 한 번에 하나만 실행하지만, 시간 초과 직후 재시도 등으로 agy가 겹쳐 뜨지 않도록 수집기에서도 막는다.
        await _gate.WaitAsync(ct);
        Interlocked.Exchange(ref _collecting, 1);
        try { return await (_collectOverride != null ? _collectOverride(ct) : CollectCoreAsync(ct)); }
        finally
        {
            // 조회 종료 직후 지연 도착하는 FSW 이벤트도 무시하도록 유예 시각을 먼저 기록한 뒤 진행 플래그를 내린다.
            Interlocked.Exchange(ref _suppressActivityUntilTicks, _now().UtcTicks + SelfActivityGrace.Ticks);
            Interlocked.Exchange(ref _collecting, 0);
            _gate.Release();
        }
    }

    async Task<CollectResult> CollectCoreAsync(CancellationToken ct)
    {
        var exe = FindExecutable();
        if (exe == null)
            return CollectResult.Fail(CollectErrorKind.NotInstalled, "Antigravity CLI(agy)를 설치하고 터미널에서 로그인해 주세요.", Source);

        try
        {
            var stamp = File.GetLastWriteTimeUtc(exe);
            if (_capability is not { } known || known.path != exe || known.stamp != stamp)
            {
                var version = await RunAsync(exe, ct, "--version");
                if (version.code != 0) return CollectResult.Fail(CollectErrorKind.Other, "Antigravity CLI 버전을 확인할 수 없습니다.", Source);
                _capability = (exe, stamp, SupportsUsage(version.output));
            }
            if (!_capability.Value.supported)
                return CollectResult.Fail(CollectErrorKind.Unsupported, "Antigravity CLI 1.1.11 이상으로 업데이트해 주세요.", Source);

            // Older versions can pass an unsupported slash command to the model as a prompt.
            var result = await RunAsync(exe, ct, "--print", "/usage", "--output-format", "json");
            return Interpret(result.code, result.output, result.error, _now());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return CollectResult.Fail(CollectErrorKind.Other, "Antigravity CLI를 실행할 수 없습니다.", Source);
        }
    }

    internal static CollectResult Interpret(int code, string output, string error, DateTimeOffset now)
    {
        var diagnostics = error + "\n" + output;
        if (code == 0)
        {
            var parsed = AntigravityQuotaParser.Parse(output, now);
            if (parsed.Error != CollectErrorKind.FormatChanged) return parsed;
        }
        if (Regex.IsMatch(diagnostics, @"authentication required|not (?:authenticated|logged in)|sign[ -]in (?:required|to continue)|login required|log in to continue|please (?:log|sign) in", RegexOptions.IgnoreCase))
            return CollectResult.Fail(CollectErrorKind.AuthRequired, "터미널에서 agy를 실행해 Antigravity에 로그인해 주세요.", Source);
        // 서버가 조회를 제한하면 짧은 주기로 다시 두드리지 않는다.
        if (Regex.IsMatch(diagnostics, @"\b429\b|too many requests|rate[ -]?limit(?:ed)?|resource[ _]exhausted", RegexOptions.IgnoreCase))
            return CollectResult.Fail(CollectErrorKind.RateLimited, "Antigravity 조회가 잠시 제한되어 나중에 다시 확인합니다.", Source, retryAfter: RateLimitRetry);
        return code == 0
            ? CollectResult.Fail(CollectErrorKind.FormatChanged, "Antigravity CLI의 사용량 응답을 읽을 수 없습니다.", Source)
            : CollectResult.Fail(CollectErrorKind.Other, "Antigravity CLI에서 사용량을 확인하지 못했습니다.", Source);
    }

    internal static bool SupportsUsage(string output)
    {
        var match = Regex.Match(output, @"(?im)^\s*(?:Antigravity(?: CLI)?(?: version)?[ \t]+|agy(?: version)?[ \t]+)?v?(\d+\.\d+\.\d+)(-[\w.-]+)?(?:\+[\w.-]+)?\s*$");
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) &&
            (version > MinimumVersion || (version == MinimumVersion && !match.Groups[2].Success));
    }

    /// <summary>
    /// 대화 파일 변경 감시. 폴더가 아직 없으면(설치 전) 다음 조회 때 다시 시도한다. 하위 폴더는 보지 않는다.
    /// </summary>
    internal void EnsureActivityWatchers()
    {
        lock (_watchLock)
        {
            if (_disposed) return;
            var dirs = new HashSet<string>(_activityDirs, StringComparer.OrdinalIgnoreCase);
            if (_orcaSessionsRoot is not null && Directory.Exists(_orcaSessionsRoot))
            {
                try
                {
                    var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
                    if (!File.GetAttributes(_orcaSessionsRoot).HasFlag(FileAttributes.ReparsePoint))
                        foreach (var session in Directory.EnumerateDirectories(_orcaSessionsRoot, "*", options))
                            dirs.Add(Path.Combine(session, "conversations"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"Orca 세션 폴더 확인 실패: {ex.GetType().Name}");
                }
            }
            foreach (var dir in new List<string>(_watchers.Keys))
            {
                if (dirs.Contains(dir) && Directory.Exists(dir) && _watchers[dir].EnableRaisingEvents) continue;
                _watchers[dir].Dispose();
                _watchers.Remove(dir);
            }
            foreach (var dir in dirs)
            {
                if (_watchers.ContainsKey(dir) || !Directory.Exists(dir)) continue;
                try
                {
                    if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) continue;
                    var watcher = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    };
                    watcher.Changed += OnActivity;
                    watcher.Created += OnActivity;
                    watcher.Renamed += OnActivity;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(dir, watcher);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"Antigravity 대화 폴더 감시 실패: {ex.GetType().Name}");
                }
            }
        }
    }

    void OnActivity(object sender, FileSystemEventArgs e)
    {
        if (IsConversationFile(e.Name)) SignalActivity();
    }

    /// <summary>대화 기록 파일(CLI의 SQLite .db/.db-wal, IDE의 .pb)인지 확인한다. 읽기 시 갱신되는 .db-shm 등은 무시한다.</summary>
    internal static bool IsConversationFile(string? name) =>
        name != null && (name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".pb", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 활동 신호를 <see cref="ActivitySignalGap"/>에 한 번만 내보낸다. 자기 조회 중이거나 종료 유예
    /// (<see cref="SelfActivityGrace"/>) 안이면 무시한다. 실제로 내보냈으면 true.
    /// </summary>
    internal bool SignalActivity()
    {
        if (_disposed) return false;
        var now = _now().UtcTicks;
        if (Volatile.Read(ref _collecting) != 0 || now < Interlocked.Read(ref _suppressActivityUntilTicks))
            return false;
        var last = Interlocked.Read(ref _lastSignalTicks);
        if (now - last < ActivitySignalGap.Ticks || Interlocked.CompareExchange(ref _lastSignalTicks, now, last) != last) return false;
        DataMayHaveChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal static string? FindExecutable()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(dir.Trim().Trim('"'), "agy.exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        if (File.Exists(local)) return local;
        var bundled = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "bin", "agy.exe");
        return File.Exists(bundled) ? bundled : null;
    }

    static async Task<(int code, string output, string error)> RunAsync(string exe, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = AppPaths.DataDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // agy는 실행될 때마다(15분 간격) 백그라운드 업데이트 확인 프로세스를 콘솔 없이 띄우고, 그 프로세스가 다시
        // `agy --version`을 창 숨김 없이 실행한다. 그래서 Windows Terminal 창이 잠깐 번쩍인다. 조회용 실행에서는
        // 업데이트 확인을 끈다. 업데이트는 사용자가 직접 agy를 쓸 때 그대로 이뤄진다.
        // 값은 "true"여야 한다("1"은 무시됨, agy 1.5.21에서 확인).
        start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var proc = Process.Start(start) ?? throw new IOException("Antigravity CLI did not start.");
        proc.StandardInput.Close();
        var output = proc.StandardOutput.ReadToEndAsync(ct);
        var error = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_watchLock)
        {
            _disposed = true;
            foreach (var watcher in _watchers.Values)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            _watchers.Clear();
        }
        return ValueTask.CompletedTask;
    }
}
