using System;
using System.Linq;
using System.Threading;
using AIUsageMonitor.Services;

namespace AIUsageMonitor;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Claude Code 상태줄 브리지 모드: UI 없이 빠르게 끝난다.
        if (args.Contains(ClaudeStatuslineBridgeArg)) return StatuslineBridge.Run();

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

    const string ClaudeStatuslineBridgeArg = Core.ClaudeStatuslineLink.BridgeArg;
}
