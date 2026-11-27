using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AIUsageMonitor.Core;
using AIUsageMonitor.Core.Parsing;

namespace AIUsageMonitor.Services;

/// <summary>
/// Claude Code가 상태줄 명령으로 실행하는 모드(<c>AIUsageMonitor.exe --statusline</c>).
/// stdin의 <c>rate_limits</c>만 기록하고, 사용자의 기존 상태줄 명령이 있으면 그대로 실행해 출력을 전달한다.
/// 어떤 오류가 나도 Claude Code의 동작을 방해하지 않도록 조용히 끝난다.
/// </summary>
public static class StatuslineBridge
{
    public static int Run()
    {
        string input = "";
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var reader = new StreamReader(stdin, new UTF8Encoding(false));
            input = reader.ReadToEnd();
        }
        catch { }

        try { Record(input); }
        catch (Exception ex) { Log.Warn($"상태줄 기록 실패: {ex.GetType().Name}"); }

        string output;
        try { output = RunOriginal(input) ?? DefaultLine(input); }
        catch { output = DefaultLine(input); }
        output = AppendContext(output, input);

        try
        {
            using var stdout = Console.OpenStandardOutput();
            var bytes = new UTF8Encoding(false).GetBytes(output);
            stdout.Write(bytes, 0, bytes.Length);
            stdout.Flush();
        }
        catch { }
        return 0;
    }

    static void Record(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return;
        string? accountKey = null;
        try
        {
            if (File.Exists(AppPaths.ClaudeGlobalConfig))
                accountKey = ClaudeParsers.ParseAccountKeyOnly(File.ReadAllText(AppPaths.ClaudeGlobalConfig));
        }
        catch { }

        Record(input, AppPaths.ClaudeBridge, accountKey, DateTimeOffset.UtcNow);
    }

    internal static void Record(string input, string path, string? accountKey, DateTimeOffset observedAt)
    {
        using var gate = new FileMutex(path);
        ClaudeBridgeRecord? existing = null;
        try
        {
            if (File.Exists(path))
                existing = JsonSerializer.Deserialize(File.ReadAllText(path), BridgeJsonContext.Default.ClaudeBridgeRecord);
        }
        catch { }

        var merged = ClaudeParsers.MergeStatusline(existing, input, accountKey, observedAt);
        if (merged == null) return;
        JsonStore.WriteAtomic(path, JsonSerializer.Serialize(merged, BridgeJsonContext.Default.ClaudeBridgeRecord));
    }

    static string? RunOriginal(string input)
    {
        if (Environment.GetEnvironmentVariable("AIUSAGEMONITOR_STATUSLINE_CHAIN") == "1") return null;
        var saved = ClaudeLinkService.ReadActive(AppPaths.ClaudeSettings, AppPaths.ClaudeOriginalStatusLine);
        if (saved?.OriginalStatusLineJson == null) return null;
        var node = JsonNode.Parse(saved.OriginalStatusLineJson);
        var cmd = node?["command"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(cmd) || ClaudeStatuslineLink.IsOurCommand(cmd, AppPaths.ExePath) || ClaudeStatuslineLink.IsOurCommand(cmd)) return null;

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
        psi.Environment["AIUSAGEMONITOR_STATUSLINE_CHAIN"] = "1";
        // Claude Code와 같은 규칙: Git Bash가 있으면 bash, 없으면 PowerShell로 실행한다.
        var bash = FindGitBash();
        if (bash != null) { psi.FileName = bash; psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(cmd); }
        else { psi.FileName = "powershell.exe"; psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-Command"); psi.ArgumentList.Add(cmd); }

        return ExecuteOriginalAsync(psi, input, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    }

    internal static async Task<string?> ExecuteOriginalAsync(ProcessStartInfo psi, string input, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var p = Process.Start(psi);
        if (p == null) return null;
        Task? all = null;
        try
        {
            var outTask = p.StandardOutput.ReadToEndAsync(deadline.Token);
            var errTask = p.StandardError.ReadToEndAsync(deadline.Token);
            var writeTask = Task.Run(async () =>
            {
                try
                {
                    await p.StandardInput.WriteAsync(input.AsMemory(), deadline.Token).ConfigureAwait(false);
                    p.StandardInput.Close();
                }
                catch (IOException) { } // 일부 명령은 stdin을 읽지 않고 바로 종료한다.
            });
            all = Task.WhenAll(writeTask, outTask, errTask, p.WaitForExitAsync(deadline.Token));
            await all.WaitAsync(deadline.Token).ConfigureAwait(false);
            return await outTask.ConfigureAwait(false);
        }
        catch
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            // 취소된 I/O도 관찰하여 백그라운드 예외를 남기지 않는다.
            if (all != null) _ = all.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }
    }

    static string? FindGitBash()
    {
        foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetEnvironmentVariable("LOCALAPPDATA") + "\\Programs" })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var p = Path.Combine(root, "Git", "bin", "bash.exe");
            if (File.Exists(p)) return p;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "git.exe")))
                {
                    var bash = Path.GetFullPath(Path.Combine(dir, "..", "bin", "bash.exe"));
                    if (File.Exists(bash)) return bash;
                }
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// 출력의 첫 줄 끝에 " | ctx N%"를 붙인다. 값은 stdin의 <c>context_window.used_percentage</c>(반올림 정수)이며,
    /// null이거나 없으면 "ctx --". 여러 줄 출력이면 첫 줄에만 붙이고 나머지 줄과 줄바꿈은 그대로 둔다.
    /// </summary>
    internal static string AppendContext(string? output, string input)
    {
        var ctx = ContextText(input);
        output ??= "";
        var nl = output.IndexOf('\n');
        var first = nl < 0 ? output : output[..nl];
        var rest = nl < 0 ? "" : output[nl..];
        var cr = first.EndsWith('\r') ? "\r" : "";
        if (cr.Length > 0) first = first[..^1];
        var line = first.Length == 0 ? ctx : first + " | " + ctx;
        return line + cr + rest;
    }

    internal static string ContextText(string input)
    {
        try
        {
            using var doc = JsonDocument.Parse(input);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("context_window", out var cw) && cw.ValueKind == JsonValueKind.Object
                && cw.TryGetProperty("used_percentage", out var u) && u.ValueKind == JsonValueKind.Number)
                return $"ctx {Math.Round(u.GetDouble(), MidpointRounding.AwayFromZero).ToString("0", System.Globalization.CultureInfo.InvariantCulture)}%";
        }
        catch { }
        return "ctx --";
    }

    /// <summary>기존 상태줄이 없을 때의 짧은 기본 표시.</summary>
    static string DefaultLine(string input)
    {
        try
        {
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            var model = root.TryGetProperty("model", out var m) && m.TryGetProperty("display_name", out var dn) ? dn.GetString() : null;
            var parts = new System.Collections.Generic.List<string>();
            if (model != null) parts.Add(model);
            if (root.TryGetProperty("rate_limits", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                foreach (var (id, label) in new[] { ("five_hour", "5시간"), ("seven_day", "주간") })
                    if (rl.TryGetProperty(id, out var w) && w.TryGetProperty("used_percentage", out var u) && u.ValueKind == JsonValueKind.Number)
                        parts.Add($"{label} {TimeText.Percent(u.GetDouble())}%");
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : "";
        }
        catch { return ""; }
    }
}

/// <summary>앱 안의 "연동하기"/"연동 해제" 동작. Claude 설정 파일은 백업 후 statusLine 항목만 바꾼다.</summary>
public static class ClaudeLinkService
{
    internal sealed class SavedLink
    {
        public string SettingsPath { get; set; } = "";
        public string LinkId { get; set; } = "";
        public string Command { get; set; } = "";
        public string? OriginalStatusLineJson { get; set; }
    }

    internal static SavedLink? ReadActive(string path, string savedPath, string? settingsText = null)
    {
        if (!File.Exists(savedPath)) return null;
        var saved = JsonSerializer.Deserialize<SavedLink>(File.ReadAllText(savedPath), JsonStore.Options);
        settingsText ??= File.Exists(path) ? File.ReadAllText(path) : null;
        return saved != null && saved.SettingsPath == ClaudeStatuslineLink.NormalizePath(path)
            && Guid.TryParse(saved.LinkId, out _)
            && saved.LinkId == ClaudeStatuslineLink.LinkId(settingsText)
            && ClaudeStatuslineLink.CommandsEqual(saved.Command, ClaudeStatuslineLink.CurrentCommand(settingsText)) ? saved : null;
    }

    public static (bool ok, string message) Link() => Link(AppPaths.ClaudeSettings, AppPaths.ExePath, AppPaths.ClaudeOriginalStatusLine, AppPaths.BackupDir);

    internal static (bool ok, string message) Link(string path, string exePath, string savedPath, string backupDir)
    {
        try
        {
            using var gate = new FileMutex(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 읽기부터 쓰기까지 외부 쓰기·파일 교체를 막아 다른 설정의 변경을 잃지 않는다.
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            using var reader = new StreamReader(file, Encoding.UTF8, true, 1024, leaveOpen: true);
            var text = reader.ReadToEnd();
            var saved = ReadActive(path, savedPath, text);
            if (!string.IsNullOrWhiteSpace(text)) Backup(path, backupDir, text);
            var result = ClaudeStatuslineLink.Link(text, exePath, saved?.Command);
            var original = result.OriginalStatusLineJson ?? saved?.OriginalStatusLineJson;
            var next = new SavedLink
            {
                SettingsPath = ClaudeStatuslineLink.NormalizePath(path),
                LinkId = ClaudeStatuslineLink.LinkId(result.NewSettingsText)!,
                Command = ClaudeStatuslineLink.CurrentCommand(result.NewSettingsText)!,
                OriginalStatusLineJson = original,
            };
            // 원본이 없는 새 연동도 기록하여 이전 연동 수명의 보관 값을 재사용하지 않는다.
            JsonStore.Save(savedPath, next);
            if (result.Changed) WriteLocked(file, result.NewSettingsText);
            Log.Info($"Claude 상태줄 연동 (기존 상태줄 보존: {original != null})");
            return (true, original != null
                ? "연동했습니다. 기존 상태줄 표시는 그대로 유지됩니다."
                : "연동했습니다. 다음 Claude Code 응답부터 한도가 기록됩니다.");
        }
        catch (JsonException)
        {
            return (false, "Claude 설정 파일(settings.json) 형식이 올바르지 않아 변경하지 않았습니다.");
        }
        catch (Exception ex)
        {
            Log.Error("Claude 연동 실패", ex);
            return (false, "Claude 설정을 변경하지 못했습니다. 파일이 다른 프로그램에서 잠겨 있는지 확인해 주세요.");
        }
    }

    public static (bool ok, string message) Unlink() => Unlink(AppPaths.ClaudeSettings, AppPaths.ClaudeOriginalStatusLine, AppPaths.BackupDir);

    internal static (bool ok, string message) Unlink(string path, string savedPath, string backupDir)
    {
        try
        {
            using var gate = new FileMutex(path);
            if (!File.Exists(path))
            {
                if (File.Exists(savedPath)) File.Delete(savedPath);
                return (true, "연동되어 있지 않습니다.");
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var reader = new StreamReader(file, Encoding.UTF8, true, 1024, leaveOpen: true);
            var text = reader.ReadToEnd();
            Backup(path, backupDir, text);
            var active = ReadActive(path, savedPath, text);
            var original = active?.OriginalStatusLineJson;
            var result = ClaudeStatuslineLink.Unlink(text, original, active?.Command);
            if (result.Changed) WriteLocked(file, result.NewSettingsText);
            if (File.Exists(savedPath)) File.Delete(savedPath);
            Log.Info($"Claude 상태줄 연동 해제 (변경: {result.Changed})");
            if (!result.Changed && ClaudeStatuslineLink.CurrentCommand(text) != null)
                return (true, "상태줄 명령이 직접 변경되어 있어 그대로 두었습니다.");
            return (true, original != null && result.Changed ? "연동을 해제하고 기존 상태줄을 복원했습니다." : "연동을 해제했습니다.");
        }
        catch (Exception ex)
        {
            Log.Error("Claude 연동 해제 실패", ex);
            return (false, "Claude 설정을 복원하지 못했습니다. 백업 폴더의 파일로 직접 복원할 수 있습니다.");
        }
    }

    internal static void WriteLocked(FileStream file, string text)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        file.Position = 0;
        file.Write(bytes);
        file.SetLength(bytes.Length);
        file.Flush(flushToDisk: true);
    }

    internal static void Backup(string path, string backupDir) => Backup(path, backupDir, File.ReadAllText(path));

    static void Backup(string path, string backupDir, string text)
    {
        var settings = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var backup = new JsonObject { ["statusLine"] = settings?["statusLine"]?.DeepClone() };
        Directory.CreateDirectory(backupDir);
        JsonStore.WriteAtomic(Path.Combine(backupDir, $"claude-settings.{DateTime.Now:yyyyMMdd-HHmmss}.json"), backup.ToJsonString(JsonStore.Options));
        // 백업은 최근 10개만 유지한다.
        foreach (var old in new DirectoryInfo(backupDir).GetFiles("claude-settings.*.json").OrderByDescending(f => f.Name).Skip(10))
            try { old.Delete(); } catch { }
    }
}
