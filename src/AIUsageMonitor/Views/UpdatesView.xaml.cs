using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Views;

public sealed class CliUpdateRowViewModel : Observable
{
    string _installed = "—", _latest = "—", _separator = "·", _statusText = "확인 대기", _detail = "", _downloadUrl = "";
    bool _highlightLatest, _canClickUpdate, _isButtonEnabled, _canOpenDownload, _canRetry, _isRetryEnabled, _isUpdating, _isError, _isProgressIndeterminate = true;
    double _progressValue;
    Tone _statusTone = Tone.Neutral;

    public CliUpdateRowViewModel(CliToolId tool, bool first)
    {
        Tool = tool;
        Name = CliUpdateLogic.DisplayName(tool);
        TopBorder = first ? new Thickness(0) : new Thickness(0, 1, 0, 0);
    }

    public CliToolId Tool { get; }
    public string Name { get; }
    public Thickness TopBorder { get; }
    public bool IsSelfApp => Tool == CliToolId.AIUsageMonitor;
    public bool IsClaude => Tool == CliToolId.ClaudeCode;
    public bool IsAntigravity => Tool == CliToolId.Antigravity;

    public string InstalledText { get => _installed; private set => Set(ref _installed, value); }
    public string LatestText { get => _latest; private set => Set(ref _latest, value); }
    public string SeparatorText { get => _separator; private set => Set(ref _separator, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public Tone StatusTone { get => _statusTone; private set => Set(ref _statusTone, value); }
    public string DetailText { get => _detail; private set => Set(ref _detail, value); }
    public string DownloadPageUrl { get => _downloadUrl; private set => Set(ref _downloadUrl, value); }
    public bool HighlightLatest { get => _highlightLatest; private set => Set(ref _highlightLatest, value); }
    public bool CanClickUpdate { get => _canClickUpdate; private set => Set(ref _canClickUpdate, value); }
    public bool IsButtonEnabled { get => _isButtonEnabled; private set => Set(ref _isButtonEnabled, value); }
    public bool CanOpenDownload { get => _canOpenDownload; private set => Set(ref _canOpenDownload, value); }
    public bool CanRetry { get => _canRetry; private set => Set(ref _canRetry, value); }
    public bool IsRetryEnabled { get => _isRetryEnabled; private set => Set(ref _isRetryEnabled, value); }
    public bool IsUpdating { get => _isUpdating; private set => Set(ref _isUpdating, value); }
    public bool IsProgressIndeterminate { get => _isProgressIndeterminate; private set => Set(ref _isProgressIndeterminate, value); }
    public double ProgressValue { get => _progressValue; private set => Set(ref _progressValue, value); }
    public bool IsError { get => _isError; private set => Set(ref _isError, value); }

    public void Apply(CliToolState state, bool isAdmin, bool isBusy)
    {
        InstalledText = state.InstalledVersion?.ToString() ?? "—";
        LatestText = state.LatestVersion?.ToString() ?? "—";
        var showArrow = state.Status is CliUpdateStatus.Available or CliUpdateStatus.Updating or CliUpdateStatus.ManualOnly;
        SeparatorText = showArrow ? "→" : "·";
        HighlightLatest = state.Status is CliUpdateStatus.Available or CliUpdateStatus.Updating;
        IsUpdating = state.Status == CliUpdateStatus.Updating;
        IsProgressIndeterminate = state.ProgressPercent is null;
        ProgressValue = state.ProgressPercent ?? 0;
        IsError = state.Status == CliUpdateStatus.Failed;
        DetailText = state.Detail ?? "";
        DownloadPageUrl = state.DownloadPageUrl ?? "";

        var adminBlocked = state.Tool != CliToolId.AIUsageMonitor && isAdmin;
        CanClickUpdate = state.Status == CliUpdateStatus.Available && state.CanAutoUpgrade && !adminBlocked;
        IsButtonEnabled = CanClickUpdate && !isBusy;
        CanOpenDownload = state.Tool == CliToolId.AIUsageMonitor &&
            state.Status is CliUpdateStatus.ManualOnly or CliUpdateStatus.Failed &&
            CliUpdateLogic.IsTrustedGitHubUrl(state.DownloadPageUrl);
        CanRetry = state.Status == CliUpdateStatus.Failed;
        IsRetryEnabled = CanRetry && !isBusy;

        (StatusText, StatusTone) = state.Status switch
        {
            CliUpdateStatus.Checking => ("확인 중…", Tone.Neutral),
            CliUpdateStatus.Available => ("업데이트 가능", Tone.Warning),
            CliUpdateStatus.UpToDate => ("최신 버전 유지", Tone.Ok),
            CliUpdateStatus.HigherInstalled => ("상위 버전 유지", Tone.Ok),
            CliUpdateStatus.Updating => (state.ProgressLabel ?? "업데이트 중…", Tone.Info),
            CliUpdateStatus.Updated => ("업데이트 완료", Tone.Ok),
            CliUpdateStatus.Missing => ("미설치", Tone.Neutral),
            CliUpdateStatus.ManualOnly => ("수동 업데이트", Tone.Neutral),
            CliUpdateStatus.Failed => ("실패", Tone.Critical),
            CliUpdateStatus.NoRelease => ("릴리스 없음", Tone.Neutral),
            _ => ("확인 대기", Tone.Neutral),
        };
    }
}

public partial class UpdatesView : UserControl
{
    readonly ObservableCollection<CliUpdateRowViewModel> _rows =
    [
        new(CliToolId.AIUsageMonitor, first: true),
        new(CliToolId.Codex, first: false),
        new(CliToolId.ClaudeCode, first: false),
        new(CliToolId.Antigravity, first: false),
    ];
    CliUpdaterService? _updater;
    bool _isDevSimulation;

    public UpdatesView()
    {
        InitializeComponent();
        ToolRows.ItemsSource = _rows;
    }

    public void Configure(CliUpdaterService? updater, bool isDevSimulation)
    {
        _isDevSimulation = isDevSimulation;
        if (_updater != null) _updater.SnapshotChanged -= OnSnapshotChanged;
        _updater = updater;
        if (_updater != null)
        {
            _updater.SnapshotChanged += OnSnapshotChanged;
            ApplySnapshot(_updater.Current);
        }
        else if (_isDevSimulation)
        {
            ApplySnapshot(DevSnapshot());
        }
    }

    static readonly TimeSpan StaleCheckAge = TimeSpan.FromMinutes(30);
    static readonly TimeSpan FailedRetryCooldown = TimeSpan.FromSeconds(60);

    public void OnShown()
    {
        if (_updater == null || _isDevSimulation) return;
        if (ShouldAutoRefresh(_updater.Current, DateTimeOffset.UtcNow))
            _ = RefreshAsync();
    }

    /// <summary>탭을 열 때 다시 확인할지 정한다. 실패 상태라도 탭을 여닫을 때마다 GitHub API를 부르지 않게 간격을 둔다.</summary>
    internal static bool ShouldAutoRefresh(CliUpdateSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.IsBusy) return false;
        if (snapshot.CheckedAtUtc is not { } checkedAt) return true;
        var hasFailure = false;
        foreach (var t in snapshot.Tools) if (t.Status == CliUpdateStatus.Failed) { hasFailure = true; break; }
        return now - checkedAt > (hasFailure ? FailedRetryCooldown : StaleCheckAge);
    }

    public Task RefreshAsync()
    {
        if (_updater == null || _isDevSimulation) return Task.CompletedTask;
        return _updater.CheckAllAsync(CancellationToken.None);
    }

    void OnSnapshotChanged(CliUpdateSnapshot snapshot) =>
        Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));

    void ApplySnapshot(CliUpdateSnapshot snapshot)
    {
        for (int i = 0; i < _rows.Count && i < snapshot.Tools.Count; i++)
            _rows[i].Apply(snapshot.Tools[i], snapshot.IsAdmin, snapshot.IsBusy);

        AdminBanner.Visibility = snapshot.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        CheckButton.IsEnabled = !snapshot.IsBusy && !_isDevSimulation;
        UpdateAllButton.IsEnabled = !snapshot.IsBusy && !_isDevSimulation && snapshot.UpgradeableCount > 0;
        UpdateAllButton.Content = snapshot.IsBusy && HasUpdating(snapshot) ? "업데이트 중…" : "모두 업데이트";

        if (snapshot.CheckedAtUtc is null && !snapshot.IsBusy)
        {
            SummaryText.Text = "아직 확인하지 않았습니다.";
            ElapsedText.Text = "";
        }
        else if (snapshot.IsBusy)
        {
            SummaryText.Text = FormatSummary(snapshot.Summary);
            ElapsedText.Text = "진행 중…";
        }
        else
        {
            SummaryText.Text = FormatSummary(snapshot.Summary);
            ElapsedText.Text = $"소요 {snapshot.Elapsed.TotalSeconds:0.0}초";
        }
    }

    internal static string FormatSummary(CliUpdateSummary s)
    {
        var text = $"완료 {s.Done}  ·  최신 {s.UpToDate}  ·  상위 버전 {s.Higher}  ·  가능 {s.Available}";
        if (s.Manual > 0) text += $"  ·  수동 {s.Manual}";
        if (s.NoRelease > 0) text += $"  ·  릴리스 없음 {s.NoRelease}";
        text += $"  ·  미설치 {s.Missing}  ·  실패 {s.Failed}";
        return text;
    }

    static bool HasUpdating(CliUpdateSnapshot s)
    {
        foreach (var t in s.Tools)
            if (t.Status == CliUpdateStatus.Updating) return true;
        return false;
    }

    void Check_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (_updater == null || _isDevSimulation) return;
        _ = _updater.UpgradeAllAsync();
    }

    void UpdateOne_Click(object sender, RoutedEventArgs e)
    {
        if (_updater == null || _isDevSimulation) return;
        if (sender is Button { Tag: CliToolId tool })
            _ = _updater.UpgradeOneAsync(tool);
    }

    void OpenDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url } && CliUpdateLogic.IsTrustedGitHubUrl(url))
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
    }

    static CliUpdateSnapshot DevSnapshot() => new()
    {
        CheckedAtUtc = DateTimeOffset.UtcNow,
        Elapsed = TimeSpan.FromSeconds(0.6),
        Tools =
        [
            new CliToolState { Tool = CliToolId.AIUsageMonitor, InstalledVersion = new(1, 5, 0), LatestVersion = new(1, 5, 0), Status = CliUpdateStatus.UpToDate, CanAutoUpgrade = true },
            new CliToolState { Tool = CliToolId.Codex, InstalledVersion = new(0, 179, 0), LatestVersion = new(0, 180, 0), Status = CliUpdateStatus.Available, CanAutoUpgrade = true },
            new CliToolState { Tool = CliToolId.ClaudeCode, InstalledVersion = new(2, 1, 358), LatestVersion = new(2, 1, 352), Status = CliUpdateStatus.HigherInstalled, CanAutoUpgrade = true },
            new CliToolState { Tool = CliToolId.Antigravity, InstalledVersion = new(1, 6, 4), LatestVersion = new(1, 6, 4), Status = CliUpdateStatus.UpToDate, CanAutoUpgrade = true },
        ],
    };

    public void Stop()
    {
        if (_updater != null) _updater.SnapshotChanged -= OnSnapshotChanged;
    }
}
