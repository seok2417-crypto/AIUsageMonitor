using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using AIUsageMonitor.Core;
using static AIUsageMonitor.Core.PopupGeometry;

namespace AIUsageMonitor.Services;

public static class NativeUi
{
    /// <summary>Windows 11 둥근 모서리와 다크 모드 테두리 적용(지원되지 않으면 무시).</summary>
    public static void ApplyWindowFrame(Window w, bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            int d = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref d, sizeof(int));
        }
        catch { }
    }

    /// <summary>팝업을 커서가 있는 모니터의 작업 영역 안에 배치한다(모니터별 DPI 반영).</summary>
    public static void PlacePopup(Window popup, int cursorX, int cursorY)
    {
        var hwnd = new WindowInteropHelper(popup).EnsureHandle();
        var mon = MonitorFromPoint(new POINT { X = cursorX, Y = cursorY }, 2 /* NEAREST */);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return;
        var scale = 1.0;
        try { if (GetDpiForMonitor(mon, 0, out var dpiX, out _) == 0 && dpiX > 0) scale = dpiX / 96.0; } catch { }

        var autoHideGap = mi.rcWork.Left == mi.rcMonitor.Left && mi.rcWork.Top == mi.rcMonitor.Top
            && mi.rcWork.Right == mi.rcMonitor.Right && mi.rcWork.Bottom == mi.rcMonitor.Bottom ? 56 : 0;
        popup.MaxHeight = Math.Max(1, (mi.rcWork.Bottom - mi.rcWork.Top - autoHideGap) / scale);
        popup.MaxWidth = Math.Max(1, (mi.rcWork.Right - mi.rcWork.Left - autoHideGap) / scale);
        var dipW = Math.Min(popup.Width, popup.MaxWidth);
        popup.Measure(new Size(dipW, popup.MaxHeight));
        var dipH = Math.Min(popup.DesiredSize.Height, popup.MaxHeight);
        var w = (int)Math.Ceiling(dipW * scale);
        var h = (int)Math.Ceiling(dipH * scale);
        const uint noSize = 0x0001, noActivate = 0x0010, noZOrder = 0x0004;
        var flags = noActivate | noZOrder;
        if (popup.IsVisible)
        {
            // WPF sizes the visible window after content/DPI changes. Anchor its measured HWND without resizing it again.
            popup.UpdateLayout();
            if (GetWindowRect(hwnd, out var actual))
            {
                w = actual.Right - actual.Left;
                h = actual.Bottom - actual.Top;
                flags |= noSize;
            }
        }
        var (x, y) = ComputePopupPosition(cursorX, cursorY,
            new PixelRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
            new PixelRect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom), w, h, margin: 0);
        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, flags);
    }

    public static (int x, int y) CursorPosition()
    {
        GetCursorPos(out var p);
        return (p.X, p.Y);
    }

    public static bool SystemUsesDarkTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}

/// <summary>현재 사용자 범위(HKCU Run) 자동 시작. 관리자 권한 불필요.</summary>
public static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "AIUsageMonitor";
    static string Command => $"\"{AppPaths.ExePath}\" --background";

    public static bool IsEnabled()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is string v && string.Equals(v, Command, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static bool Set(bool enable)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enable) k.SetValue(Name, Command);
            else if (k.GetValue(Name) != null) k.DeleteValue(Name);
            Log.Info($"자동 시작 {(enable ? "켬" : "끔")}");
            return true;
        }
        catch (Exception ex) { Log.Error("자동 시작 설정 실패", ex); return false; }
    }
}
