using System;
using System.Drawing;
using System.Windows;
using Forms = System.Windows.Forms;

namespace AIUsageMonitor.Services;

/// <summary>시스템 트레이 아이콘. 왼쪽 클릭: 팝업 토글, 오른쪽 클릭: 메뉴.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly Forms.NotifyIcon _icon;
    readonly Icon _ico;
    public event Action? LeftClick;
    public event Action? OpenDashboard;
    public event Action? Refresh;
    public event Action? OpenSettings;
    public event Action? Exit;
    public event Action? BalloonClicked;

    public TrayIcon()
    {
        var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))!.Stream;
        _ico = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        var menu = new Forms.ContextMenuStrip { Font = new Font("Segoe UI", 9f), ShowImageMargin = false };
        menu.Items.Add("대시보드 열기", null, (_, _) => OpenDashboard?.Invoke());
        menu.Items.Add("새로고침", null, (_, _) => Refresh?.Invoke());
        menu.Items.Add("설정", null, (_, _) => OpenSettings?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => Exit?.Invoke());
        ((Forms.ToolStripMenuItem)menu.Items[0]).Font = new Font(menu.Font, System.Drawing.FontStyle.Bold);

        _icon = new Forms.NotifyIcon
        {
            Icon = _ico,
            Text = "AIUsageMonitor",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) LeftClick?.Invoke(); };
        _icon.BalloonTipClicked += (_, _) => BalloonClicked?.Invoke();
    }

    public void SetTooltip(string text)
    {
        // NotifyIcon.Text 제한(127자)을 넘지 않게 자른다.
        _icon.Text = text.Length <= 127 ? text : text[..127];
    }

    public void ShowBalloon(string title, string text, bool warning)
    {
        try { _icon.ShowBalloonTip(8000, title, text, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info); }
        catch (Exception ex) { Log.Warn($"알림 표시 실패: {ex.GetType().Name}"); }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _ico.Dispose();
    }
}
