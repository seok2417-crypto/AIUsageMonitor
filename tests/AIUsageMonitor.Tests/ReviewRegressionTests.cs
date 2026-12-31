using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Tests;

public class ReviewRegressionTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-10-25T00:00:00Z");

    static CollectResult Data(double used, DateTimeOffset at, SourceKind source = SourceKind.ClaudeStatusline) =>
        CollectResult.Ok(source, new AccountInfo { Key = "a" }, new[]
        {
            new UsageWindow { Id = "w", DisplayName = "한도", UsedPercent = used, ObservedAtUtc = at, ResetsAtUtc = at.AddHours(5) },
        }, at);

    static ProviderSnapshot Snapshot(CollectResult result) => new()
    {
        Provider = ProviderId.Claude, Status = SourceStatus.Ok, Source = result.Source,
        Account = result.Account, Windows = result.Windows, ObservedAtUtc = result.ObservedAtUtc,
    };

    static async Task UntilAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(20, timeout.Token);
    }

    [Fact]
    public async Task Original_command_timeout_covers_blocked_stdin_and_kills_descendants()
    {
        var dir = Directory.CreateTempSubdirectory();
        var pids = Path.Combine(dir.FullName, "pids.txt");
        var script = $"$child = Start-Process powershell.exe -WindowStyle Hidden -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60' -PassThru; [IO.File]::WriteAllLines('{pids}', [string[]]@($PID, $child.Id)); Start-Sleep -Seconds 60";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        try
        {
            var timer = Stopwatch.StartNew();
            Assert.Null(await StatuslineBridge.ExecuteOriginalAsync(psi, new string('x', 2_000_000), TimeSpan.FromSeconds(3)));
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8));
            Assert.True(File.Exists(pids));
            foreach (var id in File.ReadAllLines(pids).Select(int.Parse))
                await UntilAsync(() => Exited(id));
        }
        finally
        {
            if (File.Exists(pids))
                foreach (var id in File.ReadAllLines(pids).Select(int.Parse))
                    try { using var child = Process.GetProcessById(id); if (!child.HasExited) child.Kill(true); } catch (ArgumentException) { }
            dir.Delete(true);
        }
    }

    static bool Exited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }

    [Fact]
    public void Renamed_executable_relinks_without_wrapping_itself_and_keeps_original()
    {
        const string original = """{"statusLine":{"type":"command","command":"original"}}""";
        var first = ClaudeStatuslineLink.Link(original, @"C:\Tools\usage.exe");
        var again = ClaudeStatuslineLink.Link(first.NewSettingsText, @"c:\tools\.\USAGE.exe");
        Assert.False(again.Changed);
        Assert.Null(again.OriginalStatusLineJson);
        Assert.True(ClaudeStatuslineLink.IsOurCommand("\"C:\\Tools\\usage.exe\" --statusline", @"c:\tools\usage.exe"));
        Assert.False(ClaudeStatuslineLink.IsOurCommand("'C:/AIUsageMonitor/other.exe' --statusline"));
        Assert.False(ClaudeStatuslineLink.IsOurCommand("'C:/Tools/usage.exe' --statusline extra", @"C:\Tools\usage.exe"));
        var moved = ClaudeStatuslineLink.Link(first.NewSettingsText, @"D:\Moved\meter.exe");
        Assert.Null(moved.OriginalStatusLineJson);
        Assert.Equal(ClaudeStatuslineLink.LinkId(first.NewSettingsText), ClaudeStatuslineLink.LinkId(moved.NewSettingsText));
        Assert.Equal("original", ClaudeStatuslineLink.CurrentCommand(ClaudeStatuslineLink.Unlink(moved.NewSettingsText, first.OriginalStatusLineJson).NewSettingsText));
    }

    [Fact]
    public void Edited_command_is_preserved_even_when_the_link_id_property_remains()
    {
        var link = ClaudeStatuslineLink.Link(null, @"C:\Tools\usage.exe");
        var edited = JsonNode.Parse(link.NewSettingsText)!;
        edited["statusLine"]!["command"] = "my-own-statusline";
        Assert.False(ClaudeStatuslineLink.IsLinked(edited.ToJsonString(), @"C:\Tools\usage.exe"));
        Assert.False(ClaudeStatuslineLink.Unlink(edited.ToJsonString(), null).Changed);
    }

    [Fact]
    public void Profile_paths_are_normalized_and_have_separate_state_files()
    {
        Assert.Equal(AppPaths.ClaudeProfileFile("original", @"C:\Profiles\A\settings.json"),
            AppPaths.ClaudeProfileFile("original", @"c:\profiles\A\.\settings.json"));
        Assert.NotEqual(AppPaths.ClaudeProfileFile("original", @"C:\Profiles\A\settings.json"),
            AppPaths.ClaudeProfileFile("original", @"C:\Profiles\B\settings.json"));
    }

    [Fact]
    public void Saved_original_is_bound_to_profile_and_link_lifetime()
    {
        var dir = Directory.CreateTempSubdirectory();
        var a = Path.Combine(dir.FullName, "a.json");
        var b = Path.Combine(dir.FullName, "b.json");
        var saved = Path.Combine(dir.FullName, "saved.json");
        var backups = Path.Combine(dir.FullName, "backups");
        try
        {
            File.WriteAllText(a, """{"model":"opus","statusLine":{"command":"original-a"}}""");
            Assert.True(ClaudeLinkService.Link(a, @"C:\Tools\usage.exe", saved, backups).ok);
            Assert.True(ClaudeLinkService.Link(a, @"D:\Moved\usage.exe", saved, backups).ok);
            Assert.Contains("original-a", ClaudeLinkService.ReadActive(a, saved)!.OriginalStatusLineJson);
            File.Copy(a, b);
            Assert.Null(ClaudeLinkService.ReadActive(b, saved));
            var newLifetime = ClaudeStatuslineLink.Link(null, @"D:\Moved\usage.exe");
            File.WriteAllText(a, newLifetime.NewSettingsText);
            Assert.Null(ClaudeLinkService.ReadActive(a, saved));
            Assert.True(ClaudeLinkService.Link(a, @"D:\Moved\usage.exe", saved, backups).ok);
            Assert.Null(ClaudeLinkService.ReadActive(a, saved)!.OriginalStatusLineJson);
            Assert.True(ClaudeLinkService.Unlink(a, saved, backups).ok);
            Assert.Null(ClaudeStatuslineLink.CurrentCommand(File.ReadAllText(a)));
            Assert.False(File.Exists(saved));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Link_and_unlink_do_not_overwrite_a_concurrent_settings_writer()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "settings.json");
        var saved = Path.Combine(dir.FullName, "saved.json");
        var backups = Path.Combine(dir.FullName, "backups");
        const string latest = """{"model":"new-model","permissions":{"allow":["Read"]}}""";
        try
        {
            using (var editor = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                ClaudeLinkService.WriteLocked(editor, latest);
                Assert.False(ClaudeLinkService.Link(path, @"C:\Tools\usage.exe", saved, backups).ok);
            }
            Assert.Equal(latest, File.ReadAllText(path));
            Assert.True(ClaudeLinkService.Link(path, @"C:\Tools\usage.exe", saved, backups).ok);
            var linked = File.ReadAllText(path);
            using (var editor = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                Assert.False(ClaudeLinkService.Unlink(path, saved, backups).ok);
            Assert.Equal(linked, File.ReadAllText(path));
            Assert.True(ClaudeLinkService.Unlink(path, saved, backups).ok);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(latest), JsonNode.Parse(File.ReadAllText(path))));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task Bridge_parallel_merges_keep_both_windows_and_ignore_older_observations()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "bridge.json");
        try
        {
            await Task.WhenAll(Enumerable.Range(1, 20).Select(i => Task.Run(() =>
            {
                var payload = JsonSerializer.Serialize(new { rate_limits = new Dictionary<string, object>
                {
                    [i % 2 == 0 ? "five_hour" : "seven_day"] = new { used_percentage = i },
                } });
                StatuslineBridge.Record(payload, path, "a", T0.AddSeconds(i));
            })));
            var record = JsonSerializer.Deserialize(File.ReadAllText(path), BridgeJsonContext.Default.ClaudeBridgeRecord)!;
            Assert.Equal(20, record.Windows["five_hour"].UsedPercent);
            Assert.Equal(19, record.Windows["seven_day"].UsedPercent);
            Assert.Equal(T0.AddSeconds(20), record.UpdatedAtUtc);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(CollectErrorKind.RateLimited)]
    [InlineData(CollectErrorKind.Network)]
    public async Task Claude_remote_backoff_survives_local_success_and_checks_all_entry_points(CollectErrorKind error)
    {
        var now = T0;
        int calls = 0, bridgeReads = 0;
        var settings = new AppSettings { ClaudeDirectQuery = true };
        await using var collector = new ClaudeCollector(() => settings, (_, _) =>
        {
            calls++;
            return Task.FromResult(CollectResult.Fail(error, "failure", SourceKind.ClaudeOAuthUsage,
                error == CollectErrorKind.RateLimited ? TimeSpan.FromMinutes(10) : null));
        }, _ => { bridgeReads++; return Data(40, now); }, () => now);
        var first = await collector.CollectAsync(CancellationToken.None);
        var retry = first.NextRetryUtc;
        Assert.NotNull(retry);
        now = now.AddSeconds(5);
        Assert.True((await collector.CollectLocalAsync(CancellationToken.None)).Success);
        Assert.Equal(retry, (await collector.CollectAsync(CancellationToken.None)).NextRetryUtc);
        Assert.Equal(1, calls);
        Assert.True(bridgeReads >= 2);
        now = retry!.Value;
        var second = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal(error == CollectErrorKind.RateLimited ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(60), second.NextRetryUtc - now);
    }

    sealed class Collector : IUsageCollector
    {
        public ProviderId Provider { get; init; }
        public bool SupportsPolling => true;
        public event EventHandler? DataMayHaveChanged;
        public required Func<CollectResult> Read;
        public Task<CollectResult> CollectAsync(CancellationToken ct) => Task.FromResult(Read());
        public void Signal() => DataMayHaveChanged?.Invoke(this, EventArgs.Empty);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Monitor_manual_event_and_resume_refreshes_honour_retry_after()
    {
        int calls = 0;
        var collector = new Collector { Provider = ProviderId.Codex, Read = () =>
        {
            Interlocked.Increment(ref calls);
            return CollectResult.Fail(CollectErrorKind.RateLimited, "retry", retryAfter: TimeSpan.FromMinutes(10));
        } };
        await using var monitor = new UsageMonitor(new[] { collector }, () => new AppSettings(), false);
        Assert.True(monitor.RefreshAll(false));
        await UntilAsync(() => monitor.Get(ProviderId.Codex).Status == SourceStatus.RateLimited);
        var retry = monitor.Get(ProviderId.Codex).NextRetryUtc;
        Assert.False(monitor.RefreshAll(false));
        monitor.OnResume();
        monitor.Start();
        await Task.Delay(3200); // 이벤트 최소 간격도 지나야 Retry-After 자체를 검증할 수 있다.
        collector.Signal();
        await Task.Delay(2300); // debounce와 절전 복귀 후 첫 타이머 tick까지 관찰한다.
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(retry, monitor.Get(ProviderId.Codex).NextRetryUtc);
    }

    [Fact]
    public async Task Persistence_serializes_capture_and_write_including_notification_state()
    {
        var data = Data(40, DateTimeOffset.UtcNow, SourceKind.CodexAppServer);
        var collector = new Collector { Provider = ProviderId.Codex, Read = () => data };
        await using var monitor = new UsageMonitor(new[] { collector }, () => new AppSettings(), false);
        monitor.RefreshAll(false);
        await UntilAsync(() => monitor.Get(ProviderId.Codex).HasData);
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var secondEntered = new ManualResetEventSlim();
        var writes = new List<(double? used, int threshold, DateTimeOffset? observed)>();
        void Save(SnapshotCache cache, NotificationState notifications)
        {
            var state = Assert.Single(notifications.Windows).Value;
            writes.Add((cache.Snapshots[0].Windows[0].UsedPercent, state.HighestFired, state.LastObservedAtUtc));
        }
        var first = Task.Run(() => monitor.Persist((cache, state) =>
        {
            firstEntered.Set();
            releaseFirst.Wait(TimeSpan.FromSeconds(10));
            Save(cache, state);
        }));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));
        Task? second = null;
        try
        {
            data = Data(97, DateTimeOffset.UtcNow.AddSeconds(1), SourceKind.CodexAppServer);
            monitor.RefreshAll(false);
            await UntilAsync(() => monitor.Get(ProviderId.Codex).Windows[0].UsedPercent == 97);
            second = Task.Run(() => monitor.Persist((cache, state) => { secondEntered.Set(); Save(cache, state); }));
            Assert.False(secondEntered.Wait(TimeSpan.FromMilliseconds(100)));
        }
        finally { releaseFirst.Set(); await first; if (second != null) await second; }
        Assert.Equal(new double?[] { 40, 97 }, writes.Select(w => w.used));
        Assert.Equal(95, writes[^1].threshold);
        Assert.Equal(data.ObservedAtUtc, writes[^1].observed);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(-60)]
    public void Old_duplicate_or_stale_bridge_observations_do_not_rearm_notifications(int minutes)
    {
        var state = new NotificationState();
        NotificationPolicy.Evaluate(state, Snapshot(Data(97, T0, SourceKind.ClaudeOAuthUsage)), AlertSettings.Default, T0);
        var old = Snapshot(Data(40, T0.AddMinutes(minutes)));
        Assert.Empty(NotificationPolicy.Evaluate(state, old, AlertSettings.Default, T0.AddMinutes(1)));
        var saved = Assert.Single(state.Windows).Value;
        Assert.Equal(97, saved.LastUsed);
        Assert.Equal(95, saved.HighestFired);
        Assert.Equal(T0, saved.LastObservedAtUtc);
        Assert.Empty(NotificationPolicy.Evaluate(state, Snapshot(Data(98, T0.AddMinutes(2), SourceKind.ClaudeOAuthUsage)), AlertSettings.Default, T0.AddMinutes(2)));
    }

    [Fact]
    public void Stale_unseen_window_does_not_initialize_notification_state()
    {
        var state = new NotificationState();
        Assert.Empty(NotificationPolicy.Evaluate(state, Snapshot(Data(99, T0)), AlertSettings.Default, T0.AddHours(1)));
        Assert.Empty(state.Windows);
    }

    [Fact]
    public void New_cycle_rearms_threshold_even_when_usage_is_higher()
    {
        var state = new NotificationState();
        NotificationPolicy.Evaluate(state, Snapshot(Data(96, T0)), AlertSettings.Default, T0);
        var at = T0.AddHours(6);
        var events = NotificationPolicy.Evaluate(state, Snapshot(Data(98, at)), AlertSettings.Default, at);
        Assert.Contains(events, e => e.Kind == AlertKind.Reset);
        Assert.Contains(events, e => e.Kind == AlertKind.Threshold && e.Threshold == 95 && !e.Initial);
        Assert.Empty(NotificationPolicy.Evaluate(state, Snapshot(Data(99, at.AddMinutes(1))), AlertSettings.Default, at.AddMinutes(1)));
    }

    [Fact]
    public void Each_window_shows_its_own_freshness_while_provider_has_recent_data()
    {
        var result = Data(20, T0);
        var old = result.Windows[0] with { Id = "weekly", ObservedAtUtc = T0.AddDays(-2) };
        var card = new ProviderCardViewModel(ProviderId.Claude);
        card.Update(Snapshot(result) with { Windows = new[] { result.Windows[0], old } }, T0, TimeZoneInfo.Utc, true, true);
        Assert.Equal("정상", card.StatusText);
        Assert.False(card.Windows[0].IsStale);
        Assert.NotEmpty(card.Windows[0].ObservedNote);
        Assert.True(card.Windows[1].IsStale);
        Assert.Contains("오래된 정보", card.Windows[1].ObservedNote);
    }

    [Fact]
    public async Task Authentication_refresh_and_network_failure_do_not_look_like_authentication_success()
    {
        await using var collector = new ClaudeCollector(() => new AppSettings(), (_, _) => Task.FromResult(Data(0, T0)), _ => Data(0, T0), () => T0);
        var failure = CollectResult.Fail(CollectErrorKind.AuthRequired, "login");
        collector.UpdateAuthentication(failure, false);
        Assert.Equal(ClaudeCollector.AuthState.Failed, collector.DirectAuthState);
        collector.UpdateAuthentication(failure, true);
        Assert.Equal(ClaudeCollector.AuthState.Refreshing, collector.DirectAuthState);
        Assert.Equal("login", collector.DirectQueryProblem);
        collector.UpdateAuthentication(failure, false);
        collector.UpdateAuthentication(CollectResult.Fail(CollectErrorKind.Network, "offline"), false);
        Assert.Equal(ClaudeCollector.AuthState.Failed, collector.DirectAuthState);
        Assert.Equal("login", collector.DirectQueryProblem);
        collector.UpdateAuthentication(Data(0, T0), false);
        Assert.Equal(ClaudeCollector.AuthState.Healthy, collector.DirectAuthState);
        Assert.Null(collector.DirectQueryProblem);
    }

    [Fact]
    public void PlacePopup_preserves_SizeToContent_when_content_grows_across_reopens_and_while_visible()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            Window? w = null;
            try
            {
                w = new Window
                {
                    Width = 436,
                    SizeToContent = SizeToContent.Height,
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Opacity = 0,
                };
                var border = new Border { Margin = new Thickness(12) };
                var grid = new Grid { Margin = new Thickness(16, 14, 16, 16) };
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var sp = new StackPanel();
                var banner = new Border { Height = 50, Visibility = Visibility.Collapsed };
                var liveExtra = new Border { Height = 40, Visibility = Visibility.Collapsed };
                sp.Children.Add(banner);
                sp.Children.Add(new Border { Height = 300 });
                sp.Children.Add(liveExtra);
                var sv = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                Grid.SetRow(sv, 0);
                var footer = new Border { Height = 40 };
                Grid.SetRow(footer, 1);
                grid.Children.Add(sv);
                grid.Children.Add(footer);
                border.Child = grid;
                w.Content = border;

                static void Pump(Dispatcher d)
                {
                    var frame = new DispatcherFrame();
                    d.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
                    Dispatcher.PushFrame(frame);
                }

                NativeUi.PlacePopup(w, 100, 100);
                w.Show();
                NativeUi.PlacePopup(w, 100, 100);
                Pump(dispatcher);
                var initialHeight = w.ActualHeight;
                Assert.True(initialHeight >= 350, $"Unexpected initial height {initialHeight}");

                // Hide -> content grows -> reopen: height must expand rather than clip footer
                w.Hide();
                Pump(dispatcher);
                banner.Visibility = Visibility.Visible;
                NativeUi.PlacePopup(w, 100, 100);
                w.Show();
                NativeUi.PlacePopup(w, 100, 100);
                Pump(dispatcher);
                Assert.True(w.ActualHeight >= initialHeight + 45,
                    $"Expected popup to grow after reopen with banner (was {initialHeight}, got {w.ActualHeight})");
                Assert.True(footer.TranslatePoint(new Point(0, footer.ActualHeight), w).Y <= w.ActualHeight + 0.5);

                // Grow while visible: SizeToContent must still resize HWND
                var withBannerHeight = w.ActualHeight;
                liveExtra.Visibility = Visibility.Visible;
                Pump(dispatcher);
                Assert.True(w.ActualHeight >= withBannerHeight + 35,
                    $"Expected popup to grow while visible (was {withBannerHeight}, got {w.ActualHeight})");
                Assert.True(footer.TranslatePoint(new Point(0, footer.ActualHeight), w).Y <= w.ActualHeight + 0.5);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try { w?.Close(); } catch { }
                dispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "WPF STA test timed out");
        if (failure != null) throw new Exception("WPF PlacePopup regression failed", failure);
    }

    [Theory]
    [InlineData("Your access token could not be refreshed because your refresh token was revoked. Please log out and sign in again.", true)]
    [InlineData("401 Unauthorized: token_revoked", true)]
    [InlineData("403 Forbidden", true)]
    [InlineData("500 Internal Server Error", false)]
    [InlineData("upstream gateway timeout", false)]
    public void Codex_auth_error_detection_catches_revoked_refresh_token_without_false_positives(string message, bool expected)
    {
        Assert.Equal(expected, CodexCollector.IsAuthErrorMessage(message));
    }

    [Theory]
    [InlineData(CollectErrorKind.Server, false)]
    [InlineData(CollectErrorKind.AuthRequired, false)]
    [InlineData(CollectErrorKind.Network, false)]
    [InlineData(CollectErrorKind.RateLimited, true)]
    public void Restore_clears_non_rate_limit_backoff_for_Codex_so_restart_rechecks_immediately(CollectErrorKind error, bool keepRetry)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        var sm = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Codex, SourceStatus.Loading));
        sm.Restore(new ProviderSnapshot
        {
            Provider = ProviderId.Codex,
            Status = error == CollectErrorKind.RateLimited ? SourceStatus.RateLimited : SourceStatus.Failed,
            NextRetryUtc = deadline,
            RetryError = error,
            Windows = [new UsageWindow { Id = "codex:primary", DisplayName = "5시간 한도", UsedPercent = 10 }],
            ObservedAtUtc = DateTimeOffset.UtcNow.AddHours(-2),
        });
        Assert.Equal(keepRetry ? deadline : (DateTimeOffset?)null, sm.Current.NextRetryUtc);
    }

    [Fact]
    public async Task Manual_refresh_bypasses_Codex_server_and_auth_backoff_after_min_gap()
    {
        var calls = 0;
        var collector = new Collector
        {
            Provider = ProviderId.Codex,
            Read = () => Interlocked.Increment(ref calls) == 1
                ? CollectResult.Fail(CollectErrorKind.Server, "server error", SourceKind.CodexAppServer)
                : CollectResult.Ok(SourceKind.CodexAppServer, new AccountInfo { Key = "k" },
                    [new UsageWindow { Id = "codex:primary", DisplayName = "5시간 한도", UsedPercent = 5 }],
                    DateTimeOffset.UtcNow),
        };
        await using var monitor = new UsageMonitor([collector], () => new AppSettings { ShowCodex = true }, persist: false);

        Assert.True(monitor.RefreshAll(manual: false));
        await UntilAsync(() => monitor.Get(ProviderId.Codex).NextRetryUtc.HasValue);
        Assert.Equal(1, Volatile.Read(ref calls));

        // 자동/강제 비수동 새로고침은 백오프를 유지하지만, 최소 간격(ManualMinGap) 뒤 수동 새로고침은 백오프를 뚫고 즉시 재조회한다.
        Assert.False(monitor.RefreshAll(manual: false));
        await Task.Delay(UsageMonitor.ManualMinGap + TimeSpan.FromMilliseconds(200));
        Assert.True(monitor.RefreshAll(manual: true));
        await UntilAsync(() => monitor.Get(ProviderId.Codex).Status == SourceStatus.Ok);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Null(monitor.Get(ProviderId.Codex).NextRetryUtc);
    }
}
