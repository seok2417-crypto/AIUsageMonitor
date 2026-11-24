namespace AIUsageMonitor.Core;

/// <summary>트레이 팝업 위치 계산(물리 픽셀). Win32 호출 없이 테스트할 수 있도록 분리.</summary>
public static class PopupGeometry
{
    public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    public enum Edge { Bottom, Top, Left, Right }

    /// <summary>
    /// 순수 계산: 커서 위치, 모니터·작업 영역(물리 픽셀), 팝업 크기(물리 픽셀)로 팝업 좌상단을 정한다.
    /// 작업표시줄 위치(상하좌우)와 자동 숨김(작업 영역 = 모니터)을 처리하고 항상 작업 영역 안에 둔다.
    /// </summary>
    public static (int x, int y) ComputePopupPosition(int cursorX, int cursorY, PixelRect monitor, PixelRect work, int w, int h, int margin)
    {
        Edge edge;
        if (work.Bottom < monitor.Bottom) edge = Edge.Bottom;
        else if (work.Top > monitor.Top) edge = Edge.Top;
        else if (work.Left > monitor.Left) edge = Edge.Left;
        else if (work.Right < monitor.Right) edge = Edge.Right;
        else
        {
            // 자동 숨김: 커서가 가장 가까운 가장자리를 작업표시줄로 본다.
            var dB = monitor.Bottom - cursorY; var dT = cursorY - monitor.Top; var dL = cursorX - monitor.Left; var dR = monitor.Right - cursorX;
            var min = Math.Min(Math.Min(dB, dT), Math.Min(dL, dR));
            edge = min == dB ? Edge.Bottom : min == dT ? Edge.Top : min == dL ? Edge.Left : Edge.Right;
            // 자동 숨김 작업표시줄이 펼쳐진 상태를 피하도록 여유를 더 둔다.
            var autoHideGap = 56;
            work = edge switch
            {
                Edge.Bottom => work with { Bottom = work.Bottom - autoHideGap },
                Edge.Top => work with { Top = work.Top + autoHideGap },
                Edge.Left => work with { Left = work.Left + autoHideGap },
                _ => work with { Right = work.Right - autoHideGap },
            };
        }

        int x, y;
        switch (edge)
        {
            case Edge.Top: x = cursorX - w / 2; y = work.Top + margin; break;
            case Edge.Left: x = work.Left + margin; y = cursorY - h / 2; break;
            case Edge.Right: x = work.Right - w - margin; y = cursorY - h / 2; break;
            default: x = cursorX - w / 2; y = work.Bottom - h - margin; break;
        }
        x = Math.Clamp(x, work.Left + margin, Math.Max(work.Left + margin, work.Right - w - margin));
        y = Math.Clamp(y, work.Top + margin, Math.Max(work.Top + margin, work.Bottom - h - margin));
        return (x, y);
    }

}
