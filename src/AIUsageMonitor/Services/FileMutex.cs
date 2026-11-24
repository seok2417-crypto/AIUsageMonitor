using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AIUsageMonitor.Core;

namespace AIUsageMonitor.Services;

/// <summary>파일의 읽기·병합·저장을 프로세스 사이에서도 직렬화한다. 같은 스레드에서 해제해야 한다.</summary>
internal sealed class FileMutex : IDisposable
{
    readonly Mutex _mutex;

    public FileMutex(string path)
    {
        _mutex = new Mutex(false, @"Local\AIUsageMonitor-" + PathKey(path));
        try
        {
            try { if (!_mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException("파일 잠금 대기 시간 초과"); }
            catch (AbandonedMutexException) { } // 이전 프로세스가 종료되어도 소유권은 획득된다.
        }
        catch { _mutex.Dispose(); throw; }
    }

    internal static string PathKey(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ClaudeStatuslineLink.NormalizePath(path))));

    public void Dispose() { _mutex.ReleaseMutex(); _mutex.Dispose(); }
}
