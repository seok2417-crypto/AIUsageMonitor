using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Tests;

public class TimeTextTests
{
    static readonly TimeZoneInfo Seoul = TimeZoneInfo.FindSystemTimeZoneById("Korea Standard Time");

    [Fact]
    public void Today_tomorrow_and_dates_in_seoul_time()
    {
        var now = DateTimeOffset.Parse("2026-10-25T06:00:00Z"); // 15:00 KST
        Assert.Equal("오늘 18:40", TimeText.ClockLabel(DateTimeOffset.Parse("2026-10-25T09:40:00Z"), now, Seoul));
        Assert.Equal("내일 00:10", TimeText.ClockLabel(DateTimeOffset.Parse("2026-10-25T15:10:00Z"), now, Seoul)); // UTC로는 같은 날
        Assert.Equal("10월 28일 (수) 09:00", TimeText.ClockLabel(DateTimeOffset.Parse("2026-10-28T00:00:00Z"), now, Seoul));
        Assert.Equal("2027년 1월 2일 09:00", TimeText.ClockLabel(DateTimeOffset.Parse("2027-01-02T00:00:00Z"), now, Seoul));
    }

    [Fact]
    public void Countdown_never_shows_zero_and_handles_boundaries()
    {
        var now = DateTimeOffset.Parse("2026-10-25T06:00:00Z");
        Assert.Equal("1분 이내", TimeText.Countdown(now.AddSeconds(5), now));
        Assert.Equal("2분 후", TimeText.Countdown(now.AddSeconds(61), now));
        Assert.Equal("2시간 40분 후", TimeText.Countdown(now.AddMinutes(160), now));
        Assert.Equal("3시간 후", TimeText.Countdown(now.AddHours(3), now));
        Assert.Equal("2일 1시간 후", TimeText.Countdown(now.AddHours(49), now));
        Assert.Equal("초기화 확인 중", TimeText.Countdown(now, now));
        Assert.Equal("초기화 확인 중", TimeText.Countdown(now.AddMinutes(-3), now));
    }

    [Fact]
    public void Reset_line_combines_clock_and_remaining_and_never_claims_zero_after_reset()
    {
        var now = DateTimeOffset.Parse("2026-10-25T07:00:00Z"); // 16:00 KST
        Assert.Equal("초기화 오늘 18:40 · 2시간 40분 후", TimeText.ResetLine(now.AddMinutes(160), now, Seoul));
        Assert.Contains("새 값 확인 중", TimeText.ResetLine(now.AddMinutes(-1), now, Seoul));
        Assert.Equal("초기화 시각 정보 없음", TimeText.ResetLine(null, now, Seoul));
    }

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(0.4, "0.4")]
    [InlineData(23.5, "24")]
    [InlineData(99.6, "99")]
    [InlineData(100.0, "100")]
    [InlineData(104.2, "104")]
    public void Percent_formatting(double v, string expected) => Assert.Equal(expected, TimeText.Percent(v));

    [Fact]
    public void Null_percent_is_dash() => Assert.Equal("—", TimeText.Percent(null));
}

