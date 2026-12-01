using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;
using AIUsageMonitor.Views;

namespace AIUsageMonitor.Tests;

public class QuotaForecastTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

    const int Weekly = 10080;

    [Fact]
    public void Predicts_weekly_exhaustion_from_a_single_reading_and_keeps_it_after_reload()
    {
        // 4 days into the week, 70% used, resets in 3 days → 30% left at 70%/4d ≈ 41h.
        var now = Start;
        var reset = now.AddDays(3);
        var current = Snapshot(now, reset, 70, Weekly);
        var history = new QuotaForecast();
        history.Observe(current, now);
        var expected = now.AddMinutes(30 * TimeSpan.FromDays(4).TotalMinutes / 70);
        var outlook = history.Estimate(current, now)!["limit"];
        Assert.Equal(reset, outlook.ResetsAtUtc);
        Assert.Equal(expected, outlook.ExhaustsAtUtc!.Value, TimeSpan.FromSeconds(1));

        var json = JsonSerializer.Serialize(new SnapshotCache { QuotaObservations = history.Copy() }, JsonStore.Options);
        Assert.DoesNotContain("user@example.com", json);
        var reloaded = new QuotaForecast(JsonSerializer.Deserialize<SnapshotCache>(json, JsonStore.Options)!.QuotaObservations);
        Assert.Null(reloaded.Estimate(current with { IsLastKnown = true }, now));
        Assert.Equal(expected, reloaded.Estimate(current, now.AddMinutes(1))!["limit"].ExhaustsAtUtc!.Value, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(0)]
    public void Reports_sufficient_when_the_pace_lasts_until_the_reset(double used)
    {
        var reset = Start.AddDays(3);
        var outlook = new QuotaForecast().Estimate(Snapshot(Start, reset, used, Weekly), Start)!["limit"];
        Assert.Equal(new QuotaOutlook(reset, null), outlook);
    }

    [Fact]
    public void Waits_until_six_hours_of_the_week_have_passed()
    {
        var reset = Start.AddMinutes(Weekly - 300);
        Assert.Null(new QuotaForecast().Estimate(Snapshot(Start, reset, 20, Weekly), Start));
    }

    [Fact]
    public void Ignores_the_five_hour_window()
    {
        var history = new QuotaForecast();
        var reset = Start.AddMinutes(60);
        for (var i = 0; i <= 2; i++)
        {
            var at = Start.AddMinutes(i * 10);
            history.Observe(Snapshot(at, reset, 60 + i * 15, 300), at);
        }
        var now = Start.AddMinutes(20);
        Assert.Null(history.Estimate(Snapshot(now, reset, 90, 300), now));
        Assert.Empty(history.Copy());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("reset")]
    [InlineData("account")]
    [InlineData("decrease")]
    [InlineData("source")]
    [InlineData("stale")]
    [InlineData("limited")]
    [InlineData("reset-first")]
    [InlineData("no-growth")]
    [InlineData("drift")]
    public void Uses_a_recent_burst_only_when_it_is_reliable(string scenario)
    {
        // 6 days in with 30% used (cycle average: plenty); the last hour went 10 → 30% (2%/6 min: runs out in 3.5h).
        var history = new QuotaForecast();
        var reset = Start.AddMinutes(scenario == "reset-first" ? 90 : 1440);
        history.Observe(Snapshot(Start, reset, 10, Weekly), Start);
        var mid = Start.AddMinutes(30);
        history.Observe(Snapshot(mid, scenario == "drift" ? reset.AddSeconds(20) : reset, scenario == "no-growth" ? 10 : 20, Weekly), mid);
        var now = Start.AddMinutes(60);
        var current = Snapshot(now, scenario switch { "reset" => reset.AddHours(1), "drift" => reset.AddSeconds(-15), _ => reset },
            scenario is "no-growth" or "decrease" ? 10 : 30, Weekly);
        current = scenario switch
        {
            "account" => current with { Account = new AccountInfo { Key = "another" } },
            "source" => current with { Source = SourceKind.ClaudeStatusline },
            "limited" => current with { RetryError = CollectErrorKind.RateLimited },
            _ => current,
        };
        history.Observe(current, now);
        var estimate = history.Estimate(current, scenario == "stale" ? now.AddMinutes(11) : now);
        if (scenario is "none" or "drift")
            Assert.Equal(now.AddMinutes(210), estimate!["limit"].ExhaustsAtUtc!.Value, TimeSpan.FromSeconds(1));
        else if (scenario is "stale" or "limited")
            Assert.Null(estimate);
        else
            Assert.Null(estimate!["limit"].ExhaustsAtUtc);
    }

    [Theory]
    [InlineData("2026-11-29T13:39:00Z", "이 속도라면 월요일 초기화 전에 일요일 오후에 사용량이 모두 소진됩니다.")]
    [InlineData("2026-11-28T03:00:00Z", "이 속도라면 월요일 초기화 전에 내일 새벽에 사용량이 모두 소진됩니다.")]
    [InlineData("2026-11-27T19:00:00Z", "이 속도라면 월요일 초기화 전에 오늘 저녁에 사용량이 모두 소진됩니다.")]
    [InlineData("2026-11-30T08:00:00Z", "이 속도라면 월요일 초기화 전인 오전에 사용량이 모두 소진됩니다.")]
    [InlineData(null, "이 속도라면 월요일 초기화까지 사용량이 충분합니다.")]
    public void Outlook_reads_like_the_claude_app(string? exhausts, string expected)
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 16, 0, TimeSpan.Zero); // Friday
        var outlook = new QuotaOutlook(new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero),
            exhausts == null ? null : DateTimeOffset.Parse(exhausts));
        Assert.Equal(expected, TimeText.QuotaOutlookLine(outlook, now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Outlook_names_tomorrow_and_next_week()
    {
        var now = new DateTimeOffset(2026, 11, 27, 23, 0, 0, TimeSpan.Zero); // Friday night
        Assert.Equal("이 속도라면 내일 초기화 전인 새벽에 사용량이 모두 소진됩니다.",
            TimeText.QuotaOutlookLine(new(now.AddHours(10), now.AddHours(4)), now, TimeZoneInfo.Utc));
        Assert.Equal("이 속도라면 다음 주 금요일 초기화까지 사용량이 충분합니다.",
            TimeText.QuotaOutlookLine(new(now.AddDays(7).AddHours(-1), null), now, TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claude_shares_a_minimum_interval_and_displays_its_scheduled_retry(bool limited)
    {
        var settings = new AppSettings { ClaudeDirectQuery = true };
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var collector = new ClaudeCollector(() => settings, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(limited
                ? CollectResult.Fail(CollectErrorKind.RateLimited, "retry", SourceKind.ClaudeOAuthUsage, TimeSpan.FromMinutes(10))
                : CollectResult.Ok(SourceKind.ClaudeOAuthUsage, null, Snapshot(Start, Start.AddHours(1), 60, 300).Windows, Start));
        }, _ => CollectResult.Fail(CollectErrorKind.NotConfigured, "none"), () => DateTimeOffset.UtcNow);
        await using var monitor = new UsageMonitor([collector], () => settings, false);
        monitor.Changed += provider =>
        {
            var snapshot = monitor.Get(provider);
            if (snapshot.IsRefreshing) return;
            if (snapshot.Status is SourceStatus.Ok or SourceStatus.RateLimited) result.TrySetResult();
        };
        Assert.True(monitor.RefreshAll());
        await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(monitor.RefreshAll());
        Assert.False(monitor.RefreshAll(false));
        Assert.Equal(1, calls);

        if (!limited) return;
        var now = DateTimeOffset.UtcNow;
        var display = monitor.GetDisplayState(ProviderId.Claude, now, true);
        Assert.True(display.RateLimitRetry > now.AddMinutes(9));

        var card = new ProviderCardViewModel(ProviderId.Claude);
        card.Update(display.Snapshot, now, TimeZoneInfo.Utc, false, false, rateLimitRetry: display.RateLimitRetry);
        Assert.Equal("잠시 대기", card.StatusText);
        Assert.Contains("자동 확인 예정", card.EmptyMessage);
        Assert.False(card.HasAction);

        SnapshotCache? captured = null;
        monitor.Persist((cache, _) => captured = cache);
        var restored = new ProviderStateMachine(ProviderSnapshot.Empty(ProviderId.Claude, SourceStatus.Loading));
        restored.Restore(Assert.Single(captured!.Snapshots));
        Assert.Equal(SourceStatus.RateLimited, restored.Current.Status);
        Assert.Equal(display.RateLimitRetry, restored.Current.NextRetryUtc);
    }

    [Fact]
    public async Task Dashboard_shows_forecast_and_height_limited_tray_keeps_the_footer_visible()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                var sample = Snapshot(Start, Start.AddHours(2), 85, 300);
                var codex = new ProviderCardViewModel(ProviderId.Codex);
                codex.Update(sample, Start, TimeZoneInfo.Utc, false, false,
                    forecasts: new Dictionary<string, QuotaOutlook> { ["limit"] = new(Start.AddDays(5), Start.AddDays(4).AddHours(4)) });
                var claude = new ProviderCardViewModel(ProviderId.Claude);
                claude.Update(sample with { Provider = ProviderId.Claude, Status = SourceStatus.RateLimited, IsLastKnown = true },
                    Start, TimeZoneInfo.Utc, false, false, rateLimitRetry: Start.AddMinutes(10));
                app.Cards.Add(codex);
                app.Cards.Add(claude);

                var template = (DataTemplate)app.FindResource("DashboardCard");
                var card = (FrameworkElement)template.LoadContent();
                card.DataContext = codex;
                Layout(card, new Size(400, 420));
                const string forecast = "이 속도라면 월요일 초기화 전에 일요일 오후에 사용량이 모두 소진됩니다.";
                Assert.Contains(DescendantText(card), x => x == forecast);

                var popup = new TrayPopup(app);
                var content = (FrameworkElement)popup.Content;
                Layout(content, new Size(436, 260));
                var scroll = (ScrollViewer)popup.FindName("CardScroll");
                var button = (Button)popup.FindName("OpenButton");
                Assert.True(scroll.ScrollableHeight > 0);
                Assert.True(button.ActualHeight > 0);
                Assert.True(button.TranslatePoint(new Point(0, button.ActualHeight), content).Y <= content.ActualHeight - 12);
                Assert.DoesNotContain(DescendantText(content), x => x == forecast);
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    static void Layout(FrameworkElement element, Size size)
    {
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    static IEnumerable<string> DescendantText(DependencyObject element)
    {
        if (element is TextBlock text) yield return text.Text;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            foreach (var value in DescendantText(VisualTreeHelper.GetChild(element, i)))
                yield return value;
    }

    [Fact]
    public void Antigravity_tracks_weekly_windows_independently_without_account_and_survives_reload()
    {
        var now = Start;
        var geminiReset = now.AddDays(3); // 4 days elapsed
        var thirdPartyReset = now.AddDays(3);
        var snap = AntigravitySnapshot(now, geminiReset, 70, thirdPartyReset, 30);

        var history = new QuotaForecast();
        history.Observe(snap, now);

        var saved = history.Copy();
        Assert.Equal(2, saved.Count);
        Assert.Equal(new[] { "gemini-weekly", "3p-weekly" }, saved.Select(s => s.WindowId));

        var outlooks = history.Estimate(snap, now)!;
        Assert.Equal(2, outlooks.Count);
        Assert.False(outlooks.ContainsKey("gemini-5h"));
        Assert.False(outlooks.ContainsKey("3p-5h"));
        // gemini-weekly: 70% in 4 days -> exhausts before reset
        var expectedGemini = now.AddMinutes(30 * TimeSpan.FromDays(4).TotalMinutes / 70);
        Assert.Equal(expectedGemini, outlooks["gemini-weekly"].ExhaustsAtUtc!.Value, TimeSpan.FromSeconds(1));
        // 3p-weekly: 30% in 4 days -> lasts until reset
        Assert.Null(outlooks["3p-weekly"].ExhaustsAtUtc);

        var json = JsonSerializer.Serialize(new SnapshotCache { QuotaObservations = saved }, JsonStore.Options);
        var reloaded = new QuotaForecast(JsonSerializer.Deserialize<SnapshotCache>(json, JsonStore.Options)!.QuotaObservations);
        Assert.Null(reloaded.Estimate(snap with { IsLastKnown = true }, now));
        var afterReload = reloaded.Estimate(snap, now.AddMinutes(1))!;
        Assert.Equal(expectedGemini, afterReload["gemini-weekly"].ExhaustsAtUtc!.Value, TimeSpan.FromSeconds(1));
        Assert.Null(afterReload["3p-weekly"].ExhaustsAtUtc);
    }

    [Fact]
    public void Antigravity_detects_recent_burst_independently_per_weekly_window()
    {
        var history = new QuotaForecast();
        var reset = Start.AddDays(1); // 6 days elapsed
        // Gemini stays flat at 20% (plenty); Claude·GPT bursts 10 -> 30% over 1 hour (exhausts in 3.5h).
        history.Observe(AntigravitySnapshot(Start, reset, 20, reset, 10), Start);
        history.Observe(AntigravitySnapshot(Start.AddMinutes(30), reset, 20, reset, 20), Start.AddMinutes(30));
        var now = Start.AddMinutes(60);
        var current = AntigravitySnapshot(now, reset, 20, reset, 30);
        history.Observe(current, now);

        var outlooks = history.Estimate(current, now)!;
        Assert.Null(outlooks["gemini-weekly"].ExhaustsAtUtc);
        Assert.Equal(now.AddMinutes(210), outlooks["3p-weekly"].ExhaustsAtUtc!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Antigravity_card_orders_windows_by_model_and_groups_into_two_columns_when_wide()
    {
        var now = Start;
        var reset = now.AddDays(3);
        var snap = AntigravitySnapshot(now, reset, 70, reset, 30);
        var forecast = new QuotaForecast();
        forecast.Observe(snap, now);
        var outlooks = forecast.Estimate(snap, now);

        var card = new ProviderCardViewModel(ProviderId.Antigravity);
        card.Update(snap, now, TimeZoneInfo.Utc, false, false, forecasts: outlooks);

        Assert.Equal(new[] { "gemini-5h", "gemini-weekly", "3p-5h", "3p-weekly" }, card.Windows.Select(w => w.Id));
        Assert.True(card.Windows[0].IsPrimary);
        Assert.False(card.Windows[1].IsPrimary);
        Assert.True(card.Windows[2].IsPrimary);
        Assert.False(card.Windows[3].IsPrimary);
        Assert.Contains("소진됩니다", card.Windows[1].ForecastText);
        Assert.Contains("충분합니다", card.Windows[3].ForecastText);
        Assert.Equal("", card.Windows[0].ForecastText);
        Assert.Equal("", card.Windows[2].ForecastText);

        Assert.Equal(2, card.WindowGroups.Count);
        Assert.Equal(new[] { "gemini-5h", "gemini-weekly" }, card.WindowGroups[0].Windows.Select(w => w.Id));
        Assert.Equal(new[] { "3p-5h", "3p-weekly" }, card.WindowGroups[1].Windows.Select(w => w.Id));
        Assert.False(card.UseTwoColumnWindows);

        card.SetWideLayout(true);
        Assert.True(card.UseTwoColumnWindows);
        card.SetWideLayout(false);
        Assert.False(card.UseTwoColumnWindows);
    }

    static ProviderSnapshot AntigravitySnapshot(DateTimeOffset at, DateTimeOffset geminiReset, double geminiWeeklyUsed,
        DateTimeOffset thirdPartyReset, double thirdPartyWeeklyUsed) => new()
    {
        Provider = ProviderId.Antigravity, Source = SourceKind.AntigravityCli, Status = SourceStatus.Ok, ObservedAtUtc = at,
        Account = null,
        Windows =
        [
            new UsageWindow { Id = "gemini-5h", Group = "Gemini", DisplayName = "5시간 한도", DurationMinutes = 300, UsedPercent = 25, ResetsAtUtc = at.AddHours(2), ObservedAtUtc = at },
            new UsageWindow { Id = "3p-5h", Group = "Claude·GPT", DisplayName = "5시간 한도", DurationMinutes = 300, UsedPercent = 40, ResetsAtUtc = at.AddHours(2), ObservedAtUtc = at },
            new UsageWindow { Id = "gemini-weekly", Group = "Gemini", DisplayName = "주간 한도", DurationMinutes = Weekly, UsedPercent = geminiWeeklyUsed, ResetsAtUtc = geminiReset, ObservedAtUtc = at },
            new UsageWindow { Id = "3p-weekly", Group = "Claude·GPT", DisplayName = "주간 한도", DurationMinutes = Weekly, UsedPercent = thirdPartyWeeklyUsed, ResetsAtUtc = thirdPartyReset, ObservedAtUtc = at },
        ],
    };

    static ProviderSnapshot Snapshot(DateTimeOffset at, DateTimeOffset reset, double used, int duration) => new()
    {
        Provider = ProviderId.Codex, Source = SourceKind.CodexAppServer, Status = SourceStatus.Ok, ObservedAtUtc = at,
        Account = new AccountInfo { Key = "user@example.com", Plan = "Pro" },
        Windows = [new UsageWindow { Id = "limit", DisplayName = "한도", DurationMinutes = duration, UsedPercent = used, ResetsAtUtc = reset, ObservedAtUtc = at }],
    };
}
