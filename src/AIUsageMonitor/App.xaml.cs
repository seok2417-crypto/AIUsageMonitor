using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;
using AIUsageMonitor.Views;
using Microsoft.Win32;

namespace AIUsageMonitor;

public sealed class AlertHistoryRow
{
    public required string Title { get; init; }
    public required string Body { get; init; }
    public required string When { get; init; }
}

/// <summary>앱 전체 수명 관리: 설정, 갱신 관리자, 트레이, 창, 알림.</summary>
public partial class App : Application
{
    public string[] Args { get; set; } = Array.Empty<string>();
    public AppSettings Settings { get; private set; } = new();
    public UsageMonitor Monitor { get; private set; } = null!;
    public CliUpdaterService? CliUpdater { get; private set; }
    public ObservableCollection<ProviderCardViewModel> Cards { get; } = new();
    public ObservableCollection<ResetItemViewModel> Resets { get; } = new();
    public ObservableCollection<AlertHistoryRow> AlertHistoryView { get; } = new();
    public bool IsDevSimulation { get; private set; }
    public bool IsExiting { get; private set; }
    public bool IsDarkTheme { get; private set; }

    readonly Dictionary<ProviderId, ProviderCardViewModel> _cardByProvider = new();
    AlertHistory _history = new();
    MainWindow? _main;
    TrayPopup? _popup;
    TrayIcon? _tray;
    JobObject? _job;
    ClaudeCollector? _claudeCollector;
    readonly ClaudeAuthAlertGate _claudeAuthAlert = new();
    readonly CancellationTokenSource _appCts = new();
    DispatcherTimer? _uiTimer;
    bool _renderQueued;
    (DateTime stamp, bool linked, bool current) _linkCache = (DateTime.MinValue, false, false);

    bool HasArg(string a) => Args.Contains(a, StringComparer.OrdinalIgnoreCase);
    string? ArgValue(string a) { var i = Array.FindIndex(Args, x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < Args.Length ? Args[i + 1] : null; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) => { Log.Error("UI 예외", ex.Exception); ex.Handled = true; };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("백그라운드 예외", ex.Exception); ex.SetObserved(); };

        IsDevSimulation = HasArg("--dev-sim");
        Settings = JsonStore.Load(AppPaths.Settings, () => new AppSettings(), Log.Warn);
        if (!IsDevSimulation) _history = JsonStore.Load(AppPaths.AlertHistory, () => new AlertHistory(), Log.Warn);
        if (HasArg("--theme")) Settings.Theme = Enum.TryParse<AppTheme>(ArgValue("--theme"), true, out var t) ? t : Settings.Theme;
        ApplyTheme();
        Log.Info($"시작 v{typeof(App).Assembly.GetName().Version?.ToString(3)} dev={IsDevSimulation}");

        _job = new JobObject();
        IUsageCollector[] collectors = IsDevSimulation
            ? Enum.GetValues<ProviderId>().Select(p => new DevSimulationCollector(p, ArgValue("--dev-sim") ?? "normal")).ToArray()
            : [new CodexCollector(_job), _claudeCollector = new ClaudeCollector(() => Settings, new ClaudeTokenKeeper(_job)), new AntigravityCollector()];
        Monitor = new UsageMonitor(collectors, () => Settings, persist: !IsDevSimulation);
        if (!IsDevSimulation)
        {
            CliUpdater = new CliUpdaterService(_job, Monitor);
            CliUpdater.RestartRequested += () => Dispatcher.BeginInvoke(ExitApp);
        }
        Monitor.Changed += _ => QueueRender();
        Monitor.Alerts += alerts => Dispatcher.BeginInvoke(() => ShowAlerts(alerts));
        if (_claudeCollector != null) _claudeCollector.AuthStateChanged += (_, _) => QueueRender();
        SyncCards();
        RebuildHistoryView();

        _tray = new TrayIcon();
        _tray.LeftClick += TogglePopup;
        _tray.OpenDashboard += () => ShowDashboard(null);
        _tray.Refresh += () => RefreshNow();
        _tray.OpenSettings += () => ShowDashboard("settings");
        _tray.Exit += ExitApp;
        _tray.BalloonClicked += () => ShowDashboard(null);