public class StateMachineTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-10-25T00:00:00Z");
    static UsageWindow W(double? used, string id = "w") => new() { Id = id, DisplayName = id, UsedPercent = used, ObservedAtUtc = T0 };
    static CollectResult Ok(string acc, double used, DateTimeOffset at) =>
        CollectResult.Ok(SourceKind.CodexAppServer, new AccountInfo { Key = acc }, new[] { W(used) }, at);

    [Fact]
    public void Late_older_response_does_not_overwrite_newer()
    {
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Codex, SourceStatus.Loading));
        var s1 = sm.BeginRequest();
        var s2 = sm.BeginRequest();
        Assert.True(sm.Apply(s2, Ok("a", 50, T0.AddSeconds(2)), T0.AddSeconds(2)));
        Assert.False(sm.Apply(s1, Ok("a", 10, T0.AddSeconds(1)), T0.AddSeconds(3)));
        Assert.Equal(50, sm.Current.Windows[0].UsedPercent);
    }

    [Fact]
    public void Failure_keeps_last_known_values_without_rewriting_observed_time()
    {
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Codex, SourceStatus.Loading));
        sm.Apply(sm.BeginRequest(), Ok("a", 42, T0), T0);
        sm.Apply(sm.BeginRequest(), CollectResult.Fail(CollectErrorKind.Network, "x"), T0.AddMinutes(5));
        var s = sm.Current;
        Assert.Equal(SourceStatus.Failed, s.Status);
        Assert.True(s.IsLastKnown);
        Assert.Equal(42, s.Windows[0].UsedPercent);
        Assert.Equal(T0, s.ObservedAtUtc);
        Assert.NotNull(s.NextRetryUtc);
    }

    [Fact]
    public void Account_switch_replaces_data_entirely()
    {
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Codex, SourceStatus.Loading));
        sm.Apply(sm.BeginRequest(), CollectResult.Ok(SourceKind.CodexAppServer, new AccountInfo { Key = "a" }, new[] { W(90, "x"), W(80, "y") }, T0), T0);
        sm.Apply(sm.BeginRequest(), CollectResult.Ok(SourceKind.CodexAppServer, new AccountInfo { Key = "b" }, new[] { W(5, "x") }, T0.AddMinutes(1)), T0.AddMinutes(1));
        Assert.Single(sm.Current.Windows);
        Assert.Equal("b", sm.Current.Account!.Key);
    }

    [Fact]
    public void Failure_from_a_different_account_drops_cached_numbers()
    {
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        sm.Apply(sm.BeginRequest(), Ok("a", 70, T0), T0);
        sm.Apply(sm.BeginRequest(), new CollectResult { Error = CollectErrorKind.Other, Message = "m", Account = new AccountInfo { Key = "b" } }, T0.AddMinutes(1));
        Assert.Empty(sm.Current.Windows);
    }

    [Fact]
    public void Not_configured_clears_numbers()
    {
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        sm.Apply(sm.BeginRequest(), Ok("a", 70, T0), T0);
        sm.Apply(sm.BeginRequest(), CollectResult.Fail(CollectErrorKind.NotConfigured, "m"), T0.AddMinutes(1));
        Assert.False(sm.Current.HasData);
    }

    [Fact]
    public void Stale_is_separate_from_failure()
    {
        var s = new ProviderSnapshot { Provider = ProviderId.Codex, Source = SourceKind.CodexAppServer, Status = SourceStatus.Ok, ObservedAtUtc = T0, Windows = new[] { W(1) } };
        Assert.Equal(SourceStatus.Ok, ProviderStateMachine.EffectiveStatus(s, T0.AddMinutes(9)));
        Assert.Equal(SourceStatus.Stale, ProviderStateMachine.EffectiveStatus(s, T0.AddMinutes(11)));
        var claude = s with { Source = SourceKind.ClaudeStatusline };
        Assert.Equal(SourceStatus.Ok, ProviderStateMachine.EffectiveStatus(claude, T0.AddMinutes(25)));
    }

    [Fact]
    public void Restored_cache_is_marked_last_known()
    {
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Codex, SourceStatus.Loading));
        sm.Restore(new ProviderSnapshot { Provider = ProviderId.Codex, Status = SourceStatus.Ok, Windows = new[] { W(3) }, ObservedAtUtc = T0 });
        Assert.True(sm.Current.IsLastKnown);
    }

    [Fact]
    public void Backoff_grows_with_cap_and_honours_retry_after()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), Backoff.Next(1, null));
        Assert.Equal(TimeSpan.FromSeconds(60), Backoff.Next(2, null));
        Assert.Equal(Backoff.Cap, Backoff.Next(20, null));
        Assert.Equal(TimeSpan.FromSeconds(90), Backoff.Next(1, TimeSpan.FromSeconds(90)));
        Assert.Equal(TimeSpan.FromHours(6), Backoff.Next(1, TimeSpan.FromDays(3)));
    }
}

