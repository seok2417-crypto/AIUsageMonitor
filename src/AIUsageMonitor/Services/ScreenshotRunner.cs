using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIUsageMonitor.Core;
using AIUsageMonitor.Views;

namespace AIUsageMonitor.Services;

/// <summary>
/// 검증용(<c>--screenshot &lt;폴더&gt;</c>): 실제 WPF 화면 트리를 테마·창 크기·배율(100/150/200%)별로 PNG로 렌더링한 뒤 종료한다.
/// </summary>
public sealed class ScreenshotRunner
{
    readonly App _app;
    readonly MainWindow _main;
    readonly TrayPopup _popup;
    readonly string _dir;

    public ScreenshotRunner(App app, MainWindow main, TrayPopup popup, string dir)
    {
        _app = app; _main = main; _popup = popup; _dir = dir;
    }

    public async Task RunAsync()
    {
        try
        {
            Directory.CreateDirectory(_dir);
            // 데이터 수집 대기(최대 30초)
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(500);
                if (_app.Cards.All(c => !c.IsRefreshing && c.StatusText != "확인 중")) break;
            }
            await Task.Delay(500);
            var original = _app.Settings.Theme;
            if (!_main.IsVisible) _main.Show();

            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                _app.Settings.Theme = theme;
                _app.ApplyTheme();
                var t = theme == AppTheme.Light ? "light" : "dark";
                foreach (var (w, h) in new[] { (1920, 1080), (1040, 720), (760, 560) })
                {
                    _main.ShowPage("overview");
                    _main.WindowState = WindowState.Normal;
                    _main.Width = w; _main.Height = h;
                    _app.RenderAll();
                    await Settle();
                    Save(_main.Content as FrameworkElement, $"dashboard-{t}-{w}x{h}-100.png", 1.0);
                    if (theme == AppTheme.Light && w == 1040)
                    {
                        Save(_main.Content as FrameworkElement, $"dashboard-{t}-{w}x{h}-150.png", 1.5);
                        Save(_main.Content as FrameworkElement, $"dashboard-{t}-{w}x{h}-200.png", 2.0);
                    }
                    if (w != 1920)
                    {
                        _main.ShowPage("tokens");
                        await _main.TokensPage.RefreshAsync();
                        await Settle();
                        Save(_main.Content as FrameworkElement, $"tokens-{t}-{w}x{h}-100.png", 1.0);
                    }
                }
                foreach (var page in new[] { "settings", "alerts" })
                {
                    _main.ShowPage(page);
                    _main.Width = 1040; _main.Height = 720;
                    await Settle();
                    Save(_main.Content as FrameworkElement, $"{page}-{t}-100.png", 1.0);
                }
                _main.ShowPage("overview");

                _app.ShowPopupAtTrayCorner();
                await Settle();
                Save(_popup, $"tray-{t}-100.png", 1.0);
                if (theme == AppTheme.Light) Save(_popup, $"tray-{t}-200.png", 2.0);
                _popup.HidePopup();
            }
            _app.Settings.Theme = original;
            Log.Info($"스크린샷 저장 완료: {_dir}");
        }
        catch (Exception ex) { Log.Error("스크린샷 실패", ex); }
        _app.ExitApp();
    }

    static async Task Settle()
    {
        await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        await Task.Delay(400);
        await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    void Save(FrameworkElement? el, string name, double scale)
    {
        if (el == null) return;
        el.UpdateLayout();
        var w = el.ActualWidth; var h = el.ActualHeight;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(w * scale), (int)Math.Ceiling(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            Brush bg = el == _main.Content ? (Brush)Application.Current.FindResource("WindowBg") : new SolidColorBrush(Color.FromRgb(0x2B, 0x30, 0x38)); // 트레이: 바탕화면 대신 어두운 배경
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);
        rtb.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(_dir, name));
        enc.Save(fs);
    }
}
