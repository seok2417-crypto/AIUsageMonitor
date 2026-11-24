using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AIUsageMonitor.Services;

/// <summary>
/// 화면에 창을 띄우지 않고 가상 콘솔(ConPTY)에서 대화형 콘솔 프로그램을 실행한다.
/// Claude Code처럼 터미널이 있어야 시작되는 프로그램을 숨김 실행할 때 쓴다. 자식 프로세스는 Job 객체에 묶인다.
/// </summary>
public sealed class HiddenConsoleProcess : IDisposable
{
    IntPtr _pc, _process, _thread, _attrList;
    SafeFileHandle? _inWrite, _outRead;
    FileStream? _input;
    readonly StringBuilder _output = new();
    readonly object _outLock = new();
    Thread? _reader;

    public int ProcessId { get; private set; }

    public static HiddenConsoleProcess Start(string commandLine, string workingDir, string environmentBlock, JobObject job)
    {
        var p = new HiddenConsoleProcess();
        try { p.StartCore(commandLine, workingDir, environmentBlock, job); return p; }
        catch { p.Dispose(); throw; }
    }

    void StartCore(string commandLine, string workingDir, string environmentBlock, JobObject job)
    {
        if (!CreatePipe(out var inRead, out _inWrite, IntPtr.Zero, 0) || !CreatePipe(out _outRead, out var outWrite, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var hr = CreatePseudoConsole(new COORD { X = 120, Y = 40 }, inRead, outWrite, 0, out _pc);
        inRead.Dispose(); outWrite.Dispose();
        if (hr != 0) throw new Win32Exception(hr);

        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        _attrList = Marshal.AllocHGlobal(size);
        if (!InitializeProcThreadAttributeList(_attrList, 1, 0, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!UpdateProcThreadAttribute(_attrList, 0, (IntPtr)0x00020016 /* PSEUDOCONSOLE */, _pc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var si = new STARTUPINFOEX();
        si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
        si.lpAttributeList = _attrList;
        // 이 앱의 표준 입출력이 파이프로 연결돼 있어도 자식이 그것을 물려받지 않고 가상 콘솔을 쓰도록 비워 둔다.
        si.StartupInfo.dwFlags = 0x00000100; // STARTF_USESTDHANDLES (핸들 0 → 콘솔 사용)
        var env = Marshal.StringToHGlobalUni(environmentBlock);
        try
        {
            const uint flags = 0x00080000 /* EXTENDED_STARTUPINFO_PRESENT */ | 0x00000400 /* UNICODE_ENVIRONMENT */ | 0x00000004 /* CREATE_SUSPENDED */;
            if (!CreateProcess(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, flags, env, workingDir, ref si, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            _process = pi.hProcess; _thread = pi.hThread; ProcessId = pi.dwProcessId;
        }
        finally { Marshal.FreeHGlobal(env); }
        using (var child = System.Diagnostics.Process.GetProcessById(ProcessId)) job.Add(child);
        if (ResumeThread(_thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());

        _input = new FileStream(_inWrite!, FileAccess.Write);
        // 출력을 계속 비워야 자식이 막히지 않는다. 화면 내용은 진행 상태 판단용으로 마지막 일부만 보관.
        _reader = new Thread(() =>
        {
            var buf = new byte[8192];
            try
            {
                using var fs = new FileStream(_outRead!, FileAccess.Read);
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    lock (_outLock)
                    {
                        _output.Append(Encoding.UTF8.GetString(buf, 0, n));
                        if (_output.Length > 64_000) _output.Remove(0, _output.Length - 32_000);
                    }
            }
            catch { }
        }) { IsBackground = true, Name = "conpty-reader" };
        _reader.Start();
    }

    public string ScreenTail
    {
        get { lock (_outLock) return _output.ToString(); }
    }

    public bool HasExited => _process == IntPtr.Zero || WaitForSingleObject(_process, 0) == 0;

    public bool WaitForExit(int ms) => _process == IntPtr.Zero || WaitForSingleObject(_process, (uint)ms) == 0;

    public void Send(string text)
    {
        try { var b = Encoding.UTF8.GetBytes(text); _input?.Write(b, 0, b.Length); _input?.Flush(); } catch { }
    }

    public void Kill()
    {
        if (_process != IntPtr.Zero && !HasExited) TerminateProcess(_process, 1);
    }

    public void Dispose()
    {
        Kill();
        if (_pc != IntPtr.Zero) { ClosePseudoConsole(_pc); _pc = IntPtr.Zero; }
        try { _input?.Dispose(); } catch { }
        if (_attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(_attrList); Marshal.FreeHGlobal(_attrList); _attrList = IntPtr.Zero; }
        if (_process != IntPtr.Zero) { CloseHandle(_process); _process = IntPtr.Zero; }
        if (_thread != IntPtr.Zero) { CloseHandle(_thread); _thread = IntPtr.Zero; }
    }

    /// <summary>현재 환경 변수에 덮어쓸 값을 더한 유니코드 환경 블록.</summary>
    public static string BuildEnvironment(params (string key, string value)[] overrides)
    {
        var dict = new System.Collections.Generic.SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            // 다른 Claude 세션(데스크톱 앱 등)에서 물려받은 인증·프록시·세션 표시는 넘기지 않는다.
            // 단, 사용자가 지정한 Claude 설정 폴더 위치는 그대로 넘긴다.
            var inherited = key.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || key.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase);
            if (inherited && !key.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase)) continue;
            dict[key] = (string?)e.Value ?? "";
        }
        foreach (var (k, v) in overrides) dict[k] = v;
        var sb = new StringBuilder();
        foreach (var kv in dict) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        sb.Append('\0');
        return sb.ToString();
    }

    [StructLayout(LayoutKind.Sequential)] struct COORD { public short X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle r, out SafeFileHandle w, IntPtr sa, int size);
    [DllImport("kernel32.dll")] static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint flags, out IntPtr phPC);
    [DllImport("kernel32.dll")] static extern void ClosePseudoConsole(IntPtr hPC);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attr, IntPtr value, IntPtr size, IntPtr prev, IntPtr ret);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string? app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr h);
}