        _main = new MainWindow(this);
        _popup = new TrayPopup(this);
        RenderAll();
        if (!HasArg("--background")) _main.Show();
        OnDashboardVisibilityChanged();
        Monitor.Start();
        if (CliUpdater != null)
        {
            var updater = CliUpdater;
            var ct = _appCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    await updater.CheckAllAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warn($"시작 시 CLI 업데이트 확인 실패: {ex.GetType().Name}"); }
            });
        }

        // 카운트다운·오래됨 표시는 로컬 계산(서버 요청 없음)
        _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        _uiTimer.Tick += (_, _) => RenderAll();
        _uiTimer.Start();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnTimeChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        if (ArgValue("--screenshot") is string dir) _ = new ScreenshotRunner(this, _main, _popup, dir).RunAsync();
        if (ArgValue("--dev-stress") is string rounds && int.TryParse(rounds, out var n)) _ = new StressRunner(this, _main, n).RunAsync();
        if (HasArg("--open-popup")) Dispatcher.BeginInvoke(async () => { await Task.Delay(2500); ShowPopupAtTrayCorner(); });

        // 새 버전이 첫 화면까지 정상 시작된 뒤에만 이전 버전 백업을 지운다.
        if (!IsDevSimulation)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (!IsExiting) _ = Task.Run(() => CliUpdaterService.CleanupSelfUpdateLeftovers(Environment.ProcessPath));
            });
    }

    void OnPowerModeChanged(object? s, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            Log.Info("절전 복귀: 갱신을 한 번으로 합침");
            Monitor.OnResume();
            Dispatcher.BeginInvoke(RenderAll);
        }
    }

    void OnTimeChanged(object? s, EventArgs e)
    {
        Log.Info("시스템 시각 변경");
        TimeZoneInfo.ClearCachedData();
        Monitor.OnResume();
        Dispatcher.BeginInvoke(RenderAll);
    }

    void OnUserPreferenceChanged(object? s, UserPreferenceChangedEventArgs e)
    {
        if (Settings.Theme == AppTheme.System && e.Category == UserPreferenceCategory.General)
            Dispatcher.BeginInvoke(ApplyTheme);
    }

    public void ApplyTheme()
    {
        var dark = Settings.Theme == AppTheme.Dark || (Settings.Theme == AppTheme.System && NativeUi.SystemUsesDarkTheme());
        if (dark == IsDarkTheme && Resources.MergedDictionaries.Count > 0 && _themeApplied) return;
        _themeApplied = true;
        IsDarkTheme = dark;
        var dict = new ResourceDictionary { Source = new Uri($"Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
        foreach (var value in dict.Values)
            if (value is Freezable { CanFreeze: true, IsFrozen: false } freezable) freezable.Freeze();
        Resources.MergedDictionaries[0] = dict;
        if (_main != null) NativeUi.ApplyWindowFrame(_main, dark);
    }
    bool _themeApplied;

    public void SaveSettings()
    {
        if (!IsDevSimulation)
        {
            try { JsonStore.Save(AppPaths.Settings, Settings); }
            catch (Exception ex) { Log.Error("설정 저장 실패", ex); }
        }
        SyncCards();
    }

    void SyncCards()
    {
        var desired = Monitor.Providers.Where(Settings.IsProviderShown).OrderBy(p => p).ToList();
        for (int i = Cards.Count - 1; i >= 0; i--)
            if (!desired.Contains(Cards[i].Provider)) Cards.RemoveAt(i);
        for (int i = 0; i < desired.Count; i++)
        {
            var p = desired[i];
            if (!_cardByProvider.TryGetValue(p, out var vm)) _cardByProvider[p] = vm = new ProviderCardViewModel(p);
            if (!Cards.Contains(vm)) Cards.Insert(Math.Min(i, Cards.Count), vm);
        }
    }

    void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { _renderQueued = false; RenderAll(); });
    }

    (bool linked, bool current) ClaudeLinkState()
    {
        try
        {
            var stamp = File.Exists(AppPaths.ClaudeSettings) ? File.GetLastWriteTimeUtc(AppPaths.ClaudeSettings) : DateTime.MinValue;
            if (stamp != _linkCache.stamp)
                _linkCache = (stamp, ClaudeCollector.IsStatuslineLinked(), ClaudeCollector.IsLinkPathCurrent());
        }
        catch { }
        return (_linkCache.linked, _linkCache.current);
    }

    public void RenderAll()
    {
        if (IsExiting) return;
        var now = DateTimeOffset.UtcNow;
        var tz = TimeZoneInfo.Local;
        var (linked, current) = IsDevSimulation ? (false, false) : ClaudeLinkState();
        var snaps = new List<ProviderSnapshot>();
        var claudeRefreshing = Settings.ClaudeDirectQuery &&
            _claudeCollector?.DirectAuthState == ClaudeCollector.AuthState.Refreshing;
        foreach (var card in Cards)
        {
            var (snap, rateLimitRetry, forecasts) = Monitor.GetDisplayState(card.Provider, now, _main?.IsVisible == true);
            snaps.Add(snap);
            var loginNeeded = card.Provider == ProviderId.Claude && Settings.ClaudeDirectQuery &&
                _claudeCollector?.DirectAuthState == ClaudeCollector.AuthState.Failed;
            card.Update(snap, now, tz, linked, current, loginNeeded, rateLimitRetry, forecasts,
                card.Provider == ProviderId.Claude && claudeRefreshing);
        }
        var resets = ResetItemViewModel.Build(snaps, now, tz, 4);
        Resets.Clear();
        foreach (var r in resets) Resets.Add(r);
        _tray?.SetTooltip(TrayText.Tooltip(snaps, now, claudeRefreshing));
        CheckClaudeAuth();
        _main?.Render(now);
    }

    /// <summary>Claude 직접 조회가 로그인 문제로 멈추면(자동 연장 실패 포함) 한 번만 알린다. 해결되면 다시 알릴 수 있게 초기화.</summary>
    void CheckClaudeAuth()
    {
        if (!Settings.ShowClaude || !Settings.ClaudeDirectQuery || _claudeCollector == null) return;
        if (!_claudeAuthAlert.ShouldNotify(_claudeCollector.DirectAuthState, _claudeCollector.DirectQueryProblem)) return;
        const string title = "Claude 다시 로그인 필요";
        const string body = "대시보드에서 ‘Claude 다시 로그인’을 누르면 브라우저 인증을 시작합니다.";
        _tray?.ShowBalloon(title, body, true);
        Log.Info("Claude 로그인 문제 알림 표시");
        _history.Items.Insert(0, new AlertHistoryItem { AtUtc = DateTimeOffset.UtcNow, Provider = ProviderId.Claude, Title = title, Body = body });
        if (_history.Items.Count > 30) _history.Items.RemoveRange(30, _history.Items.Count - 30);
        if (!IsDevSimulation) { try { JsonStore.Save(AppPaths.AlertHistory, _history); } catch { } }
        RebuildHistoryView();
    }

    public void RefreshNow(bool force = false)
    {
        Monitor.RefreshAll(manual: !force);
        RenderAll();
    }

    public void ShowDashboard(string? page)
    {
        if (_main == null || IsExiting) return;
        _popup?.HidePopup();
        if (!_main.IsVisible) _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
        _main.Topmost = true; _main.Topmost = false; // 다른 창 뒤에 있을 때 앞으로
        NativeUi.SetForegroundWindow(new WindowInteropHelper(_main).Handle);
        if (page != null) _main.ShowPage(page);
        OnDashboardVisibilityChanged();
        RenderAll();
    }

    public void OpenHelp(ProviderId p) => ShowDashboard("settings");

    public void OnDashboardHidden()
    {
        OnDashboardVisibilityChanged();
        if (!Settings.CloseToTrayHintShown)
        {
            Settings.CloseToTrayHintShown = true;
            SaveSettings();
            _tray?.ShowBalloon("AIUsageMonitor는 트레이에서 계속 실행됩니다", "완전히 끄려면 트레이 아이콘을 오른쪽 클릭해 '종료'를 누르세요.", false);
        }
    }

    public void OnDashboardVisibilityChanged()
    {
        if (Monitor == null || _main == null) return;
        var fg = (_main.IsVisible && _main.WindowState != WindowState.Minimized) || (_popup?.IsVisible ?? false);
        Monitor.SetForeground(fg);
    }

    // ───── 트레이 팝업 ─────
    void TogglePopup()
    {
        if (_popup == null) return;
        if (_popup.IsVisible) { _popup.HidePopup(); return; }
        // 팝업이 외부 클릭(=이 아이콘 클릭)으로 방금 닫혔다면 다시 열지 않는다.
        if ((DateTime.UtcNow - _popup.LastHiddenUtc).TotalMilliseconds < 400) return;
        var (x, y) = NativeUi.CursorPosition();
        ShowPopupAt(x, y);
    }

    void ShowPopupAt(int x, int y)
    {
        if (_popup == null) return;
        RenderAll();
        _popup.SetAnchor(x, y);
        NativeUi.PlacePopup(_popup, x, y);
        _popup.Show();
        NativeUi.PlacePopup(_popup, x, y); // 다른 DPI 모니터로 옮겨진 뒤 크기 재계산
        _popup.Activate();
        NativeUi.SetForegroundWindow(new WindowInteropHelper(_popup).Handle);
        OnDashboardVisibilityChanged();
    }

    /// <summary>점검용: 주 모니터 작업 영역의 오른쪽 아래(일반적인 트레이 위치)에 팝업을 연다.</summary>
    public void ShowPopupAtTrayCorner()
    {
        var wa = SystemParameters.WorkArea;
        var src = PresentationSource.FromVisual(_main!);
        var scale = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        ShowPopupAt((int)((wa.Right - 60) * scale), (int)((wa.Bottom + 20) * scale));
    }

    public TrayPopup? Popup => _popup;

    // ───── 알림 ─────
    void ShowAlerts(IReadOnlyList<AlertEvent> alerts)
    {
        if (IsExiting || alerts.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        var lines = new List<(string title, string body, ProviderId p)>();
        foreach (var a in alerts)
        {
            var name = ProviderInfo.Name(a.Provider);
            var w = Monitor.Get(a.Provider).Windows.FirstOrDefault(x => x.Id == a.WindowId);
            var reset = TimeText.ResetLine(w?.ResetsAtUtc, now, TimeZoneInfo.Local);
            if (a.Kind == AlertKind.Threshold)
            {
                var title = a.UsedPercent >= 100 ? $"{name} {a.WindowName} 한도 도달" : $"{name} {a.WindowName} {a.Threshold}% 이상 사용";
                var body = $"현재 사용률 {TimeText.Percent(a.UsedPercent)}% · {reset}";
                if (a.Initial) body = "연결 시점에 이미 사용률이 높습니다. " + body;
                lines.Add((title, body, a.Provider));
            }
            else lines.Add(($"{name} {a.WindowName} 초기화 확인", $"새로 확인한 사용률 {TimeText.Percent(a.UsedPercent)}%", a.Provider));
        }
        string bTitle, bBody;
        if (lines.Count == 1) (bTitle, bBody) = (lines[0].title, lines[0].body);
        else { bTitle = $"한도 알림 {lines.Count}건"; bBody = string.Join("\n", lines.Select(l => l.title)); }
        _tray?.ShowBalloon(bTitle, bBody, alerts.Any(a => a.Kind == AlertKind.Threshold));
        Log.Info($"알림 {lines.Count}건 표시");

        foreach (var l in lines)
            _history.Items.Insert(0, new AlertHistoryItem { AtUtc = now, Provider = l.p, Title = l.title, Body = l.body });
        if (_history.Items.Count > 30) _history.Items.RemoveRange(30, _history.Items.Count - 30);
        if (!IsDevSimulation)
        {
            try { JsonStore.Save(AppPaths.AlertHistory, _history); } catch (Exception ex) { Log.Warn($"알림 기록 저장 실패: {ex.GetType().Name}"); }
        }
        RebuildHistoryView();
    }

    void RebuildHistoryView()
    {
        AlertHistoryView.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var h in _history.Items)
            AlertHistoryView.Add(new AlertHistoryRow { Title = h.Title, Body = h.Body, When = TimeText.ClockLabel(h.AtUtc, now, TimeZoneInfo.Local) });
    }

    // ───── 종료 ─────
    public async void ExitApp()
    {
        if (IsExiting) return;
        IsExiting = true;
        Log.Info("종료 요청");
        if (CliUpdater?.IsUpgrading == true)
        {
            if (CliUpdater.IsSelfUpgrading)
                _tray?.ShowBalloon("앱 업데이트를 정리하고 종료합니다", "다운로드 중이면 취소하고, 교체 중이면 마친 뒤 종료합니다.", false);
            else
                _tray?.ShowBalloon("CLI 업데이트 완료 후 종료합니다", "설치 손상을 막기 위해 진행 중인 업데이트가 끝날 때까지 기다립니다.", false);
            await CliUpdater.ShutdownAsync(TimeSpan.FromMinutes(5));
        }
        else if (CliUpdater != null)
        {
            await CliUpdater.ShutdownAsync(TimeSpan.FromSeconds(2));
        }
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _uiTimer?.Stop();
        _appCts.Cancel();
        _tray?.Dispose();
        _popup?.Close();
        _main?.Close();
        try { await Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { Log.Warn($"종료 정리 지연: {ex.GetType().Name}"); }
        CliUpdater?.Dispose();
        _appCts.Dispose();
        _job?.Dispose(); // 남은 자식 프로세스도 함께 정리
        Log.Info("종료 완료");
        Shutdown();
    }
}
