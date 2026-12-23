using System;
using System.IO;
using System.Linq;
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
        ]);
        Assert.Equal(new CliUpdateSummary(Done: 1, UpToDate: 1, Higher: 1, Available: 1, Manual: 1, Missing: 1, Failed: 1), summary);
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

    sealed class CountingCollector(ProviderId provider, Func<CollectResult> collect) : IUsageCollector
    {
        public ProviderId Provider => provider;
        public bool SupportsPolling => true;
        public event EventHandler? DataMayHaveChanged { add { } remove { } }
        public Task<CollectResult> CollectAsync(CancellationToken ct) => Task.FromResult(collect());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
