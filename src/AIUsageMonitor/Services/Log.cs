using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AIUsageMonitor.Services;

/// <summary>크기가 제한된 진단 로그(최대 1MB × 2개). 토큰·이메일 형태 문자열은 기록 전에 가린다.</summary>
public static class Log
{
    const long MaxBytes = 1024 * 1024;
    static readonly object Gate = new();
    static readonly Regex Email = new(@"[\w.+-]+@[\w-]+\.[\w.-]+", RegexOptions.Compiled);
    static readonly Regex Secret = new(@"(sk-[A-Za-z0-9_-]{8,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_.-]+|Bearer\s+\S+)", RegexOptions.Compiled);

    static string FilePath => Path.Combine(AppPaths.LogDir, "app.log");

    public static string Sanitize(string s) => Secret.Replace(Email.Replace(s, "<email>"), "<secret>");

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message} [{ex.GetType().Name}: {ex.Message}]");

    static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {Sanitize(message)}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // 로그 실패가 앱 동작을 막지 않는다.
        }
    }
}
