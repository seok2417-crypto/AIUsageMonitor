using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AIUsageMonitor.Services;

/// <summary>Codex 실행 파일 탐색. 설치 위치는 업데이트 때 바뀔 수 있으므로 시작할 때마다 다시 찾는다.</summary>
public static class CodexLocator
{
    public static string? Find()
    {
        var candidates = new List<FileInfo>();
        try
        {
            var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
            if (Directory.Exists(bin))
                candidates.AddRange(Directory.GetDirectories(bin).Select(d => new FileInfo(Path.Combine(d, "codex.exe"))).Where(f => f.Exists));
        }
        catch (Exception ex) { Log.Warn($"Codex bin 폴더 탐색 실패: {ex.GetType().Name}"); }
        var newest = candidates.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        if (newest != null) return newest.FullName;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exe = Path.Combine(dir.Trim(), "codex.exe");
                if (File.Exists(exe)) return exe;
            }
            catch { }
        }
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codex.cmd");
        return File.Exists(npm) ? npm : null;
    }
}

public sealed class JsonRpcException : Exception
{
    public int Code { get; }
    public JsonRpcException(int code, string message) : base(message) => Code = code;
}

/// <summary>
/// 모니터 전용 <c>codex app-server</c>(stdio JSON-RPC) 연결. 다른 Codex 프로세스는 건드리지 않고,
/// 자신이 띄운 프로세스만 Job 객체에 묶어 종료 시 정리한다.
/// </summary>
public sealed class CodexAppServer : IAsyncDisposable
{
    readonly Process _proc;
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    readonly SemaphoreSlim _writeLock = new(1, 1);
    long _nextId;
    public event Action<string, JsonElement>? Notification;
    public bool HasExited { get { try { return _proc.HasExited; } catch { return true; } } }
    public int ProcessId { get; }

    CodexAppServer(Process p)
    {
        _proc = p;
        ProcessId = p.Id;
        _ = Task.Run(ReadLoop);
        _ = Task.Run(DrainStderr);
    }

    public static async Task<CodexAppServer> StartAsync(string exe, JobObject job, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(exe); psi.ArgumentList.Add("app-server");
        }
        else
        {
            psi.FileName = exe;
            psi.ArgumentList.Add("app-server");
        }
        var p = Process.Start(psi) ?? throw new IOException("Codex app-server를 시작하지 못했습니다.");
        try { job.Add(p); }
        catch
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
            throw;
        }
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        var server = new CodexAppServer(p);
        try
        {
            var init = new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "aiusagemonitor", ["title"] = "AIUsageMonitor", ["version"] = "1.0.0" },
            };
            await server.RequestAsync("initialize", init, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            await server.NotifyAsync("initialized", null).ConfigureAwait(false);
            Log.Info($"Codex app-server 시작 (pid {p.Id})");
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task WriteAsync(JsonObject msg)
    {
        var line = msg.ToJsonString();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _proc.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
            await _proc.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public Task NotifyAsync(string method, JsonNode? @params)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params != null) msg["params"] = @params;
        return WriteAsync(msg);
    }

    public async Task<JsonElement> RequestAsync(string method, JsonNode? @params, TimeSpan timeout, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (@params != null) msg["params"] = @params;
            await WriteAsync(msg).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using (cts.Token.Register(() => tcs.TrySetCanceled()))
            {
                try { return await tcs.Task.ConfigureAwait(false); }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{method} 응답 시간 초과"); }
            }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    async Task ReadLoop()
    {
        try
        {
            while (true)
            {
                var line = await _proc.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement.Clone();
                    if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number &&
                        (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)))
                    {
                        if (_pending.TryGetValue(idEl.GetInt64(), out var tcs))
                        {
                            if (root.TryGetProperty("error", out var err))
                            {
                                var code = err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
                                var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                                tcs.TrySetException(new JsonRpcException(code, msg));
                            }
                            else tcs.TrySetResult(root.GetProperty("result"));
                        }
                    }
                    else if (root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
                    {
                        var p = root.TryGetProperty("params", out var pp) ? pp : default;
                        if (root.TryGetProperty("id", out _))
                        {
                            // 서버→클라이언트 요청(승인 등)은 이 모니터가 처리하지 않는다. 대기하지 않도록 거절 응답.
                            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(root.GetProperty("id").GetRawText()), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "not supported by monitor" } };
                            _ = WriteAsync(reply);
                        }
                        else Notification?.Invoke(method.GetString()!, p);
                    }
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) { Log.Warn($"Codex 출력 읽기 종료: {ex.GetType().Name}"); }
        foreach (var kv in _pending) kv.Value.TrySetException(new IOException("Codex app-server 연결이 끊겼습니다."));
    }

    async Task DrainStderr()
    {
        // stderr 내용은 인증 관련 세부 정보를 포함할 수 있으므로 기록하지 않고 버린다.
        var buf = new char[4096];
        try { while (await _proc.StandardError.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false) > 0) { } }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        try { _proc.StandardInput.Close(); } catch { }
        try
        {
            if (!_proc.HasExited)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    _proc.Kill(entireProcessTree: true);
                    using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await _proc.WaitForExitAsync(killWait.Token).ConfigureAwait(false); } catch { }
                }
            }
        }
        catch { }
        _proc.Dispose();
    }
}
