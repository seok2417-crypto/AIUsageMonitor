using System;
using System.Diagnostics;
using System.Threading.Tasks;
using AIUsageMonitor.Views;

namespace AIUsageMonitor.Services;

/// <summary>
/// 검증용(<c>--dev-stress &lt;횟수&gt;</c>): 팝업 열기/닫기, 창 닫기/복원, 빠른 반복 갱신을 되풀이하며
/// 관리 힙·작업 집합·핸들 수 변화를 로그에 남기고 종료한다.
/// </summary>
public sealed class StressRunner
{
    readonly App _app;
    readonly MainWindow _main;
    readonly int _rounds;

    public StressRunner(App app, MainWindow main, int rounds) { _app = app; _main = main; _rounds = rounds; }

    static string Measure()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using var p = Process.GetCurrentProcess();
        return $"관리 힙 {GC.GetTotalMemory(true) / 1024.0 / 1024.0:0.0}MB, 작업 집합 {p.WorkingSet64 / 1024.0 / 1024.0:0.0}MB, 핸들 {p.HandleCount}, 스레드 {p.Threads.Count}";
    }

    public async Task RunAsync()
    {
        await Task.Delay(8000); // 첫 조회 완료 대기
        Log.Info($"스트레스 시작: {Measure()}");
        var started = 0;
        for (int i = 0; i < _rounds; i++)
        {
            _app.ShowPopupAtTrayCorner();
            await Task.Delay(40);
            _app.Popup?.HidePopup();
            if (i % 5 == 0) { _main.Close(); await Task.Delay(20); _app.ShowDashboard(null); }
            if (_app.Monitor.RefreshAll(manual: true)) started++;
            _app.RenderAll();
            await Task.Delay(20);
            if (i == _rounds / 2) Log.Info($"스트레스 중간: {Measure()}");
        }
        await Task.Delay(3000);
        Log.Info($"스트레스 종료: {Measure()} · 반복 {_rounds}회 중 실제 시작된 갱신 {started}회(최소 간격으로 합쳐짐)");
        _app.ExitApp();
    }
}
