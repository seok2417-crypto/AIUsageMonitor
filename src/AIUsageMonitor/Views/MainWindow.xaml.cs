using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Views;

public partial class MainWindow : Window
{
    readonly App _app;
    bool _loadingSettings;
    Storyboard? _spin;
    Process? _claudeLogin;

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        TokensPage.Configure(app.IsDevSimulation);
        UpdatesPage.Configure(app.CliUpdater, app.IsDevSimulation);
        if (app.CliUpdater != null)
        {
            app.CliUpdater.SnapshotChanged += OnCliUpdatesChanged;
            UpdateNavUpdatesBadge(app.CliUpdater.Current.BadgeCount);
        }
        else if (app.IsDevSimulation)
        {
            UpdateNavUpdatesBadge(1);
        }
        Cards.ItemsSource = app.Cards;
        Resets.ItemsSource = app.Resets;
        AlertHistoryList.ItemsSource = app.AlertHistoryView;
        DevBadge.Visibility = app.IsDevSimulation ? Visibility.Visible : Visibility.Collapsed;
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnAnyButtonClick));
        Cards.SizeChanged += (_, _) => UpdateColumns();
        Cards.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (Cards.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated) UpdateColumns();
        };
        Loaded += (_, _) => { UpdateColumns(); NativeUi.ApplyWindowFrame(this, _app.IsDarkTheme); };
        StateChanged += (_, _) => OnStateChanged();
        InputBindings.Add(new KeyBinding(new RelayCommand(RefreshCurrentPage), Key.R, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(RefreshCurrentPage), Key.F5, ModifierKeys.None));
        LoadSettingsToUi();
    }

    /// <summary>창 폭에 따라 3열·2열·1열로 반응형 배치하고, 넓은 Antigravity 카드는 내부 2열로 표시한다.</summary>
    void UpdateColumns()
    {
        var panel = FindChild<WrapPanel>(Cards);
        var width = Cards.ActualWidth;
        var count = _app.Cards.Count;
        if (panel == null || width <= 0 || count == 0) return;

        var columns = count >= 3 && width >= 1060 ? 3 : (count >= 2 && width >= 720 ? 2 : 1);
        panel.ItemWidth = double.NaN;

        var hasWideAgIn3Col = columns == 3 && count == 3 && _app.Cards.Any(c => c.IsAntigravity);
        var normal3W = hasWideAgIn3Col ? Math.Floor(width / 3.35) : Math.Floor(width / 3);
        var ag3W = hasWideAgIn3Col ? Math.Floor(width - normal3W * 2) : normal3W;
        var col2W = Math.Floor(width / 2);
        var fullW = Math.Floor(width);

        for (int i = 0; i < count; i++)
        {
            var card = _app.Cards[i];
            double cardWidth = columns switch
            {
                3 => card.IsAntigravity ? ag3W : normal3W,
                2 => (count % 2 == 1 && i == count - 1) ? fullW : col2W,
                _ => fullW,
            };
            if (Cards.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container)
                container.Width = cardWidth;
            card.SetWideLayout(columns >= 2 && cardWidth >= 500);
        }
    }

    void OnStateChanged()
    {
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        // 최대화 시 화면 밖으로 잘리는 테두리 보정
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    public void ShowPage(string page)
    {
        (page switch { "tokens" => NavTokens, "updates" => NavUpdates, "alerts" => NavAlerts, "settings" => NavSettings, _ => NavOverview }).IsChecked = true;
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (OverviewPage == null) return;
        OverviewPage.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TokensPage.Visibility = NavTokens.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdatesPage.Visibility = NavUpdates.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AlertsPage.Visibility = NavAlerts.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavUpdates.IsChecked == true) UpdatesPage.OnShown();
        if (NavSettings.IsChecked == true) LoadSettingsToUi();
    }

    void OnCliUpdatesChanged(CliUpdateSnapshot snapshot) =>
        Dispatcher.BeginInvoke(() => UpdateNavUpdatesBadge(snapshot.BadgeCount));

    void UpdateNavUpdatesBadge(int count)
    {
        NavUpdatesBadgeText.Text = count > 9 ? "9+" : count.ToString();
        NavUpdatesBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Render(DateTimeOffset now)
    {
        var refreshing = _app.Cards.Any(c => c.IsRefreshing);
        RefreshStatus.Text = refreshing ? "확인 중…" : "자동 갱신";
        if (NavSettings.IsChecked == true) UpdateClaudeLogin();
        SetSpinning(refreshing);
        ResetsEmpty.Visibility = _app.Resets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertHistoryEmpty.Visibility = _app.AlertHistoryView.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var tz = TimeZoneInfo.Local;
        var offset = tz.GetUtcOffset(now);
        FooterText.Text = $"시간은 이 PC의 시간대({tz.StandardName}, UTC{(offset >= TimeSpan.Zero ? "+" : "-")}{offset:hh\\:mm})로 표시합니다. 각 서비스의 확인 시각은 카드마다 따로 표시됩니다.";
        UpdateColumns();
    }

    void SetSpinning(bool on)
    {
        if (on && _spin == null)
        {
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever };
            _spin = new Storyboard();
            Storyboard.SetTarget(anim, RefreshGlyph);
            Storyboard.SetTargetProperty(anim, new PropertyPath("RenderTransform.Angle"));
            _spin.Children.Add(anim);
            _spin.Begin();
        }
        else if (!on && _spin != null)
        {
            _spin.Stop();
            _spin = null;
            RefreshSpin.Angle = 0;
        }
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => _app.RefreshNow();
    void RefreshCurrentPage()
    {
        if (NavTokens.IsChecked == true) _ = TokensPage.RefreshAsync();
        else if (NavUpdates.IsChecked == true) _ = UpdatesPage.RefreshAsync();
        else _app.RefreshNow();
    }

    void OnAnyButtonClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: ProviderCardViewModel card }) return;
        switch (card.ActionId)
        {
            case "link-claude": ShowPage("settings"); DoClaudeLink(); break;
            case "login-claude": StartClaudeLogin(); break;
            case "retry": _app.RefreshNow(); break;
            case "help": _app.OpenHelp(card.Provider); break;
        }
        e.Handled = true;
    }

    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_app.IsExiting)
        {
            // 닫기 = 트레이로 최소화
            e.Cancel = true;
            Hide();
            _app.OnDashboardHidden();
        }
        else
        {
            TokensPage.Stop();
            UpdatesPage.Stop();
            if (_app.CliUpdater != null) _app.CliUpdater.SnapshotChanged -= OnCliUpdatesChanged;
            _claudeLogin?.Dispose();
        }
        base.OnClosing(e);
    }

    protected override void OnActivated(EventArgs e) { base.OnActivated(e); _app.OnDashboardVisibilityChanged(); }
    protected override void OnDeactivated(EventArgs e) { base.OnDeactivated(e); _app.OnDashboardVisibilityChanged(); }

    // ───── 설정 ─────
    public void LoadSettingsToUi()
    {
        _loadingSettings = true;
        var s = _app.Settings;
        UsageAlertsToggle.IsChecked = s.UsageAlerts;
        ResetAlertsToggle.IsChecked = s.ResetAlerts;
        ThemeSystem.IsChecked = s.Theme == AppTheme.System;
        ThemeLight.IsChecked = s.Theme == AppTheme.Light;
        ThemeDark.IsChecked = s.Theme == AppTheme.Dark;
        ShowCodexToggle.IsChecked = s.ShowCodex;
        ShowClaudeToggle.IsChecked = s.ShowClaude;
        ShowAntigravityToggle.IsChecked = s.ShowAntigravity;
        ClaudeDirectToggle.IsChecked = s.ClaudeDirectQuery;
        AutoStartToggle.IsChecked = AutoStart.IsEnabled();
        _loadingSettings = false;

        var linked = ClaudeCollector.IsStatuslineLinked();
        var current = linked && ClaudeCollector.IsLinkPathCurrent();
        _loadingSettings = true;
        ClaudeLinkToggle.IsChecked = linked;
        _loadingSettings = false;
        var needsRelink = linked && !current;
        ClaudeLinkNotice.Text = needsRelink ? "프로그램 위치나 연동 명령 형식이 바뀌어 다시 연동이 필요합니다." : "";
        ClaudeLinkNotice.Visibility = needsRelink ? Visibility.Visible : Visibility.Collapsed;
        ClaudeRelinkButton.Visibility = needsRelink ? Visibility.Visible : Visibility.Collapsed;
        UpdateClaudeLogin();

        var codexExe = CodexLocator.Find();
        CodexState.Text = codexExe == null ? "Codex · 설치를 찾지 못했습니다" : "Codex · 감지됨";
        var agyExe = AntigravityCollector.FindExecutable();
        AntigravityState.Text = agyExe == null ? "Antigravity · agy CLI를 찾지 못했습니다" : "Antigravity · 감지됨";
        AboutText.Text = $"AIUsageMonitor {typeof(App).Assembly.GetName().Version?.ToString(3)} · 데이터 폴더: {AppPaths.DataDir}\n" +
                         "모니터는 모델을 호출하지 않으며, 한도 구매나 초기화 크레딧 사용 같은 동작을 하지 않습니다.";
    }

    void UpdateClaudeLogin()
    {
        var directOn = _app.Settings.ClaudeDirectQuery;
        ClaudeDirectAvailability.Visibility = directOn ? Visibility.Visible : Visibility.Collapsed;
        ClaudeLoginButton.Visibility = directOn ? Visibility.Visible : Visibility.Collapsed;
        if (!directOn) return;
        var login = ClaudeLogin.Read();
        var now = DateTimeOffset.UtcNow;
        ClaudeDirectAvailability.Text = login.HasUsableAccess(now)
            ? "Claude Code 로그인 연결됨"
            : login.CanRefresh(now) ? "Claude Code 로그인 연결됨 · 필요 시 자동 갱신" : ClaudeLogin.SignInMessage;
    }

    void ClaudeLogin_Click(object sender, RoutedEventArgs e) => StartClaudeLogin();

    void StartClaudeLogin()
    {
        if (_app.IsDevSimulation) return;
        try
        {
            if (_claudeLogin is { HasExited: false }) return;
            _claudeLogin?.Dispose();
            _claudeLogin = null;
            var exe = ClaudeTokenKeeper.FindClaudeExe();
            if (exe == null) throw new InvalidOperationException();
            _claudeLogin = Process.Start(new ProcessStartInfo(exe, "auth login --claudeai")
            {
                UseShellExecute = true,
                WorkingDirectory = AppPaths.DataDir,
            }) ?? throw new InvalidOperationException();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, "Claude Code를 실행할 수 없습니다. 설치한 뒤 터미널에서 claude auth login --claudeai를 실행해 주세요.",
                "AIUsageMonitor", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || ThemeSystem == null || AutoStartToggle == null) return;
        if (sender is RadioButton { IsChecked: false }) return;
        var s = _app.Settings;
        s.UsageAlerts = UsageAlertsToggle.IsChecked == true;
        s.ResetAlerts = ResetAlertsToggle.IsChecked == true;
        s.Theme = ThemeDark.IsChecked == true ? AppTheme.Dark : ThemeLight.IsChecked == true ? AppTheme.Light : AppTheme.System;
        s.ShowCodex = ShowCodexToggle.IsChecked == true;
        s.ShowClaude = ShowClaudeToggle.IsChecked == true;
        var antigravityEnabled = !s.ShowAntigravity && ShowAntigravityToggle.IsChecked == true;
        s.ShowAntigravity = ShowAntigravityToggle.IsChecked == true;
        var directChanged = s.ClaudeDirectQuery != (ClaudeDirectToggle.IsChecked == true);
        s.ClaudeDirectQuery = ClaudeDirectToggle.IsChecked == true;
        _app.SaveSettings();
        _app.ApplyTheme();
        _app.RenderAll();
        if (directChanged) UpdateClaudeLogin();
        if (directChanged || antigravityEnabled) _app.RefreshNow(force: true);
    }

    void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var want = AutoStartToggle.IsChecked == true;
        if (!AutoStart.Set(want))
        {
            _loadingSettings = true;
            AutoStartToggle.IsChecked = AutoStart.IsEnabled();
            _loadingSettings = false;
            MessageBox.Show(this, "자동 시작 설정을 변경하지 못했습니다.", "AIUsageMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _app.Settings.AutoStart = AutoStart.IsEnabled();
        _app.SaveSettings();
    }

    void ClaudeLinkToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (ClaudeLinkToggle.IsChecked == true) DoClaudeLink();
        else DoClaudeUnlink();
    }

    void ClaudeLink_Click(object sender, RoutedEventArgs e) => DoClaudeLink();

    void DoClaudeLink()
    {
        var r = ClaudeLinkService.Link();
        ShowLinkResult(r.message);
        LoadSettingsToUi();
        _app.RefreshNow(force: true);
    }

    void DoClaudeUnlink()
    {
        var r = ClaudeLinkService.Unlink();
        ShowLinkResult(r.message);
        LoadSettingsToUi();
        _app.RefreshNow(force: true);
    }

    void ShowLinkResult(string message)
    {
        ClaudeLinkResult.Text = message;
        ClaudeLinkResult.Visibility = Visibility.Visible;
    }

    void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.DataDir}\"") { UseShellExecute = true }); } catch { }
    }

    void Exit_Click(object sender, RoutedEventArgs e) => _app.ExitApp();

    static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            var r = FindChild<T>(c);
            if (r != null) return r;
        }
        return null;
    }
}

public sealed class RelayCommand : ICommand
{
    readonly Action _a;
    public RelayCommand(Action a) => _a = a;
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? p) => true;
    public void Execute(object? p) => _a();
}