public class NotificationPolicyTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-10-25T00:00:00Z");
    static readonly AlertSettings On = AlertSettings.Default;

    static ProviderSnapshot Snap(double used, DateTimeOffset? reset, string acc = "a", bool lastKnown = false) => new()
    {
        Provider = ProviderId.Codex, Status = SourceStatus.Ok, IsLastKnown = lastKnown,
        Account = new AccountInfo { Key = acc },
        Windows = new[] { new UsageWindow { Id = "w", DisplayName = "5시간 한도", UsedPercent = used, ResetsAtUtc = reset } },
    };

    [Fact]
    public void First_sight_at_high_usage_gives_one_alert_not_a_backlog()
    {
        var st = new NotificationState();
        var ev = NotificationPolicy.Evaluate(st, Snap(97, T0.AddHours(2)), On, T0);
        var a = Assert.Single(ev);
        Assert.Equal(95, a.Threshold);
        Assert.True(a.Initial);
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(98, T0.AddHours(2)), On, T0.AddMinutes(1)));
    }

    [Fact]
    public void Thresholds_fire_once_each_in_order()
    {
        var st = new NotificationState();
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(50, T0.AddHours(2)), On, T0));
        Assert.Equal(80, Assert.Single(NotificationPolicy.Evaluate(st, Snap(81, T0.AddHours(2)), On, T0.AddMinutes(1))).Threshold);
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(85, T0.AddHours(2)), On, T0.AddMinutes(2)));
        Assert.Equal(95, Assert.Single(NotificationPolicy.Evaluate(st, Snap(96, T0.AddHours(2)), On, T0.AddMinutes(3))).Threshold);
    }

    [Fact]
    public void Reset_requires_new_data_and_rearms_thresholds()
    {
        var st = new NotificationState();
        var reset = T0.AddHours(1);
        NotificationPolicy.Evaluate(st, Snap(90, reset), On, T0);
        // 초기화 시각이 지났지만 아직 새 데이터가 같은 값이면 초기화로 보지 않는다.
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(90, reset), On, reset.AddMinutes(1)));
        var ev = NotificationPolicy.Evaluate(st, Snap(2, reset.AddHours(5)), On, reset.AddMinutes(2));
        Assert.Equal(AlertKind.Reset, Assert.Single(ev).Kind);
        Assert.Equal(80, Assert.Single(NotificationPolicy.Evaluate(st, Snap(82, reset.AddHours(5)), On, reset.AddHours(2))).Threshold);
    }

    [Fact]
    public void Small_drop_before_reset_time_is_not_a_reset()
    {
        var st = new NotificationState();
        NotificationPolicy.Evaluate(st, Snap(90, T0.AddHours(3)), On, T0);
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(88, T0.AddHours(3)), On, T0.AddMinutes(5)));
    }

    [Fact]
    public void Cached_data_and_disabled_settings_do_not_notify_but_state_advances()
    {
        var st = new NotificationState();
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(99, null, lastKnown: true), On, T0));
        var off = new AlertSettings(false, false, new[] { 80, 95 });
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(99, null), off, T0));
        Assert.Empty(NotificationPolicy.Evaluate(st, Snap(99, null), On, T0.AddMinutes(1))); // 다시 켜도 과거 임계점 재발송 없음
    }

    [Fact]
    public void Accounts_are_tracked_separately()
    {
        var st = new NotificationState();
        Assert.Single(NotificationPolicy.Evaluate(st, Snap(85, null, "a"), On, T0));
        Assert.Single(NotificationPolicy.Evaluate(st, Snap(85, null, "b"), On, T0));
    }
}

public class ViewModelTests
{
    static readonly TimeZoneInfo Seoul = TimeZoneInfo.FindSystemTimeZoneById("Korea Standard Time");
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-25T07:00:00Z");

