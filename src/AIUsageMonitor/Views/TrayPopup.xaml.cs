using System;
using System.Windows;
using System.Windows.Input;

namespace AIUsageMonitor.Views;

/// <summary>트레이 아이콘 왼쪽 클릭으로 여는 간결한 팝업. Esc·외부 클릭으로 닫힌다.</summary>
public partial class TrayPopup : Window
{
    readonly App _app;
    (int x, int y)? _anchor;
    bool _placementQueued;
    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    public TrayPopup(App app)
    {
        _app = app;
        InitializeComponent();
        Cards.ItemsSource = app.Cards;
        DevBadge.Visibility = app.IsDevSimulation ? Visibility.Visible : Visibility.Collapsed;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { HidePopup(); e.Handled = true; } };
        Deactivated += (_, _) => HidePopup();
        SizeChanged += (_, _) =>
        {
            if (!IsVisible || _anchor == null || _placementQueued) return;
            _placementQueued = true;
            Dispatcher.BeginInvoke(() =>
            {
                _placementQueued = false;
                if (IsVisible && _anchor is { } at) Services.NativeUi.PlacePopup(this, at.x, at.y);
            });
        };
    }

    internal void SetAnchor(int x, int y) => _anchor = (x, y);

    public void HidePopup()
    {
        if (!IsVisible) return;
        LastHiddenUtc = DateTime.UtcNow;
        Hide();
        _app.OnDashboardVisibilityChanged();
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => _app.RefreshNow();
    void Settings_Click(object sender, RoutedEventArgs e) { HidePopup(); _app.ShowDashboard("settings"); }
    void Open_Click(object sender, RoutedEventArgs e) { HidePopup(); _app.ShowDashboard(null); }
}
