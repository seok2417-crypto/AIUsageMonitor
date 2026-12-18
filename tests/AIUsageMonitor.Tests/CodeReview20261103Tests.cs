using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Tests;

/// <summary>docs/CODE_REVIEW_2026-11-03.md의 4건 회귀 테스트.</summary>
public class CodeReview20261103Tests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-03T03:00:00Z");

    static UsageWindow Window(string id, double used, DateTimeOffset at) =>
        new() { Id = id, DisplayName = id, UsedPercent = used, ObservedAtUtc = at, ResetsAtUtc = at.AddHours(5) };

    static CollectResult Data(SourceKind source, string account, params UsageWindow[] windows) =>
        CollectResult.Ok(source, new AccountInfo { Key = account }, windows, windows.Max(w => w.ObservedAtUtc!.Value));

    static ProviderSnapshot Apply(params CollectResult[] results)
    {
        var state = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        foreach (var r in results) state.Apply(state.BeginRequest(), r, T0);
        return state.Current;
    }

    static async Task UntilAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(20, timeout.Token);
    }

    // ── 1. [P1] 사용자가 바꾼 상태줄 명령 보존 ──────────────────────────────

    [Theory]
    [InlineData("'C:/Tools/custom.exe' --statusline")]
    [InlineData("C:/'Tools/custom.exe' --statusline")]
    [InlineData("\"C:\\Tools\\custom.exe\" --statusline")]
    public void Command_changed_to_another_executable_is_preserved_on_unlink_and_relink(string userCommand)
    {
        const string exe = @"C:\Tools\AIUsageMonitor.exe";
        var linked = ClaudeStatuslineLink.Link(null, exe);
        var edited = JsonNode.Parse(linked.NewSettingsText)!;
        edited["statusLine"]!["command"] = userCommand; // 식별자와 기록은 그대로 남아 있다
        var text = edited.ToJsonString();

        Assert.False(ClaudeStatuslineLink.IsLinked(text));
        Assert.False(ClaudeStatuslineLink.IsLinked(text, exe));
        Assert.False(ClaudeStatuslineLink.IsLinked(text, exe, ClaudeStatuslineLink.CurrentCommand(linked.NewSettingsText)));
        var unlinked = ClaudeStatuslineLink.Unlink(text, null, ClaudeStatuslineLink.CurrentCommand(linked.NewSettingsText));
        Assert.False(unlinked.Changed);
        Assert.Equal(userCommand, ClaudeStatuslineLink.CurrentCommand(unlinked.NewSettingsText));

        // 재연동하면 사용자 명령을 원본으로 보관하고(이전 식별자는 빼고), 해제 시 그대로 돌려놓는다.
        var relinked = ClaudeStatuslineLink.Link(text, exe);
        Assert.True(relinked.Changed);
        Assert.Contains("custom.exe", relinked.OriginalStatusLineJson);
        Assert.DoesNotContain("aiUsageMonitor", relinked.OriginalStatusLineJson);
        var restored = ClaudeStatuslineLink.Unlink(relinked.NewSettingsText, relinked.OriginalStatusLineJson);
        Assert.Equal(userCommand, ClaudeStatuslineLink.CurrentCommand(restored.NewSettingsText));
        Assert.False(ClaudeStatuslineLink.IsLinked(restored.NewSettingsText, exe));
    }

    [Fact]
    public void Link_made_by_previous_version_is_recognized_only_through_the_saved_command()
    {
        var id = Guid.NewGuid().ToString("N");
        string Settings(string command) => new JsonObject
        {
            ["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = command, ["aiUsageMonitorLinkId"] = id },
        }.ToJsonString();
        const string savedCommand = "'C:/Old/meter.exe' --statusline"; // 이전 형식, 이름이 바뀐 실행 파일

        // 사용자가 다른 실행 파일로 바꾼 경우: 식별자만 남아도 연동으로 보지 않는다.
        var edited = Settings("'C:/Tools/custom.exe' --statusline");
        Assert.False(ClaudeStatuslineLink.IsLinked(edited, null, savedCommand));
        Assert.False(ClaudeStatuslineLink.Unlink(edited, null, savedCommand).Changed);

        // 앱이 옮겨진 경우: 보관한 명령과 같으면 연동으로 보고 새 경로·형식으로 갱신한다(원본을 다시 감싸지 않음).
        var moved = Settings(savedCommand);
        Assert.True(ClaudeStatuslineLink.IsLinked(moved, @"D:\New\AIUsageMonitor2.exe", savedCommand));
        var relinked = ClaudeStatuslineLink.Link(moved, @"D:\New\AIUsageMonitor2.exe", savedCommand);
        Assert.True(relinked.Changed);
        Assert.Null(relinked.OriginalStatusLineJson);
        Assert.Equal(id, ClaudeStatuslineLink.LinkId(relinked.NewSettingsText));
        Assert.Equal("D:/'New/AIUsageMonitor2.exe' --statusline", ClaudeStatuslineLink.CurrentCommand(relinked.NewSettingsText));
        // 갱신 후에는 settings 안의 기록만으로 판정된다.
        Assert.True(ClaudeStatuslineLink.IsLinked(relinked.NewSettingsText));
    }

    [Fact]
    public void Service_unlink_keeps_a_command_the_user_pointed_at_another_executable()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "settings.json");
        var saved = Path.Combine(dir.FullName, "saved.json");
        var backups = Path.Combine(dir.FullName, "backups");
        try
        {
            File.WriteAllText(path, """{"model":"opus","statusLine":{"type":"command","command":"original"}}""");
            Assert.True(ClaudeLinkService.Link(path, @"C:\Tools\AIUsageMonitor.exe", saved, backups).ok);
            var edited = JsonNode.Parse(File.ReadAllText(path))!;
            edited["statusLine"]!["command"] = "'C:/Tools/custom.exe' --statusline";
            File.WriteAllText(path, edited.ToJsonString());

            var (ok, message) = ClaudeLinkService.Unlink(path, saved, backups);
            Assert.True(ok);
            Assert.Contains("그대로", message);
            Assert.Equal("'C:/Tools/custom.exe' --statusline", ClaudeStatuslineLink.CurrentCommand(File.ReadAllText(path)));
            Assert.Equal("opus", JsonNode.Parse(File.ReadAllText(path))!["model"]!.GetValue<string>());
        }
        finally { dir.Delete(true); }
    }

    // ── 2. [P2] 직접 조회 실패 시 더 오래된 상태줄 값으로 되돌아가지 않음 ──────

    [Fact]
    public async Task Remote_failure_keeps_newer_direct_value_instead_of_older_statusline()
    {
        var now = T0;
        var calls = 0;
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => Task.FromResult(++calls == 1
                ? Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 95, T0))
                : CollectResult.Fail(CollectErrorKind.Network, "네트워크에 연결할 수 없습니다.", SourceKind.ClaudeOAuthUsage)),
            _ => Data(SourceKind.ClaudeStatusline, "a", Window("five_hour", 10, T0.AddMinutes(-5))), () => now);

        var first = await collector.CollectAsync(CancellationToken.None);
        now = T0.AddMinutes(3);
        var second = await collector.CollectAsync(CancellationToken.None);

        Assert.False(second.Success); // 원격 실패를 그대로 알리고
        Assert.NotNull(second.NextRetryUtc);
        var shown = Apply(first, second); // 화면은 95%를 "마지막 확인값"으로 유지한다
        Assert.Equal(95, shown.Windows[0].UsedPercent);
        Assert.True(shown.IsLastKnown);
        Assert.Equal(SourceStatus.Failed, shown.Status);
        Assert.Equal(T0, shown.ObservedAtUtc);

        // 백오프 중 로컬 재확인도 같은 규칙이다.
        Assert.False((await collector.CollectLocalAsync(CancellationToken.None)).Success);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Newer_statusline_window_is_used_per_window_and_remote_retry_is_kept()
    {
        var now = T0;
        var calls = 0;
        var bridge = Data(SourceKind.ClaudeStatusline, "a", Window("five_hour", 97, T0.AddMinutes(1)), Window("seven_day", 20, T0.AddHours(-2)));
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => Task.FromResult(++calls == 1
                ? Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 95, T0), Window("seven_day", 50, T0))
                : CollectResult.Fail(CollectErrorKind.Server, "Claude 서버에서 한도를 가져오지 못했습니다.", SourceKind.ClaudeOAuthUsage)),
            _ => bridge, () => now);

        await collector.CollectAsync(CancellationToken.None);
        now = T0.AddMinutes(2);
        var result = await collector.CollectAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(97, result.Windows.Single(w => w.Id == "five_hour").UsedPercent);   // 상태줄이 더 최신인 구간
        Assert.Equal(50, result.Windows.Single(w => w.Id == "seven_day").UsedPercent);   // 상태줄이 더 오래된 구간은 직접 조회 값
        Assert.Equal(T0, result.Windows.Single(w => w.Id == "seven_day").ObservedAtUtc);
        Assert.Contains("직접 조회 실패", result.Message);
        Assert.Equal(collector.RemoteRetryUtc, result.NextRetryUtc);
        Assert.True(result.NextRetryUtc > now);

        // 대체 데이터가 성공이어도 원격 재시도 시각 전에는 원격 요청을 하지 않는다.
        await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(2, calls);

        // 화면: 정상 상태로 최신 값을 보이되 원격 실패 안내를 함께 띄운다.
        var card = new ProviderCardViewModel(ProviderId.Claude);
        card.Update(Apply(result), now, TimeZoneInfo.Utc, true, true);
        Assert.True(card.HasBanner);
        Assert.Contains("직접 조회 실패", card.BannerText);
    }

    [Fact]
    public async Task Previous_account_direct_value_is_not_reused_after_account_change()
    {
        var account = new AccountInfo { Key = "a" };
        var calls = 0;
        CollectResult bridge = CollectResult.Fail(CollectErrorKind.Other, "현재 Claude 계정의 기록이 아직 없습니다.", SourceKind.ClaudeStatusline)
            with { Account = new AccountInfo { Key = "b" } };
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (acc, _) => Task.FromResult(++calls == 1
                ? Data(SourceKind.ClaudeOAuthUsage, acc!.Key!, Window("five_hour", 95, T0))
                : CollectResult.Fail(CollectErrorKind.Network, "offline", SourceKind.ClaudeOAuthUsage)),
            _ => bridge, () => T0, () => account);

        var first = await collector.CollectAsync(CancellationToken.None);
        account = new AccountInfo { Key = "b" };
        var failed = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal("b", failed.Account?.Key);
        Assert.Empty(Apply(first, failed).Windows); // 계정 a의 95%가 b의 마지막 확인값으로 남지 않는다

        // b의 상태줄 기록은 a의 직접 조회보다 오래돼도 그대로 쓴다.
        bridge = Data(SourceKind.ClaudeStatusline, "b", Window("five_hour", 30, T0.AddMinutes(-30)));
        var local = await collector.CollectLocalAsync(CancellationToken.None);
        Assert.Equal("b", local.Account?.Key);
        Assert.Equal(30, local.Windows[0].UsedPercent);
    }

    // ── 3. [P2] Git Bash가 없는 Windows(PowerShell)에서도 실행되는 상태줄 명령 ──

    /// <summary>
    /// 공백·작은따옴표·$·백틱·명령 치환·대괄호·앰퍼샌드가 섞인 실행 파일 위치.
    /// 세미콜론은 .NET 런타임이 어셈블리 목록 구분자로 써서 어떤 .NET 앱도 시작되지 않으므로(0x80070057) 제외한다.
    /// </summary>
    const string HostileFolder = "A B $(whoami) `whoami` $HOME O'Brien [1] &";

    [Fact]
    public void Generated_command_runs_in_powershell_and_passes_argument_and_stdin()
        => RunLinkedCommand((cmd, psi) =>
        {
            psi.FileName = "powershell.exe";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(cmd);
        });

    [StorageAndLinkTests.BashFact]
    public void Generated_command_runs_in_git_bash_and_passes_argument_and_stdin()
        => RunLinkedCommand((cmd, psi) =>
        {
            psi.FileName = StorageAndLinkTests.BashFactAttribute.FindBash()!;
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(cmd);
        });

    /// <summary>
    /// 테스트 출력 폴더(런타임 포함 배포)를 특수 문자 이름의 디렉터리 정션으로 가리켜, 생성한 명령을 지정한 셸로 실제 실행한다.
    /// 일부 파일만 복사하면 실행 파일이 런타임을 찾지 못해 설치 안내 창을 띄우므로 복사하지 않는다.
    /// </summary>
    static void RunLinkedCommand(Action<string, ProcessStartInfo> shell)
    {
        var root = Directory.CreateTempSubdirectory();
        var appDir = Path.Combine(root.FullName, HostileFolder);
        try
        {
            CreateJunction(appDir, AppOutputDirectory());
            var exe = Path.Combine(appDir, "AIUsageMonitor.exe");
            // 런타임 없이 실행하면 Windows가 설치 안내 창을 띄우므로, 실행 전에 확인한다.
            Assert.True(File.Exists(exe) && File.Exists(Path.Combine(appDir, "hostfxr.dll")), "앱 빌드 출력(런타임 포함)을 찾지 못했습니다: " + AppOutputDirectory());
            var data = Directory.CreateDirectory(Path.Combine(root.FullName, "data")).FullName;
            var claude = Directory.CreateDirectory(Path.Combine(root.FullName, "claude")).FullName;
            var command = ClaudeStatuslineLink.CurrentCommand(ClaudeStatuslineLink.Link(null, exe).NewSettingsText)!;
            Assert.True(ClaudeStatuslineLink.IsPortableCommand(command));

            var psi = new ProcessStartInfo
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            };
            psi.Environment["AIUSAGEMONITOR_DATA_DIR"] = data;
            psi.Environment["CLAUDE_CONFIG_DIR"] = claude;
            psi.Environment["AIUSAGEMONITOR_STATUSLINE_CHAIN"] = "1";
            shell(command, psi);
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write("""{"model":{"display_name":"Opus"},"rate_limits":{"five_hour":{"used_percentage":42}}}""");
            process.StandardInput.Close();
            if (!process.WaitForExit(30_000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("셸이 끝나지 않았습니다.");
            }
            Assert.True(process.ExitCode == 0, $"exit={process.ExitCode} stderr={stderr.Result}");
            // 브리지 모드가 실행되어(--statusline 전달) stdin의 한도를 읽고 기록했다. 경로 확장이 일어났다면 실행 파일을 찾지 못한다.
            Assert.StartsWith("Opus", stdout.Result);
            Assert.Contains("42%", stdout.Result);
            var record = Directory.GetFiles(data, "claude-statusline.*.json").Single();
            var saved = JsonSerializer.Deserialize(File.ReadAllText(record), BridgeJsonContext.Default.ClaudeBridgeRecord)!;
            Assert.Equal(42, saved.Windows["five_hour"].UsedPercent);
        }
        finally
        {
            // 정션만 지우고(대상 폴더는 건드리지 않음) 나머지를 정리한다.
            if (Directory.Exists(appDir)) Directory.Delete(appDir);
            root.Delete(true);
        }
    }

    /// <summary>
    /// 앱 프로젝트의 빌드 출력. 테스트 출력에 복사된 AIUsageMonitor.exe는 런타임 파일(hostfxr 등)이 없어 단독 실행되지 않는다.
    /// 테스트 출력과 같은 구성/대상(bin\&lt;구성&gt;\net10.0-windows\win-x64)을 앱 프로젝트에서 찾는다.
    /// </summary>
    static string AppOutputDirectory()
    {
        var testBin = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var project = new DirectoryInfo(testBin);
        while (project != null && !File.Exists(Path.Combine(project.FullName, "AIUsageMonitor.Tests.csproj"))) project = project.Parent;
        Assert.NotNull(project);
        return Path.GetFullPath(Path.Combine(project!.FullName, "..", "..", "src", "AIUsageMonitor", Path.GetRelativePath(project.FullName, testBin)));
    }

    static void CreateJunction(string link, string target)
    {
        // 관리자 권한이 필요 없는 정션을 쓴다. 인수는 cmd 따옴표 규칙에 맞춰 직접 구성한다(경로에 " 는 올 수 없음).
        var psi = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(10_000);
        Assert.True(p.ExitCode == 0, "정션 생성 실패: " + p.StandardError.ReadToEnd());
    }

    [Fact]
    public void Previous_command_format_is_still_recognized_and_upgraded_on_relink()
    {
        const string exe = @"C:\Apps\O'Brien\AIUsageMonitor.exe";
        const string legacy = "'C:/Apps/O'\"'\"'Brien/AIUsageMonitor.exe' --statusline";
        Assert.True(ClaudeStatuslineLink.IsOurCommand(legacy, exe));
        Assert.False(ClaudeStatuslineLink.IsPortableCommand(legacy));
        Assert.True(ClaudeStatuslineLink.IsPortableCommand(ClaudeStatuslineLink.BuildCommand(exe)));
        Assert.True(ClaudeStatuslineLink.IsOurCommand(ClaudeStatuslineLink.BuildCommand(exe), exe));
        Assert.True(ClaudeStatuslineLink.IsPortableCommand(ClaudeStatuslineLink.BuildCommand(@"\\server\share\AIUsageMonitor.exe")));

        var id = Guid.NewGuid().ToString("N");
        var settings = new JsonObject { ["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = legacy, ["aiUsageMonitorLinkId"] = id, ["padding"] = 1 } }.ToJsonString();
        var upgraded = ClaudeStatuslineLink.Link(settings, exe);
        Assert.True(upgraded.Changed);
        Assert.Null(upgraded.OriginalStatusLineJson);
        Assert.Equal(id, ClaudeStatuslineLink.LinkId(upgraded.NewSettingsText));
        Assert.Equal(ClaudeStatuslineLink.BuildCommand(exe), ClaudeStatuslineLink.CurrentCommand(upgraded.NewSettingsText));
        Assert.False(ClaudeStatuslineLink.Link(upgraded.NewSettingsText, exe).Changed);
        // 셸이 확장할 문자가 따옴표 밖이나 큰따옴표 안에 있으면 이 앱의 경로로 보지 않는다.
        Assert.False(ClaudeStatuslineLink.IsOurCommand("C:/$HOME/AIUsageMonitor.exe --statusline"));
        Assert.False(ClaudeStatuslineLink.IsOurCommand("\"C:/$(whoami)/AIUsageMonitor.exe\" --statusline"));
    }

    // ── 4. [P2] 로그인 연장 완료 후 인증 상태 재확인 ───────────────────────

    sealed class FakeKeeper : ITokenRefresher
    {
        public bool IsRunning { get; set; }
        public int Starts;
        public void EnsureFreshInBackground() => Starts++;
        public event EventHandler<ClaudeTokenKeeper.Outcome>? AttemptFinished;
        public void Finish(bool refreshed, DateTimeOffset? expiresAfter)
        {
            IsRunning = false;
            AttemptFinished?.Invoke(this, new ClaudeTokenKeeper.Outcome(refreshed, null, expiresAfter, "fake", 0));
        }
    }

    static CollectResult AuthFailure() =>
        CollectResult.Fail(CollectErrorKind.AuthRequired, "Claude Code 로그인 토큰이 만료되었습니다.", SourceKind.ClaudeOAuthUsage);

    [Fact]
    public async Task Successful_renewal_lifts_auth_backoff_and_requests_one_remote_recheck()
    {
        var now = T0;
        var keeper = new FakeKeeper { IsRunning = true };
        var replies = new Queue<CollectResult>(new[] { AuthFailure(), Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 12, T0)) });
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => Task.FromResult(replies.Dequeue()), _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none"), () => now, keeper: keeper);
        var rechecks = 0;
        collector.RemoteRecheckRequested += (_, _) => rechecks++;
        var alerts = new ClaudeAuthAlertGate();

        await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(ClaudeCollector.AuthState.Refreshing, collector.DirectAuthState);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem)); // 연장 중에는 알리지 않음
        Assert.NotNull(collector.RemoteRetryUtc);

        now = T0.AddSeconds(5); // 인증 오류 백오프(30초)가 끝나기 전에 연장이 끝난다
        keeper.Finish(refreshed: true, expiresAfter: T0.AddHours(8));
        Assert.Equal(1, rechecks);
        Assert.Null(collector.RemoteRetryUtc);

        var result = await collector.CollectAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(ClaudeCollector.AuthState.Healthy, collector.DirectAuthState);
        Assert.Empty(replies);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));
    }

    [Fact]
    public async Task Failed_renewal_marks_failure_at_once_and_alerts_only_once_until_healthy()
    {
        var now = T0;
        var keeper = new FakeKeeper { IsRunning = true };
        var direct = 0;
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => { direct++; return Task.FromResult(AuthFailure()); },
            _ => Data(SourceKind.ClaudeStatusline, "a", Window("five_hour", 40, T0)), () => now, keeper: keeper);
        var rechecks = 0;
        collector.RemoteRecheckRequested += (_, _) => rechecks++;
        var alerts = new ClaudeAuthAlertGate();

        await collector.CollectAsync(CancellationToken.None);
        var retry = collector.RemoteRetryUtc;
        keeper.Finish(refreshed: false, expiresAfter: T0.AddMinutes(-1));
        Assert.Equal(ClaudeCollector.AuthState.Failed, collector.DirectAuthState); // 다음 원격 조회를 기다리지 않는다
        Assert.Equal(0, rechecks);
        Assert.Equal(retry, collector.RemoteRetryUtc); // 실패한 연장은 백오프를 풀지 않는다
        Assert.True(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));
        await collector.CollectLocalAsync(CancellationToken.None);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem)); // 한 번만
        Assert.Equal(1, direct);

        // 사용자가 다시 로그인해 정상이 되면 알림이 다시 무장된다.
        collector.UpdateAuthentication(Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 1, T0)), false);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));
        collector.UpdateAuthentication(AuthFailure(), false);
        Assert.True(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));
    }

    [Fact]
    public async Task Renewal_does_not_bypass_retry_after_from_rate_limit()
    {
        var keeper = new FakeKeeper();
        var direct = 0;
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => { direct++; return Task.FromResult(CollectResult.Fail(CollectErrorKind.RateLimited, "retry", SourceKind.ClaudeOAuthUsage, TimeSpan.FromMinutes(10))); },
            _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none"), () => DateTimeOffset.UtcNow, keeper: keeper);
        collector.UpdateAuthentication(AuthFailure(), true); // 이전 조회의 인증 오류로 연장 중이었다
        await using var monitor = new UsageMonitor(new IUsageCollector[] { collector }, () => new AppSettings { ClaudeDirectQuery = true }, false);
        Assert.True(monitor.RefreshAll(false));
        await UntilAsync(() => monitor.Get(ProviderId.Claude).Status == SourceStatus.RateLimited);
        var retry = collector.RemoteRetryUtc;

        keeper.Finish(refreshed: true, expiresAfter: DateTimeOffset.UtcNow.AddHours(8));
        await Task.Delay(300);
        Assert.Equal(1, direct);
        Assert.Equal(retry, collector.RemoteRetryUtc);
        Assert.Equal(retry, monitor.Get(ProviderId.Claude).NextRetryUtc);
    }

    [Fact]
    public async Task Renewal_finishing_during_a_request_is_merged_into_one_follow_up_and_statusline_changes_stay_local()
    {
        var keeper = new FakeKeeper { IsRunning = true };
        var firstReply = new TaskCompletionSource<CollectResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var direct = 0;
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => Interlocked.Increment(ref direct) == 1 ? firstReply.Task : Task.FromResult(Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 12, DateTimeOffset.UtcNow))),
            _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none"), () => DateTimeOffset.UtcNow, keeper: keeper);
        await using var monitor = new UsageMonitor(new IUsageCollector[] { collector }, () => new AppSettings { ClaudeDirectQuery = true }, false);

        Assert.True(monitor.RefreshAll(false));
        await UntilAsync(() => Volatile.Read(ref direct) == 1);
        keeper.Finish(refreshed: true, expiresAfter: DateTimeOffset.UtcNow.AddHours(8)); // 요청 진행 중에 연장 완료
        firstReply.SetResult(AuthFailure()); // 연장 전 토큰으로 받은 인증 오류

        await UntilAsync(() => collector.DirectAuthState == ClaudeCollector.AuthState.Healthy && monitor.Get(ProviderId.Claude).Status == SourceStatus.Ok);
        await Task.Delay(300);
        Assert.Equal(2, Volatile.Read(ref direct)); // 후속 확인은 정확히 한 번

        // 일반 상태줄 변경 이벤트는 원격 조회를 하지 않는다.
        collector.NotifyBridgeChanged();
        collector.NotifyBridgeChanged();
        await Task.Delay(2200); // 이벤트 묶음 대기(1.5초)보다 길게
        Assert.Equal(2, Volatile.Read(ref direct));
        Assert.Equal(2, keeper.Starts); // 연장 필요 여부 확인도 원격 조회 두 번에서만 했다
    }

    [Fact]
    public async Task Startup_expired_access_token_marks_refreshing_immediately_without_login_prompt()
    {
        var now = T0;
        var login = ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"expired","refreshToken":"valid","expiresAt":0}}""");
        var releaseRenewal = new TaskCompletionSource<ClaudeTokenKeeper.Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keeper = new ClaudeTokenKeeper(() => Volatile.Read(ref login), () => now, (_, _, _) => releaseRenewal.Task);
        var replies = new Queue<CollectResult>(new[]
        {
            CollectResult.Fail(CollectErrorKind.AuthRequired, ClaudeLogin.SignInMessage, SourceKind.ClaudeOAuthUsage),
            Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 15, T0)),
        });
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => Task.FromResult(replies.Dequeue()),
            _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none", SourceKind.ClaudeStatusline),
            () => now, keeper: keeper, readLogin: () => Volatile.Read(ref login));
        var rechecks = 0;
        collector.RemoteRecheckRequested += (_, _) => rechecks++;
        var alerts = new ClaudeAuthAlertGate();

        // 동기 즉시 실패하는 첫 조회에서도 백그라운드 연장이 시작된 직후부터 Refreshing으로 판정되어 알림이 뜨지 않아야 한다.
        var first = await collector.CollectAsync(CancellationToken.None);
        Assert.True(keeper.IsRunning);
        Assert.Equal(ClaudeCollector.AuthState.Refreshing, collector.DirectAuthState);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));

        // 1) 데이터 없음: 로그인 필요 대신 확인 중으로 표시되고 액션 버튼이 없어야 한다.
        var emptySnap = Apply(first);
        var card = new ProviderCardViewModel(ProviderId.Claude);
        card.Update(emptySnap, now, TimeZoneInfo.Utc, true, true, claudeLoginNeeded: false, claudeAuthRefreshing: true);
        Assert.Equal("확인 중", card.StatusText);
        Assert.True(card.IsRefreshing);
        Assert.False(card.HasAction);
        Assert.DoesNotContain("다시 로그인", card.EmptyMessage);
        Assert.Contains("확인 중", TrayText.Tooltip(new[] { emptySnap }, now, claudeAuthRefreshing: true));

        // 2) 캐시 데이터 있음: 배너나 로그인 필요 배지 없이 마지막 확인값을 조용히 유지한다.
        var cachedSnap = Apply(Data(SourceKind.ClaudeOAuthUsage, "a", Window("five_hour", 10, T0.AddMinutes(-5))), first);
        card.Update(cachedSnap, now, TimeZoneInfo.Utc, true, true, claudeLoginNeeded: false, claudeAuthRefreshing: true);
        Assert.Equal("확인 중", card.StatusText);
        Assert.False(card.HasBanner);
        Assert.False(card.HasAction);

        // 3) 상태줄 대체 데이터에 원격 실패 문구가 붙은 경우에도 자동 갱신 중에는 배너를 숨긴다.
        var statuslineFallback = Apply(Data(SourceKind.ClaudeStatusline, "a", Window("five_hour", 12, T0)) with
        {
            Message = "계정 직접 조회 실패: " + ClaudeLogin.SignInMessage,
            RetryError = CollectErrorKind.AuthRequired,
        });
        card.Update(statuslineFallback, now, TimeZoneInfo.Utc, true, true, claudeLoginNeeded: false, claudeAuthRefreshing: true);
        Assert.False(card.HasBanner);
        Assert.False(card.HasAction);

        // 몇 초 뒤 토큰 연장이 끝나면 원격 재확인이 요청되고 정상 상태로 전환된다.
        Volatile.Write(ref login, ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"fresh","refreshToken":"valid","expiresAt":4102444800000}}"""));
        releaseRenewal.SetResult(new ClaudeTokenKeeper.Outcome(true, T0.AddHours(-1), T0.AddHours(8), "refreshed", 100));
        await UntilAsync(() => Volatile.Read(ref rechecks) == 1);
        Assert.False(keeper.IsRunning);

        var second = await collector.CollectAsync(CancellationToken.None);
        Assert.True(second.Success);
        Assert.Equal(ClaudeCollector.AuthState.Healthy, collector.DirectAuthState);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));
    }

    [Fact]
    public async Task Startup_renewal_failure_raises_auth_state_changed_and_alerts_once()
    {
        var now = T0;
        var login = ClaudeLogin.Parse("""{"claudeAiOauth":{"accessToken":"expired","refreshToken":"valid","expiresAt":0}}""");
        var releaseRenewal = new TaskCompletionSource<ClaudeTokenKeeper.Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keeper = new ClaudeTokenKeeper(() => login, () => now, (_, _, _) => releaseRenewal.Task);
        await using var collector = new ClaudeCollector(() => new AppSettings { ClaudeDirectQuery = true },
            (_, _) => Task.FromResult(CollectResult.Fail(CollectErrorKind.AuthRequired, ClaudeLogin.SignInMessage, SourceKind.ClaudeOAuthUsage)),
            _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none", SourceKind.ClaudeStatusline),
            () => now, keeper: keeper, readLogin: () => login);
        var stateChanges = 0;
        collector.AuthStateChanged += (_, _) => Interlocked.Increment(ref stateChanges);
        var alerts = new ClaudeAuthAlertGate();

        await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(ClaudeCollector.AuthState.Refreshing, collector.DirectAuthState);
        Assert.False(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));

        releaseRenewal.SetResult(new ClaudeTokenKeeper.Outcome(false, T0.AddHours(-1), T0.AddHours(-1), "failed", 100));
        await UntilAsync(() => Volatile.Read(ref stateChanges) == 1);
        Assert.Equal(ClaudeCollector.AuthState.Failed, collector.DirectAuthState);
        Assert.True(alerts.ShouldNotify(collector.DirectAuthState, collector.DirectQueryProblem));
    }
}