    [Fact]
    public void Bar_length_matches_number_and_remaining()
    {
        var vm = new WindowViewModel();
        vm.Update(new UsageWindow { Id = "w", DisplayName = "5시간 한도", UsedPercent = 39, ResetsAtUtc = Now.AddMinutes(160) }, true, Now, Seoul, Now);
        Assert.Equal("39", vm.PercentText);
        Assert.Equal(0.39, vm.Fraction, 6);
        Assert.Equal("잔여 61%", vm.RemainingText);
        Assert.Equal("오늘 18:40", vm.ResetClock);
        Assert.Equal("2시간 40분 후", vm.ResetCountdown);
        Assert.False(vm.HasWarning);
    }

    [Fact]
    public void Over_100_is_shown_as_is_with_full_bar_and_text_warning()
    {
        var vm = new WindowViewModel();
        vm.Update(new UsageWindow { Id = "w", DisplayName = "지출 한도", UsedPercent = 104 }, true, Now, Seoul, Now);
        Assert.Equal("104", vm.PercentText);
        Assert.Equal(1.0, vm.Fraction);
        Assert.Equal("잔여 0%", vm.RemainingText);
        Assert.Equal("한도 도달", vm.WarningText);
    }

    [Fact]
    public void Unknown_percent_is_not_zero()
    {
        var vm = new WindowViewModel();
        vm.Update(new UsageWindow { Id = "w", DisplayName = "x", UsedPercent = null }, true, Now, Seoul, Now);
        Assert.Equal("—", vm.PercentText);
        Assert.False(vm.HasPercent);
        Assert.Equal("잔여 정보 없음", vm.RemainingText);
    }

    [Fact]
    public void Passed_reset_keeps_number_and_says_checking()
    {
        var vm = new WindowViewModel();
        vm.Update(new UsageWindow { Id = "w", DisplayName = "x", UsedPercent = 76, ResetsAtUtc = Now.AddMinutes(-2) }, true, Now, Seoul, Now);
        Assert.Equal("76", vm.PercentText);
        Assert.Equal("초기화 확인 중", vm.ResetCountdown);
    }

    [Fact]
    public void Card_masks_email_and_flags_last_known()
    {
        var card = new ProviderCardViewModel(ProviderId.Codex);
        card.Update(new ProviderSnapshot
        {
            Provider = ProviderId.Codex, Source = SourceKind.CodexAppServer, Status = SourceStatus.Failed, IsLastKnown = true,
            Account = new AccountInfo { Email = "user1234@example.com", Plan = "Plus" },
            Windows = new[] { new UsageWindow { Id = "w", DisplayName = "5시간 한도", UsedPercent = 10 } }, ObservedAtUtc = Now.AddMinutes(-20),
        }, Now, Seoul, false, false);
        Assert.DoesNotContain("user1234", card.AccountLine);
        Assert.StartsWith("Plus · us", card.AccountLine);
        Assert.True(card.IsLastKnown);
        Assert.Contains("마지막 확인값", card.CheckedText);
        Assert.True(card.HasBanner);
    }

    [Fact]
    public void Tooltip_respects_os_limit()
    {
        var snaps = new[]
        {
            new ProviderSnapshot { Provider = ProviderId.Codex, Status = SourceStatus.Ok, ObservedAtUtc = Now, Source = SourceKind.CodexAppServer,
                Windows = new[] { new UsageWindow { Id = "a", DisplayName = "5시간 한도", DurationMinutes = 300, UsedPercent = 39 }, new UsageWindow { Id = "b", DisplayName = "주간", DurationMinutes = 10080, UsedPercent = 36 } } },
            ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.NotConfigured),
        };
        var t = TrayText.Tooltip(snaps, Now);
        Assert.True(t.Length <= 127);
        Assert.Contains("Codex 5시간 39% · 주간 36%", t);
        Assert.Contains("Claude 연결 필요", t);
    }
}

