using System;
using System.Collections.ObjectModel;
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
    string _installed = "—", _latest = "—", _separator = "·", _statusText = "확인 대기", _detail = "";
    bool _highlightLatest, _canClickUpdate, _isButtonEnabled, _canRetry, _isRetryEnabled, _isUpdating, _isError;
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
    public bool IsClaude => Tool == CliToolId.ClaudeCode;
    public bool IsAntigravity => Tool == CliToolId.Antigravity;

    public string InstalledText { get => _installed; private set => Set(ref _installed, value); }
    public string LatestText { get => _latest; private set => Set(ref _latest, value); }
    public string SeparatorText { get => _separator; private set => Set(ref _separator, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public Tone StatusTone { get => _statusTone; private set => Set(ref _statusTone, value); }
    public string DetailText { get => _detail; private set => Set(ref _detail, value); }
    public bool HighlightLatest { get => _highlightLatest; private set => Set(ref _highlightLatest, value); }
    public bool CanClickUpdate { get => _canClickUpdate; private set => Set(ref _canClickUpdate, value); }
    public bool IsButtonEnabled { get => _isButtonEnabled; private set => Set(ref _isButtonEnabled, value); }
    public bool CanRetry { get => _canRetry; private set => Set(ref _canRetry, value); }
    public bool IsRetryEnabled { get => _isRetryEnabled; private set => Set(ref _isRetryEnabled, value); }
    public bool IsUpdating { get => _isUpdating; private set => Set(ref _isUpdating, value); }
    public bool IsError { get => _isError; private set => Set(ref _isError, value); }

    public void Apply(CliToolState state, bool isAdmin, bool isBusy)
    {
        InstalledText = state.InstalledVersion?.ToString() ?? "—";
        LatestText = state.LatestVersion?.ToString() ?? "—";
        var showArrow = state.Status is CliUpdateStatus.Available or CliUpdateStatus.Updating or CliUpdateStatus.ManualOnly;
        SeparatorText = showArrow ? "→" : "·";
        HighlightLatest = state.Status is CliUpdateStatus.Available or CliUpdateStatus.Updating;
        IsUpdating = state.Status == CliUpdateStatus.Updating;
        IsError = state.Status == CliUpdateStatus.Failed;
        DetailText = state.Detail ?? "";
        CanClickUpdate = state.Status == CliUpdateStatus.Available && state.CanAutoUpgrade && !isAdmin;
        IsButtonEnabled = CanClickUpdate && !isBusy;
        CanRetry = state.Status == CliUpdateStatus.Failed;
        IsRetryEnabled = CanRetry && !isBusy;

        (StatusText, StatusTone) = state.Status switch
        {
            CliUpdateStatus.Checking => ("확인 중…", Tone.Neutral),
            CliUpdateStatus.Available => ("업데이트 가능", Tone.Warning),
            CliUpdateStatus.UpToDate => ("최신 버전 유지", Tone.Ok),
            CliUpdateStatus.HigherInstalled => ("상위 버전 유지", Tone.Ok),
            CliUpdateStatus.Updating => ("업데이트 중…", Tone.Info),
            CliUpdateStatus.Updated => ("업데이트 완료", Tone.Ok),
            CliUpdateStatus.Missing => ("미설치", Tone.Neutral),
            CliUpdateStatus.ManualOnly => ("수동 업데이트", Tone.Neutral),
            CliUpdateStatus.Failed => ("실패", Tone.Critical),
            _ => ("확인 대기", Tone.Neutral),
        };
    }
}

public partial class UpdatesView : UserControl
{
    readonly ObservableCollection<CliUpdateRowViewModel> _rows =
    [
        new(CliToolId.Codex, first: true),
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

    public void OnShown()
    {
        if (_updater == null || _isDevSimulation) return;
        var cur = _updater.Current;
        if (cur.IsBusy) return;
        var hasFailure = false;
        foreach (var t in cur.Tools) if (t.Status == CliUpdateStatus.Failed) { hasFailure = true; break; }
        var isStale = cur.CheckedAtUtc is null || DateTimeOffset.UtcNow - cur.CheckedAtUtc.Value > StaleCheckAge;
        if (isStale || hasFailure)
            _ = RefreshAsync();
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

    static string FormatSummary(CliUpdateSummary s)
    {
        var text = $"완료 {s.Done}  ·  최신 {s.UpToDate}  ·  상위 버전 {s.Higher}  ·  가능 {s.Available}";
        if (s.Manual > 0) text += $"  ·  수동 {s.Manual}";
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

    static CliUpdateSnapshot DevSnapshot() => new()
    {
        CheckedAtUtc = DateTimeOffset.UtcNow,
        Elapsed = TimeSpan.FromSeconds(1.5),
        Tools =
        [
            new CliToolState { Tool = CliToolId.Codex, InstalledVersion = new(0, 179, 0), LatestVersion = new(0, 180, 0), Status = CliUpdateStatus.Available, CanAutoUpgrade = true },
            new CliToolState { Tool = CliToolId.ClaudeCode, InstalledVersion = new(2, 1, 357), LatestVersion = new(2, 1, 352), Status = CliUpdateStatus.HigherInstalled, CanAutoUpgrade = true },
            new CliToolState { Tool = CliToolId.Antigravity, InstalledVersion = new(1, 6, 3), LatestVersion = new(1, 6, 3), Status = CliUpdateStatus.UpToDate, CanAutoUpgrade = true },
        ],
    };

    public void Stop()
    {
        if (_updater != null) _updater.SnapshotChanged -= OnSnapshotChanged;
    }
}
