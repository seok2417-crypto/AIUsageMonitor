using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using AIUsageMonitor.Services;

namespace AIUsageMonitor;

public static class Program
{
    static readonly TimeSpan RestartWaitLimit = TimeSpan.FromSeconds(60);

    [STAThread]
    public static int Main(string[] args)
    {
        // Claude Code 상태줄 브리지 모드: UI 없이 빠르게 끝난다.
        if (args.Contains(ClaudeStatuslineBridgeArg)) return StatuslineBridge.Run();

        // 자체 업데이트 재시작 시 이전 프로세스가 단일 인스턴스 뮤텍스를 놓을 때까지 기다린다.
        var restartWait = Stopwatch.StartNew();
        var isRestart = false;
        var waitIdx = Array.IndexOf(args, "--wait-pid");
        if (waitIdx >= 0 && waitIdx + 1 < args.Length && int.TryParse(args[waitIdx + 1], out var oldPid) && oldPid > 0 && oldPid != Environment.ProcessId)
        {
            isRestart = true;
            try
            {
                using var prev = Process.GetProcessById(oldPid);
                prev.WaitForExit(15_000);
            }
            catch { }
        }

        // 검증용: 숨김 Claude Code 세션을 한 번 실행하고 결과를 기록한 뒤 종료
        var testIdx = Array.IndexOf(args, "--dev-claude-refresh-test");
        if (testIdx >= 0 && testIdx + 1 < args.Length)
        {
            using var job = new JobObject();
            var r = new ClaudeTokenKeeper(job).RunSessionAsync(args[testIdx + 1], force: true, CancellationToken.None).GetAwaiter().GetResult();
            Log.Info($"갱신 시험 결과: refreshed={r.Refreshed}, before={r.ExpiresBefore:u}, after={r.ExpiresAfter:u}, {r.Note}, {r.ElapsedMs} ms");
            return r.Refreshed ? 0 : 2;
        }

        var dev = args.Contains("--dev-sim");
        var name = dev ? "AIUsageMonitor.Dev" : "AIUsageMonitor";
        using var mutex = new Mutex(true, $@"Local\{name}.SingleInstance", out var first);
        if (!first && isRestart)
        {
            // 이전 버전의 종료 정리가 길어져도 앱이 통째로 사라지지 않도록 넉넉히 기다린다.
            first = WaitForSingleInstance(mutex, RestartWaitLimit - restartWait.Elapsed);
            if (!first) Log.Warn("업데이트 재시작: 이전 프로세스가 제한 시간 안에 끝나지 않았습니다.");
        }
        if (!first)
        {
            // 두 번째 실행: 기존 창을 활성화하고 종료
            try { using var ev = EventWaitHandle.OpenExisting($@"Local\{name}.Activate"); ev.Set(); } catch { }
            return 0;
        }
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Activate");

        var app = new App { Args = args };
        app.InitializeComponent();
        var listener = new Thread(() =>
        {
            while (activate.WaitOne())
            {
                if (app.IsExiting) break;
                app.Dispatcher.BeginInvoke(() => app.ShowDashboard(null));
            }
        }) { IsBackground = true, Name = "activation-listener" };
        listener.Start();
        return app.Run();
    }

    /// <summary>이미 존재하는 단일 인스턴스 뮤텍스의 소유자가 끝나기를 기다려 소유권을 얻는다.</summary>
    internal static bool WaitForSingleInstance(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero); }
        catch (AbandonedMutexException) { return true; } // 이전 프로세스가 놓지 않고 끝나도 소유권은 넘어온다
    }

    const string ClaudeStatuslineBridgeArg = Core.ClaudeStatuslineLink.BridgeArg;
}
