using System.Diagnostics;
using System.IO;
using System.Text;
using AIUsageMonitor.Core;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Tests;

public class HelperProcessTests
{
    [Theory]
    [InlineData("auth", CollectErrorKind.AuthRequired)]
    [InlineData("unsupported", CollectErrorKind.Unsupported)]
    [InlineData("rpc", CollectErrorKind.AuthRequired)]
    [InlineData("ok", CollectErrorKind.None)]
    public async Task Background_collector_closes_helper_after_every_outcome(string mode, CollectErrorKind expected)
    {
        var dir = Directory.CreateTempSubdirectory();
        var script = Path.Combine(dir.FullName, "server.ps1");
        var command = Path.Combine(dir.FullName, "server.cmd");
        var pidPath = Path.Combine(dir.FullName, "pid.txt");
        File.WriteAllText(script, $$"""
            [IO.File]::WriteAllText('{{pidPath}}', [string]$PID)
            while ($null -ne ($line = [Console]::ReadLine())) {
                $request = $line | ConvertFrom-Json
                if ($null -eq $request.id) { continue }
                $reply = @{ id = $request.id; jsonrpc = '2.0' }
                if ($request.method -eq 'initialize') { $reply.result = @{} }
                elseif ($request.method -eq 'account/read') {
                    if ('{{mode}}' -eq 'auth') { $reply.result = @{ account = $null; requiresOpenaiAuth = $true } }
                    elseif ('{{mode}}' -eq 'unsupported') { $reply.result = @{ account = @{ type = 'apiKey' } } }
                    elseif ('{{mode}}' -eq 'rpc') { $reply.error = @{ code = 401; message = 'login required' } }
                    else { $reply.result = @{ account = @{ type = 'chatgpt'; email = 'test@example.invalid' } } }
                }
                else { $reply.result = @{ rateLimits = @{ primary = @{ usedPercent = 25; windowDurationMins = 300 } } } }
                [Console]::WriteLine(($reply | ConvertTo-Json -Compress -Depth 10))
            }
            """, new UTF8Encoding(false));
        File.WriteAllText(command, $"@echo off\r\npowershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"\r\n");
        try
        {
            using var job = new JobObject();
            await using var collector = new CodexCollector(job, command) { KeepAlive = false };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await collector.CollectAsync(timeout.Token);
            Assert.Equal(expected, result.Error);
            Assert.Null(collector.HelperProcessId);
            var pid = int.Parse(File.ReadAllText(pidPath));
            try
            {
                using var helper = Process.GetProcessById(pid);
                Assert.True(helper.WaitForExit(3000));
            }
            catch (ArgumentException) { } // 이미 종료되어 프로세스 테이블에서도 제거됨.
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Job_assignment_failure_is_reported_instead_of_ignored()
    {
        using var job = new JobObject();
        job.Dispose();
        using var process = Process.GetCurrentProcess();
        Assert.Throws<ObjectDisposedException>(() => job.Add(process));
    }

    [Fact]
    public async Task App_server_start_is_cancelled_when_job_assignment_fails()
    {
        using var job = new JobObject();
        job.Dispose();
        // cmd.exe /c interprets the appended app-server as an invalid command and exits, without any real Codex work.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => CodexAppServer.StartAsync(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), job, CancellationToken.None));
    }
}
