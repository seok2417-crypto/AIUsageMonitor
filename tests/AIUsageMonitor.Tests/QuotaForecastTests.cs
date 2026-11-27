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

    static ProviderSnapshot Snapshot(DateTimeOffset at, DateTimeOffset reset, double used, int duration) => new()
    {
        Provider = ProviderId.Codex, Source = SourceKind.CodexAppServer, Status = SourceStatus.Ok, ObservedAtUtc = at,
        Account = new AccountInfo { Key = "user@example.com", Plan = "Pro" },
        Windows = [new UsageWindow { Id = "limit", DisplayName = "한도", DurationMinutes = duration, UsedPercent = used, ResetsAtUtc = reset, ObservedAtUtc = at }],
    };
}