public class StorageAndLinkTests
{
    [Fact]
    public void Corrupt_json_is_set_aside_and_defaults_used()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "settings.json");
        File.WriteAllText(path, "{ this is not json");
        var s = JsonStore.Load(path, () => new AppSettings());
        Assert.True(s.UsageAlerts);
        Assert.True(File.Exists(path + ".corrupt"));
        JsonStore.Save(path, new AppSettings { Theme = AppTheme.Dark });
        Assert.Equal(AppTheme.Dark, JsonStore.Load(path, () => new AppSettings()).Theme);
        dir.Delete(true);
    }

    [Fact]
    public void Snapshot_cache_round_trips()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "c.json");
        var snap = new ProviderSnapshot { Provider = ProviderId.Claude, Status = SourceStatus.Ok, Windows = new[] { new UsageWindow { Id = "five_hour", DisplayName = "5시간 한도", UsedPercent = 12.5 } } };
        JsonStore.Save(path, new SnapshotCache { Snapshots = { snap } });
        var back = JsonStore.Load(path, () => new SnapshotCache());
        Assert.Equal(12.5, back.Snapshots[0].Windows[0].UsedPercent);
        dir.Delete(true);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"snapshots":null}""")]
    [InlineData("""{"snapshots":[null]}""")]
    [InlineData("""{"snapshots":[{"provider":"Claude","windows":null}]}""")]
    public void Invalid_snapshot_cache_is_set_aside_and_defaults_used(string json)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "snapshots.json");
        try
        {
            File.WriteAllText(path, json);
            var cache = JsonStore.Load(path, () => new SnapshotCache());
            Assert.Empty(cache.Snapshots);
            Assert.False(File.Exists(path));
            Assert.Equal(json, File.ReadAllText(path + ".corrupt"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Null_notification_and_history_collections_are_set_aside()
    {
        var dir = Directory.CreateTempSubdirectory();
        var notifications = Path.Combine(dir.FullName, "notifications.json");
        var history = Path.Combine(dir.FullName, "history.json");
        try
        {
            File.WriteAllText(notifications, """{"windows":null}""");
            File.WriteAllText(history, """{"items":null}""");
            Assert.Empty(JsonStore.Load(notifications, () => new NotificationState()).Windows);
            Assert.Empty(JsonStore.Load(history, () => new AlertHistory()).Items);
            Assert.True(File.Exists(notifications + ".corrupt"));
            Assert.True(File.Exists(history + ".corrupt"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("""{"type":"command","command":"bash ~/.claude/sl.sh","padding":2}""")]
    [InlineData("null")]
    public void Statusline_backup_excludes_secrets_and_preserves_restore(string statusLineJson)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "settings.json");
        var backupDir = Path.Combine(dir.FullName, "backups");
        var settings = $$"""{"env":{"API_KEY":"secret-api-key","TOKEN":"secret-token"},"model":"opus","statusLine":{{statusLineJson}}}""";
        try
        {
            File.WriteAllText(path, settings);
            ClaudeLinkService.Backup(path, backupDir);
            var backup = File.ReadAllText(Assert.Single(Directory.GetFiles(backupDir)));
            Assert.DoesNotContain("secret-api-key", backup);
            Assert.DoesNotContain("secret-token", backup);
            var root = JsonNode.Parse(backup)!.AsObject();
            Assert.Equal("statusLine", Assert.Single(root).Key);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(statusLineJson), root["statusLine"]));

            var linked = ClaudeStatuslineLink.Link(settings, @"C:\Apps\AIUsageMonitor.exe");
            var restored = ClaudeStatuslineLink.Unlink(linked.NewSettingsText, root["statusLine"]?.ToJsonString());
            var expected = JsonNode.Parse(settings)!.AsObject();
            if (statusLineJson == "null") expected.Remove("statusLine");
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(restored.NewSettingsText)));
            Assert.Contains("secret-api-key", restored.NewSettingsText);
            Assert.Contains("secret-token", restored.NewSettingsText);
        }
        finally { dir.Delete(true); }
    }

    [BashFact]
    public void Command_quotes_shell_expansions_and_single_quotes_in_executable_path()
    {
        var bash = BashFactAttribute.FindBash();
        Assert.NotNull(bash);
        const string path = @"C:\Apps\$(whoami)`whoami`$HOME\O'Brien\AIUsageMonitor.exe";
        var linked = ClaudeStatuslineLink.Link(null, path);
        var psi = new ProcessStartInfo(bash)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("set -- " + ClaudeStatuslineLink.CurrentCommand(linked.NewSettingsText) + "; printf '%s\\n' \"$#\" \"$1\" \"$2\"");
        using var process = Process.Start(psi)!;
        if (!process.WaitForExit(5000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("Bash did not exit.");
        }
        Assert.Equal(0, process.ExitCode);
        Assert.Equal($"2\n{path.Replace('\\', '/')}\n--statusline\n", process.StandardOutput.ReadToEnd().Replace("\r\n", "\n"));
    }

    [Fact]
    public void Link_preserves_existing_statusline_and_other_settings_and_unlink_restores()
    {
        const string settings = """{"model":"opus","statusLine":{"type":"command","command":"bash ~/.claude/sl.sh","padding":2}}""";
        var linked = ClaudeStatuslineLink.Link(settings, @"C:\Apps\AIUsageMonitor\AIUsageMonitor.exe");
        Assert.True(linked.Changed);
        Assert.Contains("bash ~/.claude/sl.sh", linked.OriginalStatusLineJson);
        Assert.Contains("\"model\": \"opus\"", linked.NewSettingsText);
        // 첫 부분을 따옴표 없이 두어 PowerShell에서도 문자열 식이 아닌 명령으로 실행된다.
        Assert.Equal("C:/'Apps/AIUsageMonitor/AIUsageMonitor.exe' --statusline", ClaudeStatuslineLink.CurrentCommand(linked.NewSettingsText));
        Assert.DoesNotContain("u0022", linked.NewSettingsText); // 따옴표가 유니코드 이스케이프로 저장되지 않음
        Assert.Contains("\"padding\": 2", linked.NewSettingsText);
        Assert.True(ClaudeStatuslineLink.IsOurCommand(ClaudeStatuslineLink.CurrentCommand(linked.NewSettingsText)));

        // 재연동은 원본을 덮어쓰지 않는다.
        var again = ClaudeStatuslineLink.Link(linked.NewSettingsText, @"C:\Apps\AIUsageMonitor\AIUsageMonitor.exe");
        Assert.False(again.Changed);
        Assert.Null(again.OriginalStatusLineJson);

        var restored = ClaudeStatuslineLink.Unlink(linked.NewSettingsText, linked.OriginalStatusLineJson);
        Assert.Equal("bash ~/.claude/sl.sh", ClaudeStatuslineLink.CurrentCommand(restored.NewSettingsText));
    }

    [Fact]
    public void Link_on_missing_settings_and_unlink_removes()
    {
        var linked = ClaudeStatuslineLink.Link(null, @"D:\x\AIUsageMonitor.exe");
        Assert.Null(linked.OriginalStatusLineJson);
        var un = ClaudeStatuslineLink.Unlink(linked.NewSettingsText, null);
        Assert.Null(ClaudeStatuslineLink.CurrentCommand(un.NewSettingsText));
    }

    [Fact]
    public void Unlink_leaves_user_changed_statusline_alone()
    {
        var un = ClaudeStatuslineLink.Unlink("""{"statusLine":{"type":"command","command":"my-own"}}""", null);
        Assert.False(un.Changed);
    }

    [Fact]
    public void Invalid_settings_json_is_not_overwritten()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => ClaudeStatuslineLink.Link("{not json", @"C:\a\AIUsageMonitor.exe"));
    }

    [Fact]
    public void Email_masking()
    {
        Assert.Equal("us••••••@example.com", Privacy.MaskEmail("user1234@example.com"));
        Assert.Equal("a•••@b.c", Privacy.MaskEmail("ab@b.c"));
        Assert.Equal("", Privacy.MaskEmail(null));
    }

    internal sealed class BashFactAttribute : FactAttribute
    {
        public BashFactAttribute()
        {
            // xUnit v2 supports conditional skips through FactAttribute.Skip at discovery.
            if (FindBash() is null)
                Skip = "Bash was not found on PATH or in common Git Bash locations.";
        }

        public static string? FindBash()
        {
            var directories = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => directory.Trim().Trim('"'))
                .Where(directory => directory.Length > 0)
                .ToArray();

            foreach (var directory in directories)
            {
                var candidate = Path.Combine(directory, "bash.exe");
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }

            foreach (var (variable, relativePath) in new[]
            {
                ("ProgramFiles", @"Git\bin\bash.exe"),
                ("ProgramFiles(x86)", @"Git\bin\bash.exe"),
                ("LocalAppData", @"Programs\Git\bin\bash.exe"),
            })
            {
                var root = Environment.GetEnvironmentVariable(variable);
                if (string.IsNullOrWhiteSpace(root)) continue;
                var candidate = Path.Combine(root, relativePath);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }

            foreach (var directory in directories)
            {
                if (!File.Exists(Path.Combine(directory, "git.exe"))) continue;
                // Git exposes git.exe from cmd or mingw64/bin, depending on PATH.
                foreach (var relativePath in new[] { @"..\bin\bash.exe", @"..\..\bin\bash.exe" })
                {
                    var candidate = Path.GetFullPath(Path.Combine(directory, relativePath));
                    if (File.Exists(candidate)) return candidate;
                }
            }

            return null;
        }
    }
}

public class PopupGeometryTests
{
    static PopupGeometry.PixelRect R(int l, int t, int r, int b) => new(l, t, r, b);

    [Fact]
    public void Bottom_taskbar_places_above_and_inside_work_area()
    {
        var (x, y) = PopupGeometry.ComputePopupPosition(1900, 1060, R(0, 0, 1920, 1080), R(0, 0, 1920, 1032), 460, 600, 0);
        Assert.True(x + 460 <= 1920);
        Assert.Equal(1032 - 600, y);
    }

    [Fact]
    public void Top_and_left_taskbars()
    {
        var (_, yTop) = PopupGeometry.ComputePopupPosition(1800, 10, R(0, 0, 1920, 1080), R(0, 48, 1920, 1080), 400, 500, 0);
        Assert.Equal(48, yTop);
        var (xLeft, _) = PopupGeometry.ComputePopupPosition(20, 900, R(0, 0, 1920, 1080), R(60, 0, 1920, 1080), 400, 500, 0);
        Assert.Equal(60, xLeft);
    }

    [Fact]
    public void Secondary_monitor_with_negative_coordinates_and_autohide()
    {
        var mon = R(-2560, 0, 0, 1440);
        var (x, y) = PopupGeometry.ComputePopupPosition(-10, 1435, mon, mon, 690, 900, 0);
        Assert.InRange(x, -2560, -690);
        Assert.True(y + 900 <= 1440 - 56);
    }

    [Fact]
    public void Popup_taller_than_work_area_stays_at_top()
    {
        var (_, y) = PopupGeometry.ComputePopupPosition(100, 700, R(0, 0, 1280, 720), R(0, 0, 1280, 680), 400, 900, 0);
        Assert.Equal(0, y);
    }
}

public class TokenKeeperTests
{
    [Fact]
    public void Trust_prompt_is_detected_through_cursor_moves_and_colors()
    {
        var esc = (char)27;
        var screen = $"{esc}[2;1H{esc}[38;5;246m❯ No, exit{esc}[0m{esc}[3;3HYes,{esc}[1CI{esc}[1Ctrust{esc}[1Cthis{esc}[1Cfolder{esc}]0;title\a";
        Assert.Contains("Yes,Itrustthisfolder", AIUsageMonitor.Services.ClaudeTokenKeeper.Normalize(screen));
        Assert.DoesNotContain("Yes,Itrustthisfolder", AIUsageMonitor.Services.ClaudeTokenKeeper.Normalize("Do you trust the authors?"));
    }
}
