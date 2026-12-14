using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AIUsageMonitor.Core.Tokens;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Views;

public partial class TokenStatisticsView : UserControl
{
    readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
    readonly CancellationTokenSource _stopping = new();
    TokenLogIndex? _index;
    TokenStatisticsData? _data;
    TokenPeriod _period = TokenPeriod.Month;
    Task _refresh = Task.CompletedTask;
    bool _simulation;
    bool _closed;

    public TokenStatisticsView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => _ = RefreshAsync();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && !_closed)
            {
                _ = RefreshAsync();
                _timer.Start();
            }
            else _timer.Stop();
        };
    }

    internal void Configure(bool simulation)
    {
        _simulation = simulation;
        if (!simulation)
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(codexHome))
                codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            _index = new TokenLogIndex(Path.Combine(AppPaths.DataDir, "token-usage-index.json"),
                codexHome, AppPaths.ClaudeConfigDir, TimeZoneInfo.Local, AppPaths.AntigravityBrainDirs, AppPaths.OrcaAgySessions);
        }
    }

    internal Task RefreshAsync()
    {
        if (_closed || !_refresh.IsCompleted) return _refresh;
        return _refresh = UpdateAsync();
    }

    internal void Stop()
    {
        _closed = true;
        _timer.Stop();
        _stopping.Cancel();
        _stopping.Dispose();
    }

    async Task UpdateAsync()
    {
        TokenRefresh.IsEnabled = false;
        RefreshNote.Text = _data is null ? "로컬 기록 읽는 중…" : "새 기록 확인 중…";
        try
        {
            if (_simulation) _data = SimulatedData();
            else if (_index is { } index)
            {
                var stopping = _stopping.Token;
                _data = await Task.Run(() => index.Refresh(stopping), stopping);
            }
            if (_closed || _data is null) return;
            Render();
            RefreshNote.Text = _simulation ? "시뮬레이션" : $"최근 확인 {DateTime.Now:HH:mm:ss}";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            Log.Warn($"토큰 기록 집계 실패 ({ex.GetType().Name})");
            if (!_closed) RefreshNote.Text = _data is null ? "로컬 기록을 읽지 못했습니다" : "새로고침 실패 · 이전 집계 표시";
        }
        finally
        {
            if (!_closed) TokenRefresh.IsEnabled = true;
        }
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    void Period_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string value } && Enum.TryParse<TokenPeriod>(value, out var period))
        {
            _period = period;
            Render();
        }
    }

    void Render()
    {
        if (_data is not { } data) return;
        var rows = data.InPeriod(_period, DateOnly.FromDateTime(DateTime.Now)).ToArray();
        var codex = rows.Where(row => row.Provider == TokenProvider.Codex).Sum(row => row.Tokens.Total);
        var claude = rows.Where(row => row.Provider == TokenProvider.ClaudeCode).Sum(row => row.Tokens.Total);
        var antigravity = rows.Where(row => TokenProviders.IsAntigravity(row.Provider)).Sum(row => row.Tokens.Total);
        var counts = rows.Aggregate(default(TokenCounts), (sum, row) => sum + row.Tokens);
        SetNumber(TotalNumber, counts.Total);
        SetNumber(CodexNumber, codex);
        SetNumber(ClaudeNumber, claude);
        SetNumber(AntigravityNumber, antigravity);
        // Antigravity 안의 모델 계열(Gemini·Claude·GPT)을 Claude Code·Codex와 별도로 보여 준다.
        var families = TokenProviders.Displayed.Where(TokenProviders.IsAntigravity)
            .Select(provider => (provider, Tokens: rows.Where(row => row.Provider == provider).Sum(row => row.Tokens.Total)))
            .Where(family => family.Tokens > 0 || family.provider != TokenProvider.AntigravityOther)
            .ToArray();
        AntigravityBreakdown.Text = antigravity == 0 ? "기록 없음"
            : string.Join(" · ", families.Where(family => family.Tokens > 0)
                .Select(family => $"{TokenProviders.Label(family.provider)["Antigravity · ".Length..]} {Compact(family.Tokens)}"));
        AntigravityBreakdown.ToolTip = string.Join("\n", families.Select(family => $"{TokenProviders.Label(family.provider)}: {family.Tokens:N0} 토큰"));
        SourceInfo.Text = _simulation ? "가상 토큰 데이터" : "이 PC에 남은 Codex, Claude Code, Antigravity 기록";

        var hasData = counts.Total > 0;
        Breakdowns.Visibility = hasData ? Visibility.Visible : Visibility.Collapsed;
        EmptyNote.Visibility = hasData ? Visibility.Collapsed : Visibility.Visible;
        EmptyNote.Text = data.FileCount == 0 ? "이 PC에서 읽을 수 있는 세션 기록이 없습니다." : "선택한 기간에 집계된 토큰이 없습니다.";
        Coverage.Text = data.ReadFailures == 0 && data.SkippedRecords == 0
            ? $"세션 파일 {data.FileCount:N0}개 · 로컬에서만 집계"
            : $"세션 {data.FileCount:N0}개 · 파일·폴더 읽기 실패 {data.ReadFailures:N0}건 · 건너뛴 기록 {data.SkippedRecords:N0}건"
                + (data.ReadFailures > 0 ? " · 일부 이전 집계가 포함될 수 있습니다" : "");
        if (!hasData) return;

        var categories = new (string Name, long Tokens, string Color, ColumnDefinition Column)[]
        {
            ("일반 입력", counts.Input, "TokenInput", InputShare), ("출력", counts.Output, "TokenOutput", OutputShare),
            ("캐시 읽기", counts.CacheRead, "TokenCacheRead", CacheReadShare), ("캐시 쓰기", counts.CacheWrite, "TokenCacheWrite", CacheWriteShare)
        };
        foreach (var category in categories)
            category.Column.Width = new GridLength(category.Tokens, GridUnitType.Star);
        Composition.ItemsSource = categories.Select(category =>
            new CompositionRow($"{category.Name} {Percent(category.Tokens, counts.Total):0.#}%",
                $"{category.Tokens:N0} 토큰", (Brush)FindResource(category.Color))).ToArray();

        Models.ItemsSource = rows.GroupBy(row => (row.Provider, row.Model))
            .Select(group => (group.Key, Count: group.Sum(row => row.Tokens.Total)))
            .OrderByDescending(row => row.Count)
            .ThenBy(row => row.Key.Model, StringComparer.OrdinalIgnoreCase)
            .Select(row =>
            {
                var provider = TokenProviders.Label(row.Key.Provider);
                var label = string.IsNullOrEmpty(row.Key.Model) ? "모델 미확인" : row.Key.Model;
                var share = Percent(row.Count, counts.Total);
                return new ModelRow($"{label} · {provider}", $"{Compact(row.Count)} · {share:0.#}%", $"{row.Count:N0} 토큰", share);
            }).ToArray();
    }

    static double Percent(long value, long total) => 100.0 * value / total;

    static void SetNumber(TextBlock text, long value)
    {
        text.Text = Compact(value);
        text.ToolTip = $"{value:N0} 토큰";
        System.Windows.Automation.AutomationProperties.SetName(text, $"{value:N0} 토큰");
    }

    static string Compact(long value) => value switch
    {
        >= 1_000_000_000_000 => (value / 1_000_000_000_000d).ToString("0.##", CultureInfo.CurrentCulture) + "조",
        >= 100_000_000 => (value / 100_000_000d).ToString("0.##", CultureInfo.CurrentCulture) + "억",
        >= 10_000 => (value / 10_000d).ToString("0.##", CultureInfo.CurrentCulture) + "만",
        _ => value.ToString("N0", CultureInfo.CurrentCulture)
    };

    static TokenStatisticsData SimulatedData()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return new([
            new(today, TokenProvider.Codex, "gpt-6.2-sol", new(37_100_000, 19_000_000, 178_000_000, 2_000_000)),
            new(today, TokenProvider.Codex, "gpt-6.2-astra", new(19_000_000, 8_000_000, 114_000_000, 1_000_000)),
            new(today, TokenProvider.ClaudeCode, "claude-opus", new(7_300_000, 12_800_000, 88_700_000, 3_200_000)),
            new(today.AddDays(-1), TokenProvider.ClaudeCode, "claude-sonnet", new(3_000_000, 1_600_000, 51_000_000, 1_700_000)),
            new(today, TokenProvider.AntigravityGemini, "gemini-pro-high", new(4_100_000, 900_000, 61_000_000, 0)),
            new(today, TokenProvider.AntigravityClaude, "claude-opus-high", new(600_000, 300_000, 9_400_000, 0))
        ], 14, 0, 0);
    }

    sealed record CompositionRow(string Label, string Exact, Brush Color);
    sealed record ModelRow(string Label, string Detail, string Exact, double Percent);
}
