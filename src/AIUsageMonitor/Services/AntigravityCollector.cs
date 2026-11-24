using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;

namespace AIUsageMonitor.Services;

public sealed class AntigravityCollector : IUsageCollector
{
    static readonly Version MinimumVersion = new(1, 1, 11);
    const SourceKind Source = SourceKind.AntigravityCli;
    (string path, DateTime stamp, bool supported)? _capability;

    public ProviderId Provider => ProviderId.Antigravity;
    public bool SupportsPolling => true;
    public event EventHandler? DataMayHaveChanged { add { } remove { } }

    public async Task<CollectResult> CollectAsync(CancellationToken ct)
    {
        var exe = FindExecutable();
        if (exe == null)
            return CollectResult.Fail(CollectErrorKind.NotInstalled, "Antigravity CLI(agy)를 설치하고 터미널에서 로그인해 주세요.", Source);

        try
        {
            var stamp = File.GetLastWriteTimeUtc(exe);
            if (_capability is not { } known || known.path != exe || known.stamp != stamp)
            {
                var version = await RunAsync(exe, ct, "--version");
                if (version.code != 0) return CollectResult.Fail(CollectErrorKind.Other, "Antigravity CLI 버전을 확인할 수 없습니다.", Source);
                _capability = (exe, stamp, SupportsUsage(version.output));
            }
            if (!_capability.Value.supported)
                return CollectResult.Fail(CollectErrorKind.Unsupported, "Antigravity CLI 1.1.11 이상으로 업데이트해 주세요.", Source);

            // Older versions can pass an unsupported slash command to the model as a prompt.
            var result = await RunAsync(exe, ct, "--print", "/usage", "--output-format", "json");
            var diagnostics = result.error + "\n" + result.output;
            if (result.code == 0)
            {
                var parsed = AntigravityQuotaParser.Parse(result.output, DateTimeOffset.UtcNow);
                if (parsed.Error != CollectErrorKind.FormatChanged) return parsed;
            }
            if (Regex.IsMatch(diagnostics, @"authentication required|not (?:authenticated|logged in)|sign[ -]in (?:required|to continue)|login required|log in to continue|please (?:log|sign) in", RegexOptions.IgnoreCase))
                return CollectResult.Fail(CollectErrorKind.AuthRequired, "터미널에서 agy를 실행해 Antigravity에 로그인해 주세요.", Source);
            return result.code == 0
                ? CollectResult.Fail(CollectErrorKind.FormatChanged, "Antigravity CLI의 사용량 응답을 읽을 수 없습니다.", Source)
                : CollectResult.Fail(CollectErrorKind.Other, "Antigravity CLI에서 사용량을 확인하지 못했습니다.", Source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return CollectResult.Fail(CollectErrorKind.Other, "Antigravity CLI를 실행할 수 없습니다.", Source);
        }
    }

    internal static bool SupportsUsage(string output)
    {
        var match = Regex.Match(output, @"(?im)^\s*(?:Antigravity(?: CLI)?(?: version)?[ \t]+|agy(?: version)?[ \t]+)?v?(\d+\.\d+\.\d+)(-[\w.-]+)?(?:\+[\w.-]+)?\s*$");
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) &&
            (version > MinimumVersion || (version == MinimumVersion && !match.Groups[2].Success));
    }

    static string? FindExecutable()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(dir.Trim().Trim('"'), "agy.exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        if (File.Exists(local)) return local;
        var bundled = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "bin", "agy.exe");
        return File.Exists(bundled) ? bundled : null;
    }

    static async Task<(int code, string output, string error)> RunAsync(string exe, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = AppPaths.DataDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var proc = Process.Start(start) ?? throw new IOException("Antigravity CLI did not start.");
        proc.StandardInput.Close();
        var output = proc.StandardOutput.ReadToEndAsync(ct);
        var error = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            throw;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
