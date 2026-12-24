using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;
using AIUsageMonitor.Views;

namespace AIUsageMonitor.Tests;

public sealed class CliUpdateTests
{
    [Theory]
    [InlineData("codex-cli 0.179.0\r\n", 0, 179, 0, null)]
    [InlineData("2.1.357 (Claude Code)\n", 2, 1, 357, null)]
    [InlineData("agy 1.6.3", 1, 6, 3, null)]
    [InlineData("agy version 1.6.3", 1, 6, 3, null)]
    [InlineData("v1.2.3-beta.10+build.45 extra", 1, 2, 3, "beta.10")]
    public void Parses_installed_version_outputs(string raw, int major, int minor, int patch, string? pre)
    {
        Assert.True(CliUpdateLogic.TryParseInstalledVersion(raw, out var ver));
        Assert.Equal(new CliSemVer(major, minor, patch, pre), ver);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a version")]
    [InlineData("codex-cli 0.179")]
    public void Rejects_invalid_installed_version_outputs(string raw)
    {
        Assert.False(CliUpdateLogic.TryParseInstalledVersion(raw, out _));
    }

    [Fact]
    public void SemVer_comparison_handles_stable_and_prerelease_order()
    {
        Assert.True(new CliSemVer(2, 1, 357) > new CliSemVer(2, 1, 352));
        Assert.True(new CliSemVer(0, 179, 0) < new CliSemVer(0, 180, 0));
        Assert.True(new CliSemVer(1, 2, 3, "beta.1") < new CliSemVer(1, 2, 3));
        Assert.True(new CliSemVer(1, 2, 3, "beta.2") < new CliSemVer(1, 2, 3, "beta.10"));
        Assert.Equal(0, new CliSemVer(1, 6, 3).CompareTo(new CliSemVer(1, 6, 3)));
    }

    [Theory]
    [InlineData(CliToolId.Codex, "{\"version\":\"0.180.0\"}", true, "0.180.0")]
    [InlineData(CliToolId.ClaudeCode, "2.1.352\n", true, "2.1.352")]
    [InlineData(CliToolId.Antigravity, "{\"version\":\"1.6.3\",\"url\":\"https://example.com\"}", true, "1.6.3")]
    [InlineData(CliToolId.Codex, "{\"version\":\"0.180.0-alpha.1\"}", false, null)]
    [InlineData(CliToolId.ClaudeCode, "<html>error</html>", false, null)]
    [InlineData(CliToolId.Antigravity, "not json", false, null)]
    public void Parses_official_release_manifests_strictly(CliToolId tool, string body, bool ok, string? expected)
    {
        Assert.Equal(ok, CliUpdateLogic.TryParseReleaseResponse(tool, body, out var ver));
        Assert.Equal(expected, ver?.ToString());
    }

    [Fact]
    public void Evaluates_status_for_upgrade_keep_higher_and_manual()
    {
        Assert.Equal(CliUpdateStatus.Available, CliUpdateLogic.EvaluateStatus(new(0, 179, 0), new(0, 180, 0), canAutoUpgrade: true));
        Assert.Equal(CliUpdateStatus.ManualOnly, CliUpdateLogic.EvaluateStatus(new(0, 179, 0), new(0, 180, 0), canAutoUpgrade: false));
        Assert.Equal(CliUpdateStatus.HigherInstalled, CliUpdateLogic.EvaluateStatus(new(2, 1, 357), new(2, 1, 352), canAutoUpgrade: true));
        Assert.Equal(CliUpdateStatus.UpToDate, CliUpdateLogic.EvaluateStatus(new(1, 6, 3), new(1, 6, 3), canAutoUpgrade: true));
    }

    [Theory]
    [InlineData(CliToolId.ClaudeCode, "claude.exe.old.1797338891976.19656", true)]
    [InlineData(CliToolId.ClaudeCode, "claude.exe", false)]
    [InlineData(CliToolId.Antigravity, "agy.exe.1797338891.old", true)]
    [InlineData(CliToolId.Antigravity, "claude.exe.old.1.2", false)]
    [InlineData(CliToolId.Codex, "codex.exe.1.old", false)]
    public void Matches_only_expected_backup_filenames(CliToolId tool, string fileName, bool expected)
    {
        Assert.Equal(expected, CliUpdateLogic.IsRemovableBackupFile(tool, fileName));
    }

    [Fact]
    public void Summarizes_statuses_with_manual_separated_from_available()
    {
        var summary = CliUpdateLogic.Summarize(
        [
            CliUpdateStatus.Available,
            CliUpdateStatus.ManualOnly,
            CliUpdateStatus.HigherInstalled,
            CliUpdateStatus.UpToDate,
            CliUpdateStatus.Updated,
            CliUpdateStatus.Missing,
            CliUpdateStatus.Failed,
            CliUpdateStatus.NoRelease,
        ]);
        Assert.Equal(new CliUpdateSummary(Done: 1, UpToDate: 1, Higher: 1, Available: 1, Manual: 1, Missing: 1, Failed: 1, NoRelease: 1), summary);
    }

    [Fact]
    public void Row_viewmodel_hides_button_when_admin_or_not_upgradeable_and_shows_retry_on_failure()
    {
        var row = new CliUpdateRowViewModel(CliToolId.Codex, first: true);
        var available = new CliToolState
        {
            Tool = CliToolId.Codex,
            InstalledVersion = new(0, 179, 0),
            LatestVersion = new(0, 180, 0),
            Status = CliUpdateStatus.Available,
            CanAutoUpgrade = true,
        };

        row.Apply(available, isAdmin: false, isBusy: false);
        Assert.True(row.CanClickUpdate);
        Assert.True(row.IsButtonEnabled);
        Assert.False(row.CanRetry);
        Assert.Equal("→", row.SeparatorText);
        Assert.True(row.HighlightLatest);

        row.Apply(available, isAdmin: false, isBusy: true);
        Assert.True(row.CanClickUpdate);
        Assert.False(row.IsButtonEnabled);

        row.Apply(available, isAdmin: true, isBusy: false);
        Assert.False(row.CanClickUpdate);

        row.Apply(available with { Status = CliUpdateStatus.Failed, Detail = "타임아웃" }, isAdmin: false, isBusy: false);
        Assert.False(row.CanClickUpdate);
        Assert.True(row.CanRetry);
        Assert.True(row.IsRetryEnabled);
        Assert.True(row.IsError);
    }

    [Fact]
    public async Task Preparation_exception_recovers_row_from_updating_to_failed()
    {
        // M2: 업데이트 사전 준비(예: exe 해시 계산 중 IOException)에서 예외가 나도 Updating에 멈추지 않고 Failed로 복구된다.
        var tempDir = Directory.CreateTempSubdirectory("aum-m2-");
        try
        {
            var fakeExe = Path.Combine(tempDir.FullName, "agy.exe");
            File.WriteAllText(fakeExe, "bin");
            using var updater = new CliUpdaterService(
                detectInstall: t => t == CliToolId.Antigravity ? new DetectedCliInstall(fakeExe, true) : new DetectedCliInstall(null, false),
                readVersion: (_, _, _) => Task.FromResult(new CliSemVer(1, 6, 2)),
                fetchLatest: (_, _) => Task.FromResult(new CliSemVer(1, 6, 3)),
                runUpgrade: (_, _, _) => Task.FromResult(new ProcessRunResult(0, "", false)),
                hashFile: (_, _) => throw new IOException("file locked by antivirus"));

            var checkedSnap = await updater.CheckAllAsync();
            Assert.Equal(CliUpdateStatus.Available, checkedSnap.Tools.Single(t => t.Tool == CliToolId.Antigravity).Status);

            var after = await updater.UpgradeOneAsync(CliToolId.Antigravity);
            Assert.False(after.IsBusy);
            var ag = after.Tools.Single(t => t.Tool == CliToolId.Antigravity);
            Assert.Equal(CliUpdateStatus.Failed, ag.Status);
            Assert.Contains("file locked", ag.Detail);
        }
        finally { tempDir.Delete(true); }
    }

    [Fact]
    public async Task Upgrade_succeeds_when_reverified_version_reaches_latest_even_if_exit_code_nonzero()
    {
        // M4: 업그레이드 프로세스가 비정상 종료 코드나 출력 지연을 남겨도 실제 --version 재검증이 최신이면 성공으로 판정한다.
        var installed = new CliSemVer(1, 6, 2);
        using var updater = new CliUpdaterService(
            detectInstall: t => t == CliToolId.Antigravity ? new DetectedCliInstall(@"C:\fake\agy.exe", true) : new DetectedCliInstall(null, false),
            readVersion: (_, _, _) => Task.FromResult(installed),
            fetchLatest: (_, _) => Task.FromResult(new CliSemVer(1, 6, 3)),
            runUpgrade: (_, _, _) =>
            {
                installed = new CliSemVer(1, 6, 3);
                return Task.FromResult(new ProcessRunResult(1, "child held pipe", false));
            });

        await updater.CheckAllAsync();
        var after = await updater.UpgradeOneAsync(CliToolId.Antigravity);
        var ag = after.Tools.Single(t => t.Tool == CliToolId.Antigravity);
        Assert.Equal(CliUpdateStatus.Updated, ag.Status);
        Assert.Equal(new CliSemVer(1, 6, 3), ag.InstalledVersion);
        Assert.Equal(0, after.BadgeCount);
    }

    [Fact]
    public async Task ShutdownAsync_waits_for_active_upgrade_to_finish()
    {
        // H1: 업데이트 진행 중 앱 종료 요청 시 즉시 중단하지 않고 진행 중인 업데이트가 끝날 때까지 기다린다.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installed = new CliSemVer(0, 179, 0);
        using var updater = new CliUpdaterService(
            detectInstall: t => t == CliToolId.Codex ? new DetectedCliInstall(@"C:\fake\codex.cmd", true, NpmPrefix: @"C:\fake") : new DetectedCliInstall(null, false),
            readVersion: (_, _, _) => Task.FromResult(installed),
            fetchLatest: (_, _) => Task.FromResult(new CliSemVer(0, 180, 0)),
            runUpgrade: async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                installed = new CliSemVer(0, 180, 0);
                return new ProcessRunResult(0, "ok", false);
            });

        await updater.CheckAllAsync();
        var upgradeTask = updater.UpgradeOneAsync(CliToolId.Codex);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(updater.IsUpgrading);

        var shutdownTask = updater.ShutdownAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(80);
        Assert.False(shutdownTask.IsCompleted);

        release.SetResult();
        await shutdownTask.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await upgradeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CliUpdateStatus.Updated, result.Tools.Single(t => t.Tool == CliToolId.Codex).Status);
        Assert.False(updater.IsUpgrading);
    }

    [Fact]
    public async Task Badge_excludes_manual_only_and_preserves_installed_version_on_release_error()
    {
        // M7 & M8: 수동 업데이트는 배지에서 제외되고, 최신 버전 조회 실패 시에도 설치 버전은 유지된다.
        using var updater = new CliUpdaterService(
            detectInstall: t => t switch
            {
                CliToolId.Codex => new DetectedCliInstall(@"C:\apps\codex.exe", false, ManualReason: "수동"),
                CliToolId.ClaudeCode => new DetectedCliInstall(@"C:\fake\claude.exe", true),
                CliToolId.Antigravity => new DetectedCliInstall(@"C:\fake\agy.exe", true),
                _ => new DetectedCliInstall(null, false),
            },
            readVersion: (t, _, _) => Task.FromResult(t switch
            {
                CliToolId.Codex => new CliSemVer(0, 179, 0),
                CliToolId.ClaudeCode => new CliSemVer(2, 1, 350),
                _ => new CliSemVer(1, 6, 2),
            }),
            fetchLatest: (t, _) => t == CliToolId.ClaudeCode
                ? Task.FromException<CliSemVer>(new TimeoutException("network timeout"))
                : Task.FromResult(t == CliToolId.Codex ? new CliSemVer(0, 180, 0) : new CliSemVer(1, 6, 3)),
            runUpgrade: (_, _, _) => Task.FromResult(new ProcessRunResult(0, "", false)));

        var snap = await updater.CheckAllAsync();
        Assert.Equal(1, snap.BadgeCount); // Antigravity만 자동 가능, Codex(ManualOnly)는 제외
        Assert.Equal(CliUpdateStatus.ManualOnly, snap.Tools.Single(t => t.Tool == CliToolId.Codex).Status);
        var claude = snap.Tools.Single(t => t.Tool == CliToolId.ClaudeCode);
        Assert.Equal(CliUpdateStatus.Failed, claude.Status);
        Assert.Equal(new CliSemVer(2, 1, 350), claude.InstalledVersion); // 설치 버전 보존
    }

    [Fact]
    public void Path_order_prefers_earlier_codex_exe_over_later_npm_cmd_and_marks_claude_cmd_manual()
    {
        // M6: PATH 앞쪽 폴더에 codex.exe가 있으면 뒤쪽 npm codex.cmd보다 우선 감지하고, claude.cmd는 수동 업데이트로 표시한다.
        var root = Directory.CreateTempSubdirectory("aum-m6-");
        try
        {
            var dir1 = Directory.CreateDirectory(Path.Combine(root.FullName, "first")).FullName;
            var dir2 = Directory.CreateDirectory(Path.Combine(root.FullName, "npm")).FullName;
            File.WriteAllText(Path.Combine(dir1, "codex.exe"), "");
            File.WriteAllText(Path.Combine(dir2, "codex.cmd"), "");
            File.WriteAllText(Path.Combine(dir2, "claude.cmd"), "");

            var codex = CliUpdaterService.DetectCodexFromPaths([dir1, dir2], dir2);
            Assert.Equal(Path.Combine(dir1, "codex.exe"), codex.ExePath);
            Assert.False(codex.CanAutoUpgrade);

            var claude = CliUpdaterService.DetectClaudeFromPaths([dir1, dir2], Path.Combine(root.FullName, "missing"));
            Assert.Equal(Path.Combine(dir2, "claude.cmd"), claude.ExePath);
            Assert.False(claude.CanAutoUpgrade);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SuspendProviderAsync_preserves_claude_login_signal_until_resumed()
    {
        // M9: 일시 중지 중에 새 로그인이나 연장 완료 신호가 들어와도 버리지 않고 재개 시 실행한다.
        var settings = new AppSettings { ClaudeDirectQuery = true, ShowClaude = true };
        var login = ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"old","expiresAt":0}}""");
        var calls = 0;
        var now = DateTimeOffset.UtcNow;
        var windows = new[] { new UsageWindow { Id = "five_hour", DisplayName = "5시간", UsedPercent = 25 } };
        var collector = new ClaudeCollector(() => settings,
            (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? CollectResult.Fail(CollectErrorKind.AuthRequired, "다시 로그인", SourceKind.ClaudeOAuthUsage)
                : CollectResult.Ok(SourceKind.ClaudeOAuthUsage, null, windows, DateTimeOffset.UtcNow)),
            _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none", SourceKind.ClaudeStatusline),
            () => DateTimeOffset.UtcNow,
            readLogin: () => Volatile.Read(ref login));
        await using var monitor = new UsageMonitor([collector], () => settings, persist: false);

        Assert.True(monitor.RefreshAll(manual: false));
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            while (monitor.Get(ProviderId.Claude).NextRetryUtc is null) await Task.Delay(20, limit.Token);
        Assert.Equal(1, Volatile.Read(ref calls));

        await using (await monitor.SuspendProviderAsync(ProviderId.Claude))
        {
            Volatile.Write(ref login, ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"new"}}"""));
            // 중지 중에는 RefreshAll이 CheckForNewLogin()을 소비하거나 수집을 시작하지 않아야 한다.
            Assert.False(monitor.RefreshAll(manual: false));
            Assert.Equal(1, Volatile.Read(ref calls));
        }

        // 재개 시 새 로그인 신호가 보존되어 바로 2번째 조회가 실행된다.
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            while (Volatile.Read(ref calls) < 2) await Task.Delay(20, limit.Token);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task SuspendProviderAsync_blocks_refresh_until_disposed()
    {
        var calls = 0;
        var collector = new CountingCollector(ProviderId.Codex, () =>
        {
            Interlocked.Increment(ref calls);
            return CollectResult.Ok(SourceKind.CodexAppServer, null,
                [new UsageWindow { Id = "five_hour", DisplayName = "5시간", UsedPercent = 10 }],
                DateTimeOffset.UtcNow);
        });
        await using var monitor = new UsageMonitor([collector], () => new AppSettings { ShowCodex = true }, persist: false);

        await using (await monitor.SuspendProviderAsync(ProviderId.Codex))
        {
            Assert.False(monitor.RefreshAll(manual: false));
            Assert.Equal(0, Volatile.Read(ref calls));
        }

        Assert.True(monitor.RefreshAll(manual: false));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Volatile.Read(ref calls) == 0) await Task.Delay(20, cts.Token);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public void Parses_github_release_and_rejects_draft_prerelease_or_untrusted_hosts()
    {
        const string valid = """
        {
          "tag_name": "v1.5.0",
          "draft": false,
          "prerelease": false,
          "html_url": "https://github.com/seok2417-crypto/AIUsageMonitor/releases/tag/v1.5.0",
          "assets": [
            {
              "name": "AIUsageMonitor-win-x64.zip",
              "browser_download_url": "https://github.com/seok2417-crypto/AIUsageMonitor/releases/download/v1.5.0/AIUsageMonitor-win-x64.zip",
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/seok2417-crypto/AIUsageMonitor/releases/download/v1.5.0/SHA256SUMS.txt"
            }
          ]
        }
        """;
        Assert.True(CliUpdateLogic.TryParseGitHubRelease(valid, out var rel));
        Assert.NotNull(rel);
        Assert.Equal(new CliSemVer(1, 5, 0), rel!.Version);
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", rel.InlineSha256);
        Assert.NotNull(rel.ZipDownloadUrl);
        Assert.NotNull(rel.Sha256AssetUrl);

        Assert.False(CliUpdateLogic.TryParseGitHubRelease(valid.Replace("\"draft\": false", "\"draft\": true"), out _));
        Assert.False(CliUpdateLogic.TryParseGitHubRelease(valid.Replace("\"prerelease\": false", "\"prerelease\": true"), out _));
        Assert.False(CliUpdateLogic.TryParseGitHubRelease(valid.Replace("https://github.com/", "https://evil.example/"), out _));
    }

    [Fact]
    public void Parses_sha256sums_lines()
    {
        const string sha = "a2bd2a9d180b6630a8c795afeae1251b4c12dee6a87085a737f0481f51d2a260";
        var text = $"{sha}  AIUsageMonitor-win-x64.zip\n0000000000000000000000000000000000000000000000000000000000000000 *other.zip\n";
        Assert.True(CliUpdateLogic.TryParseSha256Sums(text, "AIUsageMonitor-win-x64.zip", out var parsed));
        Assert.Equal(sha.ToUpperInvariant(), parsed);
        Assert.False(CliUpdateLogic.TryParseSha256Sums(text, "missing.zip", out _));
    }

    [Fact]
    public async Task Self_update_falls_back_to_manual_when_install_dir_not_writable()
    {
        var rel = new AppReleaseInfo(
            new CliSemVer(1, 5, 0),
            "https://github.com/seok2417-crypto/AIUsageMonitor/releases/tag/v1.5.0",
            "https://github.com/seok2417-crypto/AIUsageMonitor/releases/download/v1.5.0/AIUsageMonitor-win-x64.zip",
            null,
            new string('B', 64));

        // 쓰기 불가 폴더 → ManualOnly + 다운로드 페이지 열기 버튼 가능
        using (var readOnlyUpdater = new CliUpdaterService(
            detectInstall: _ => new DetectedCliInstall(null, false),
            readVersion: (_, _, _) => Task.FromResult(new CliSemVer(1, 0, 0)),
            fetchLatest: (_, _) => Task.FromResult(new CliSemVer(1, 0, 0)),
            runUpgrade: (_, _, _) => Task.FromResult(new ProcessRunResult(0, "", false)),
            fetchAppRelease: _ => Task.FromResult(new AppReleaseLookup(rel, new string('B', 64), NotFound: false)),
            currentAppVersion: () => new CliSemVer(1, 4, 9),
            canWriteDir: _ => false))
        {
            var snap = await readOnlyUpdater.CheckAllAsync();
            var self = snap.Tools.Single(t => t.Tool == CliToolId.AIUsageMonitor);
            Assert.Equal(CliUpdateStatus.ManualOnly, self.Status);
            Assert.Equal(1, snap.BadgeCount); // 이 앱의 새 버전은 수동이어도 배지로 알린다
            Assert.Equal(0, snap.UpgradeableCount);
            var row = new CliUpdateRowViewModel(CliToolId.AIUsageMonitor, first: true);
            row.Apply(self, isAdmin: false, isBusy: false);
            Assert.False(row.CanClickUpdate);
            Assert.True(row.CanOpenDownload);
        }
    }

    // ───── 자체 업데이트: 실제 PE·ZIP·폴더로 검증 ─────

    const string ReleaseBase = "https://github.com/seok2417-crypto/AIUsageMonitor/releases/";
    /// <summary>네 자리 FileVersion을 가진 실제 PE(시험 폴더에 빌드된 Core 어셈블리).</summary>
    static readonly string RealPe = typeof(CliUpdateLogic).Assembly.Location;
    static readonly CliSemVer RealPeVersion = ToSemVer(typeof(CliUpdateLogic).Assembly.GetName().Version!);
    static CliSemVer ToSemVer(Version v) => new(v.Major, v.Minor, v.Build);

    /// <summary>임시 설치 폴더, 배포 ZIP, 교체·실행 기록을 갖춘 자체 업데이트 시험 환경.</summary>
    sealed class SelfUpdateRig : IDisposable
    {
        const string OldContent = "old-exe";
        readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aum-self-");
        public string InstallDir { get; }
        public string Exe { get; }
        public string Zip { get; }
        public string Sha { get; }
        public List<(string From, string To)> Moves { get; } = [];
        public List<ProcessStartInfo> Starts { get; } = [];
        public List<string> Downloads { get; } = [];
        public int RestartRequests;
        public CliSemVer ReleaseVersion = RealPeVersion;
        public Func<AppReleaseLookup>? Lookup;
        public Action<string, string>? BeforeMove;
        public Func<ProcessStartInfo, bool> Start = _ => true;
        public Func<string, string, Action<int>, CancellationToken, Task>? Download;
        public Func<CliToolId, DetectedCliInstall> Detect = _ => new DetectedCliInstall(null, false);
        public Func<CliToolState, ProcessRunResult> RunCli = _ => new ProcessRunResult(0, "", false);
        public CliSemVer CliVersion = new(1, 6, 2);

        public SelfUpdateRig()
        {
            InstallDir = _root.CreateSubdirectory("app").FullName;
            Exe = Path.Combine(InstallDir, "AIUsageMonitor.exe");
            File.WriteAllText(Exe, OldContent);
            File.WriteAllText(Path.Combine(InstallDir, "THIRD_PARTY_NOTICES.md"), "old-notices");
            Zip = Path.Combine(_root.FullName, "pkg.zip");
            using (var z = ZipFile.Open(Zip, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(RealPe, "AIUsageMonitor.exe");
                using var w = new StreamWriter(z.CreateEntry("THIRD_PARTY_NOTICES.md").Open());
                w.Write("new-notices");
            }
            Sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Zip)));
        }

        public AppReleaseLookup MakeLookup(CliSemVer version, string? sha = null) => new(
            new AppReleaseInfo(version, $"{ReleaseBase}tag/v{version}", $"{ReleaseBase}download/v{version}/AIUsageMonitor-win-x64.zip", null, sha ?? Sha),
            sha ?? Sha, NotFound: false);

        public CliUpdaterService Create()
        {
            var updater = new CliUpdaterService(
                detectInstall: t => Detect(t),
                readVersion: (_, _, _) => Task.FromResult(CliVersion),
                fetchLatest: (_, _) => Task.FromResult(new CliSemVer(1, 6, 3)),
                runUpgrade: (item, _, _) => Task.FromResult(RunCli(item)),
                fetchAppRelease: _ => Task.FromResult(Lookup?.Invoke() ?? MakeLookup(ReleaseVersion)),
                downloadFile: (url, dest, progress, ct) =>
                {
                    Downloads.Add(url);
                    if (Download != null) return Download(url, dest, progress, ct);
                    progress(50);
                    File.Copy(Zip, dest, overwrite: true);
                    return Task.CompletedTask;
                },
                moveFile: (from, to) =>
                {
                    BeforeMove?.Invoke(from, to);
                    File.Move(from, to);
                    Moves.Add((from, to));
                },
                startProcess: psi => { Starts.Add(psi); return Start(psi); },
                currentAppVersion: () => new CliSemVer(0, 0, 1),
                currentAppExePath: () => Exe);
            updater.RestartRequested += () => Interlocked.Increment(ref RestartRequests);
            return updater;
        }

        public static CliToolState Self(CliUpdateSnapshot s) => s.Tools.Single(t => t.Tool == CliToolId.AIUsageMonitor);
        public string[] Leftovers(string kind) => Directory.GetFiles(InstallDir, $"AIUsageMonitor.exe.{kind}.*");
        public void AssertOldExeIntact()
        {
            Assert.Equal(OldContent, File.ReadAllText(Exe));
            Assert.Empty(Leftovers("new"));
            Assert.Empty(Leftovers("old"));
        }
        public void AssertNewExeInstalled()
        {
            Assert.Equal(File.ReadAllBytes(RealPe), File.ReadAllBytes(Exe));
            Assert.Empty(Leftovers("new"));
            Assert.Equal(OldContent, File.ReadAllText(Assert.Single(Leftovers("old"))));
        }
        public void Dispose() => _root.Delete(true);
    }

    [Fact]
    public void Pe_version_check_accepts_real_four_part_file_version_and_requires_exact_match()
    {
        // H1: 실제 빌드 산출물의 FileVersion은 "1.5.0.0"처럼 네 자리다.
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", FileVersionInfo.GetVersionInfo(RealPe).FileVersion!);
        CliUpdaterService.VerifyPeVersion(RealPe, RealPeVersion);

        var higher = RealPeVersion with { Patch = RealPeVersion.Patch + 1 };
        var lower = RealPeVersion with { Major = RealPeVersion.Major - 1 };
        Assert.Throws<InvalidOperationException>(() => CliUpdaterService.VerifyPeVersion(RealPe, higher));
        Assert.Throws<InvalidOperationException>(() => CliUpdaterService.VerifyPeVersion(RealPe, lower));

        var notPe = Path.GetTempFileName();
        try { Assert.Throws<InvalidOperationException>(() => CliUpdaterService.VerifyPeVersion(notPe, new CliSemVer(0, 0, 0))); }
        finally { File.Delete(notPe); }
    }

    [Fact]
    public async Task Self_update_swaps_with_two_same_folder_renames_and_requests_restart()
    {
        using var rig = new SelfUpdateRig();
        using var updater = rig.Create();
        var before = await updater.CheckAllAsync();
        Assert.Equal(CliUpdateStatus.Available, SelfUpdateRig.Self(before).Status);
        Assert.Equal(1, before.BadgeCount);

        var after = await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor);

        Assert.Equal((CliUpdateStatus.Updated, null), (SelfUpdateRig.Self(after).Status, SelfUpdateRig.Self(after).Detail));
        rig.AssertNewExeInstalled();
        Assert.Equal(2, rig.Moves.Count);
        Assert.Equal(rig.Exe, rig.Moves[0].From);
        Assert.Equal(rig.Exe, rig.Moves[1].To);
        Assert.All(rig.Moves, m => Assert.Equal((rig.InstallDir, rig.InstallDir), (Path.GetDirectoryName(m.From), Path.GetDirectoryName(m.To))));
        Assert.Matches(@"^AIUsageMonitor\.exe\.new\.[0-9a-f]{32}$", Path.GetFileName(rig.Moves[1].From));
        Assert.Equal("new-notices", File.ReadAllText(Path.Combine(rig.InstallDir, "THIRD_PARTY_NOTICES.md")));
        var start = Assert.Single(rig.Starts);
        Assert.Equal((rig.Exe, $"--wait-pid {Environment.ProcessId}"), (start.FileName, start.Arguments));
        Assert.Equal(1, rig.RestartRequests);
    }

    [Theory]
    [InlineData("backup-rename")]
    [InlineData("new-rename")]
    [InlineData("start-throws")]
    [InlineData("start-returns-false")]
    public async Task Self_update_restores_previous_exe_when_any_swap_step_fails(string step)
    {
        using var rig = new SelfUpdateRig();
        rig.BeforeMove = (from, to) =>
        {
            if (step == "backup-rename" && from == rig.Exe) throw new IOException("locked");
            if (step == "new-rename" && from.Contains(".new.")) throw new UnauthorizedAccessException("blocked by antivirus");
        };
        rig.Start = _ => step == "start-throws" ? throw new System.ComponentModel.Win32Exception(1260) : step != "start-returns-false";
        using var updater = rig.Create();
        await updater.CheckAllAsync();

        var self = SelfUpdateRig.Self(await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor));

        Assert.Equal(CliUpdateStatus.Failed, self.Status);
        Assert.False(string.IsNullOrEmpty(self.Detail));
        Assert.Equal(new CliSemVer(0, 0, 1), self.InstalledVersion);
        rig.AssertOldExeIntact();
        Assert.Equal("old-notices", File.ReadAllText(Path.Combine(rig.InstallDir, "THIRD_PARTY_NOTICES.md")));
        Assert.Equal(0, rig.RestartRequests);

        // 원인이 사라지면 같은 실행에서 다시 시도할 수 있다.
        rig.BeforeMove = null;
        rig.Start = _ => true;
        await updater.CheckAllAsync();
        Assert.Equal(CliUpdateStatus.Updated, SelfUpdateRig.Self(await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor)).Status);
        rig.AssertNewExeInstalled();
    }

    [Fact]
    public async Task Self_update_reports_rollback_failure_with_recovery_file_and_keeps_verified_exe()
    {
        // 새 파일 배치와 백업 복구가 모두 막힌 경우: 숨기지 않고 어느 파일을 되돌려야 하는지 알린다.
        using var rig = new SelfUpdateRig();
        rig.BeforeMove = (_, to) => { if (to == rig.Exe) throw new IOException("blocked"); };
        using var updater = rig.Create();
        await updater.CheckAllAsync();

        var self = SelfUpdateRig.Self(await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor));

        Assert.Equal(CliUpdateStatus.Failed, self.Status);
        Assert.False(File.Exists(rig.Exe));
        Assert.Contains(Path.GetFileName(Assert.Single(rig.Leftovers("old"))), self.Detail);
        Assert.Single(rig.Leftovers("new"));
        Assert.Empty(rig.Starts);
    }

    [Fact]
    public async Task Self_update_keeps_new_exe_when_only_backup_restore_is_blocked()
    {
        using var rig = new SelfUpdateRig { Start = _ => false };
        rig.BeforeMove = (from, _) => { if (from.Contains(".old.")) throw new IOException("blocked"); };
        using var updater = rig.Create();
        await updater.CheckAllAsync();

        var self = SelfUpdateRig.Self(await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor));

        Assert.Equal(CliUpdateStatus.Failed, self.Status);
        Assert.Contains("복구", self.Detail);
        rig.AssertNewExeInstalled(); // 실행 파일이 사라진 상태로 두지 않는다
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Self_update_rejects_bad_hash_or_version_before_touching_exe(bool badHash)
    {
        using var rig = new SelfUpdateRig();
        rig.Lookup = () => badHash
            ? rig.MakeLookup(RealPeVersion, new string('A', 64))
            : rig.MakeLookup(RealPeVersion with { Minor = RealPeVersion.Minor + 1 });
        using var updater = rig.Create();
        await updater.CheckAllAsync();

        var self = SelfUpdateRig.Self(await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor));

        Assert.Equal(CliUpdateStatus.Failed, self.Status);
        Assert.Contains(badHash ? "SHA-256" : "버전", self.Detail);
        Assert.Empty(rig.Moves);
        rig.AssertOldExeIntact();
    }

    [Fact]
    public async Task Verified_zip_handle_blocks_tampering_until_extraction_finishes()
    {
        // M4: 해시를 확인한 핸들을 그대로 압축 해제에 쓰므로 그 사이 파일을 바꿔칠 수 없다.
        using var rig = new SelfUpdateRig();
        var newExe = Path.Combine(rig.InstallDir, "out.exe");
        await using (var zip = await CliUpdaterService.OpenVerifiedZipAsync(rig.Zip, rig.Sha, CancellationToken.None))
        {
            Assert.Equal(0, zip.Position);
            Assert.Throws<IOException>(() => File.WriteAllText(rig.Zip, "evil"));
            Assert.Throws<IOException>(() => File.Delete(rig.Zip));
            Assert.Throws<IOException>(() => File.Move(rig.Zip, rig.Zip + ".bak"));
            var notices = await CliUpdaterService.ExtractNewExeAsync(zip, newExe, CliUpdaterService.MaxAppExeBytes, CancellationToken.None);
            Assert.Equal("new-notices", System.Text.Encoding.UTF8.GetString(notices!));
            Assert.True(zip.CanRead); // 압축 해제가 끝나도 핸들은 호출한 쪽이 닫는다
        }
        Assert.Equal(File.ReadAllBytes(RealPe), File.ReadAllBytes(newExe));

        await Assert.ThrowsAsync<InvalidOperationException>(() => CliUpdaterService.OpenVerifiedZipAsync(rig.Zip, new string('0', 64), CancellationToken.None));
        File.Delete(rig.Zip); // 실패 시 핸들이 남지 않는다
    }

    [Fact]
    public async Task Extraction_rejects_exe_larger_than_cap()
    {
        using var rig = new SelfUpdateRig();
        var size = new FileInfo(RealPe).Length;
        await using var zip = await CliUpdaterService.OpenVerifiedZipAsync(rig.Zip, rig.Sha, CancellationToken.None);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliUpdaterService.ExtractNewExeAsync(zip, Path.Combine(rig.InstallDir, "a.exe"), size - 1, CancellationToken.None));
        Assert.Contains("크기", ex.Message);
        zip.Position = 0;
        await CliUpdaterService.ExtractNewExeAsync(zip, Path.Combine(rig.InstallDir, "b.exe"), size, CancellationToken.None);
    }

    [Fact]
    public async Task Upgrade_refetches_release_before_installing()
    {
        // L8: 확인 후 오래 지나 릴리스가 바뀌었으면 그때의 최신을 받고, 받을 것이 없어졌으면 내려받지 않는다.
        using var rig = new SelfUpdateRig();
        rig.Lookup = () => rig.MakeLookup(new CliSemVer(0, 0, 2), new string('C', 64));
        using var updater = rig.Create();
        var stale = await updater.CheckAllAsync();
        Assert.Equal(new CliSemVer(0, 0, 2), SelfUpdateRig.Self(stale).LatestVersion);

        rig.Lookup = () => rig.MakeLookup(new CliSemVer(0, 0, 1));
        var withdrawn = await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor);
        Assert.Equal(CliUpdateStatus.UpToDate, SelfUpdateRig.Self(withdrawn).Status);
        Assert.Empty(rig.Downloads);

        rig.Lookup = () => rig.MakeLookup(new CliSemVer(0, 0, 2), new string('C', 64));
        await updater.CheckAllAsync();
        rig.Lookup = null;
        var updated = await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor);
        Assert.Equal(CliUpdateStatus.Updated, SelfUpdateRig.Self(updated).Status);
        Assert.Contains($"/v{RealPeVersion}/", Assert.Single(rig.Downloads));
    }

    [Fact]
    public async Task Shutdown_cancels_download_immediately_without_restart()
    {
        using var rig = new SelfUpdateRig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Download = async (_, _, _, ct) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); };
        using var updater = rig.Create();
        await updater.CheckAllAsync();
        var upgrade = updater.UpgradeOneAsync(CliToolId.AIUsageMonitor);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(updater.IsSelfUpgrading);

        await updater.ShutdownAsync(TimeSpan.FromMinutes(5)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(CliUpdateStatus.Failed, SelfUpdateRig.Self(await upgrade).Status);
        Assert.Empty(rig.Starts);
        Assert.Equal(0, rig.RestartRequests);
        rig.AssertOldExeIntact();
    }

    [Fact]
    public async Task Shutdown_during_swap_finishes_replacement_but_does_not_launch()
    {
        using var rig = new SelfUpdateRig();
        using var updater = rig.Create();
        Task? shutdown = null;
        rig.BeforeMove = (_, _) => shutdown ??= updater.ShutdownAsync(TimeSpan.FromSeconds(30));
        await updater.CheckAllAsync();

        var after = await updater.UpgradeOneAsync(CliToolId.AIUsageMonitor);
        await shutdown!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(CliUpdateStatus.Updated, SelfUpdateRig.Self(after).Status);
        rig.AssertNewExeInstalled();
        Assert.Empty(rig.Starts);
        Assert.Equal(0, rig.RestartRequests);
    }

    [Fact]
    public async Task Upgrade_all_runs_cli_first_and_restart_gate_blocks_later_operations()
    {
        using var rig = new SelfUpdateRig();
        var order = new List<string>();
        rig.Detect = t => t == CliToolId.Antigravity ? new DetectedCliInstall(@"C:\fake\agy.exe", true) : new DetectedCliInstall(null, false);
        rig.RunCli = item => { order.Add(item.Tool.ToString()); rig.CliVersion = new CliSemVer(1, 6, 3); return new ProcessRunResult(0, "ok", false); };
        rig.Start = _ => { order.Add("restart"); return true; };
        var lookups = 0;
        rig.Lookup = () => { lookups++; return rig.MakeLookup(RealPeVersion); };
        using var updater = rig.Create();
        Assert.Equal(2, (await updater.CheckAllAsync()).BadgeCount);

        // M3: 재시작이 확정된 뒤 종료되기 전에 들어온 조회·업데이트는 실행되지 않는다.
        var late = new List<Task>();
        updater.RestartRequested += () => { late.Add(updater.CheckAllAsync()); late.Add(updater.UpgradeOneAsync(CliToolId.Antigravity)); };
        await updater.UpgradeAllAsync();
        Assert.Equal(["Antigravity", "restart"], order);
        var lookupsAtRestart = lookups;
        await Task.WhenAll(late).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, late.Count);
        await updater.CheckAllAsync();

        Assert.Equal(lookupsAtRestart, lookups);
        Assert.Equal(["Antigravity", "restart"], order);
        Assert.False(updater.Current.IsBusy);
    }

    [Fact]
    public async Task Shutdown_during_cli_upgrade_does_not_start_self_update_next()
    {
        using var rig = new SelfUpdateRig();
        using var updater = rig.Create();
        rig.Detect = t => t == CliToolId.Antigravity ? new DetectedCliInstall(@"C:\fake\agy.exe", true) : new DetectedCliInstall(null, false);
        rig.RunCli = item =>
        {
            Assert.False(updater.IsSelfUpgrading);
            _ = updater.ShutdownAsync(TimeSpan.FromSeconds(5));
            rig.CliVersion = new CliSemVer(1, 6, 3);
            return new ProcessRunResult(0, "ok", false);
        };
        await updater.CheckAllAsync();
        var after = await updater.UpgradeAllAsync();
        Assert.Equal(CliUpdateStatus.Updated, after.Tools.Single(t => t.Tool == CliToolId.Antigravity).Status);
        Assert.Empty(rig.Downloads);
        rig.AssertOldExeIntact();
    }

    [Fact]
    public void Single_instance_wait_takes_over_after_previous_owner_exits_and_times_out_otherwise()
    {
        var name = $@"Local\aum-test-{Guid.NewGuid():N}";
        using var owned = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var m = new Mutex(true, name, out _);
            owned.Set();
            exit.Wait();
        }); // 실제 앱처럼 ReleaseMutex 없이 끝난다
        owner.Start();
        owned.Wait();

        using var mine = new Mutex(true, name, out var first);
        Assert.False(first);
        Assert.False(Program.WaitForSingleInstance(mine, TimeSpan.FromMilliseconds(50)));
        Assert.False(Program.WaitForSingleInstance(mine, TimeSpan.FromSeconds(-1)));
        exit.Set();
        Assert.True(Program.WaitForSingleInstance(mine, TimeSpan.FromSeconds(10)));
        mine.ReleaseMutex();
        owner.Join();
    }

    [Fact]
    public void Leftover_cleanup_removes_only_update_files()
    {
        using var rig = new SelfUpdateRig();
        string Make(string name, bool old = false)
        {
            var p = Path.Combine(rig.InstallDir, name);
            File.WriteAllText(p, "x");
            if (old) File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddHours(-2));
            return p;
        }
        var id = Guid.NewGuid().ToString("N");
        var backup = Make($"AIUsageMonitor.exe.old.123.{id}");
        var stalePending = Make($"AIUsageMonitor.exe.new.{id}", old: true);
        var freshPending = Make($"AIUsageMonitor.exe.new.{Guid.NewGuid():N}");
        var userFile = Make("AIUsageMonitor.exe.config", old: true);

        CliUpdaterService.CleanupSelfUpdateLeftovers(Path.Combine(rig.InstallDir, "other.exe"));
        Assert.True(File.Exists(backup));

        CliUpdaterService.CleanupSelfUpdateLeftovers(rig.Exe);
        Assert.False(File.Exists(backup));
        Assert.False(File.Exists(stalePending));
        Assert.True(File.Exists(freshPending));
        Assert.True(File.Exists(userFile));
        Assert.True(File.Exists(rig.Exe));
    }

    // ───── 네트워크 계층 ─────

    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var resp = respond(request);
            resp.RequestMessage ??= request;
            return Task.FromResult(resp);
        }
    }

    /// <summary>첫 바이트만 준 뒤 지정한 간격으로 한 바이트씩 보내는 본문(간격이 무한이면 멈춘 연결).</summary>
    sealed class SlowStream(TimeSpan interval) : Stream
    {
        bool _started;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_started) await Task.Delay(interval, ct);
            _started = true;
            buffer.Span[0] = 1;
            return 1;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static CliUpdaterService NetworkUpdater(HttpMessageHandler handler, TimeSpan? total = null, TimeSpan? idle = null) => new(
        detectInstall: _ => new DetectedCliInstall(null, false),
        readVersion: (_, _, _) => Task.FromResult(new CliSemVer(1, 0, 0)),
        fetchLatest: (_, _) => Task.FromResult(new CliSemVer(1, 0, 0)),
        runUpgrade: (_, _, _) => Task.FromResult(new ProcessRunResult(0, "", false)),
        currentAppVersion: () => new CliSemVer(1, 4, 9),
        httpHandler: handler, downloadTimeout: total, downloadIdleTimeout: idle);

    [Theory]
    [InlineData("stalled")]
    [InlineData("trickle")]
    [InlineData("cancelled")]
    public async Task Download_ends_on_idle_timeout_overall_timeout_or_shutdown(string mode)
    {
        var dest = Path.GetTempFileName();
        try
        {
            var body = new SlowStream(mode == "trickle" ? TimeSpan.FromMilliseconds(20) : Timeout.InfiniteTimeSpan);
            var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
            using var updater = mode switch
            {
                "stalled" => NetworkUpdater(handler, total: TimeSpan.FromMinutes(5), idle: TimeSpan.FromMilliseconds(200)),
                "trickle" => NetworkUpdater(handler, total: TimeSpan.FromMilliseconds(500), idle: TimeSpan.FromSeconds(30)),
                _ => NetworkUpdater(handler),
            };
            using var cts = new CancellationTokenSource();
            if (mode == "cancelled") cts.CancelAfter(100);

            var task = updater.DownloadFileCoreAsync(ReleaseBase + "download/v1.5.0/AIUsageMonitor-win-x64.zip", dest, _ => { }, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(10));

            if (mode == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            else Assert.Contains(mode == "stalled" ? "멈춰" : "제한 시간", (await Assert.ThrowsAsync<TimeoutException>(() => task)).Message);
        }
        finally { File.Delete(dest); }
    }

    [Theory]
    [InlineData("match", CliUpdateStatus.Available, null)]
    [InlineData("mismatch", CliUpdateStatus.Failed, "서로 다릅니다")]
    [InlineData("untrusted-redirect", CliUpdateStatus.Failed, "신뢰할 수 없습니다")]
    [InlineData("missing-entry", CliUpdateStatus.Failed, "찾지 못했습니다")]
    public async Task Release_check_cross_checks_digest_with_sums_file(string mode, CliUpdateStatus expected, string? detail)
    {
        var digest = new string('a', 64);
        var json = $$"""
        {"tag_name":"v1.5.0","html_url":"{{ReleaseBase}}tag/v1.5.0","assets":[
          {"name":"AIUsageMonitor-win-x64.zip","browser_download_url":"{{ReleaseBase}}download/v1.5.0/AIUsageMonitor-win-x64.zip","digest":"sha256:{{digest}}"},
          {"name":"SHA256SUMS.txt","browser_download_url":"{{ReleaseBase}}download/v1.5.0/SHA256SUMS.txt"}]}
        """;
        var accepts = new Dictionary<string, string>();
        using var updater = NetworkUpdater(new FakeHandler(req =>
        {
            accepts[req.RequestUri!.Host] = req.Headers.Accept.ToString();
            if (req.RequestUri.Host == "api.github.com")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            var name = mode == "missing-entry" ? "other.zip" : "AIUsageMonitor-win-x64.zip";
            var final = mode == "untrusted-redirect" ? "https://evil.example/SHA256SUMS.txt" : "https://release-assets.githubusercontent.com/x/SHA256SUMS.txt";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{(mode == "mismatch" ? new string('b', 64) : digest)}  {name}\n"),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, final),
            };
        }));

        var self = SelfUpdateRig.Self(await updater.CheckAllAsync());

        Assert.Equal(expected, self.Status);
        if (detail == null) Assert.Null(self.Detail); else Assert.Contains(detail, self.Detail);
        // L7: GitHub API용 Accept는 해당 요청에만 붙는다.
        Assert.Equal("application/vnd.github+json", accepts["api.github.com"]);
        Assert.Equal("", accepts["github.com"]);
    }

    [Theory]
    [InlineData("AA", "aa", true, "AA")]
    [InlineData("AA", null, true, "AA")]
    [InlineData(null, "BB", true, "BB")]
    [InlineData(null, null, true, null)]
    [InlineData("AA", "BB", false, null)]
    public void Resolves_expected_hash_only_when_sources_agree(string? digest, string? sums, bool ok, string? expected)
    {
        Assert.Equal(ok, CliUpdateLogic.TryResolveExpectedSha256(digest, sums, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("https://github.com/seok2417-crypto/AIUsageMonitor/releases/latest", true)]
    [InlineData("https://github.com:443/seok2417-crypto/AIUsageMonitor/releases/tag/v1.5.0", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1?sig=x", true)]
    [InlineData("http://github.com/seok2417-crypto/AIUsageMonitor/releases/latest", false)]
    [InlineData("https://github.com:8443/seok2417-crypto/AIUsageMonitor/releases/latest", false)]
    [InlineData("https://user@github.com/seok2417-crypto/AIUsageMonitor/releases/latest", false)]
    [InlineData("https://github.com/other/AIUsageMonitor/releases/latest", false)]
    [InlineData("https://github.com/seok2417-crypto/AIUsageMonitor/raw/main/x.zip", false)]
    [InlineData("https://github.com/seok2417-crypto/AIUsageMonitor/releases/../../../other/x.zip", false)]
    [InlineData("https://release-assets.githubusercontent.com:444/x", false)]
    [InlineData("https://user:pw@release-assets.githubusercontent.com/x", false)]
    [InlineData("https://evilgithubusercontent.com/x", false)]
    [InlineData(null, false)]
    public void Trusts_only_own_release_urls_and_github_asset_hosts(string? url, bool expected) =>
        Assert.Equal(expected, CliUpdateLogic.IsTrustedGitHubUrl(url));

    // ───── 표시 ─────

    [Fact]
    public async Task No_release_is_distinct_from_unchecked_and_summary_counts_every_row()
    {
        using var rig = new SelfUpdateRig();
        rig.Lookup = () => new AppReleaseLookup(null, null, NotFound: true);
        using var updater = rig.Create();
        var row = new CliUpdateRowViewModel(CliToolId.AIUsageMonitor, first: true);
        row.Apply(SelfUpdateRig.Self(updater.Current), isAdmin: false, isBusy: false);
        Assert.Equal("확인 대기", row.StatusText);

        var snap = await updater.CheckAllAsync();
        Assert.Equal(CliUpdateStatus.NoRelease, SelfUpdateRig.Self(snap).Status);
        row.Apply(SelfUpdateRig.Self(snap), isAdmin: false, isBusy: false);
        Assert.Equal("릴리스 없음", row.StatusText);

        var s = snap.Summary;
        Assert.Equal(4, s.Done + s.UpToDate + s.Higher + s.Available + s.Manual + s.Missing + s.Failed + s.NoRelease);
        Assert.Contains("릴리스 없음 1", UpdatesView.FormatSummary(s));
        Assert.Equal(0, snap.BadgeCount);
    }

    [Fact]
    public void Failed_self_update_offers_download_page_but_failed_cli_does_not()
    {
        var state = new CliToolState { Tool = CliToolId.AIUsageMonitor, Status = CliUpdateStatus.Failed, DownloadPageUrl = CliUpdaterService.GitHubReleasesPage };
        var row = new CliUpdateRowViewModel(CliToolId.AIUsageMonitor, first: true);
        row.Apply(state, isAdmin: false, isBusy: false);
        Assert.True(row.CanOpenDownload);
        Assert.True(row.CanRetry);
        row.Apply(state with { Tool = CliToolId.Codex }, isAdmin: false, isBusy: false);
        Assert.False(row.CanOpenDownload);
    }

    [Theory]
    [InlineData(CliUpdateStatus.Failed, 30, false)]
    [InlineData(CliUpdateStatus.Failed, 61, true)]
    [InlineData(CliUpdateStatus.UpToDate, 61, false)]
    [InlineData(CliUpdateStatus.UpToDate, 1801, true)]
    public void Opening_tab_respects_failure_cooldown(CliUpdateStatus status, int ageSeconds, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        var snap = new CliUpdateSnapshot
        {
            Tools = [new CliToolState { Tool = CliToolId.AIUsageMonitor, Status = status }],
            CheckedAtUtc = now.AddSeconds(-ageSeconds),
        };
        Assert.Equal(expected, UpdatesView.ShouldAutoRefresh(snap, now));
        Assert.False(UpdatesView.ShouldAutoRefresh(snap with { IsBusy = true }, now.AddDays(1)));
        Assert.True(UpdatesView.ShouldAutoRefresh(snap with { CheckedAtUtc = null }, now));
    }


    sealed class CountingCollector(ProviderId provider, Func<CollectResult> collect) : IUsageCollector
    {
        public ProviderId Provider => provider;
        public bool SupportsPolling => true;
        public event EventHandler? DataMayHaveChanged { add { } remove { } }
        public Task<CollectResult> CollectAsync(CancellationToken ct) => Task.FromResult(collect());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
