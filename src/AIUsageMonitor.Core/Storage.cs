using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIUsageMonitor.Core;

public enum AppTheme { System, Light, Dark }

public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool UsageAlerts { get; set; } = true;
    public bool ResetAlerts { get; set; } = true;
    public bool ShowCodex { get; set; } = true;
    public bool ShowClaude { get; set; } = true;
    public bool ShowAntigravity { get; set; }
    /// <summary>Opt-in: query Claude's usage endpoint directly with the Claude Code CLI login. Off by default.</summary>
    public bool ClaudeDirectQuery { get; set; }
    public bool CloseToTrayHintShown { get; set; }
    /// <summary>Mirror of the HKCU Run entry; the registry is the source of truth.</summary>
    public bool AutoStart { get; set; }

    public bool IsProviderShown(ProviderId provider) => provider switch
    {
        ProviderId.Codex => ShowCodex || (!ShowClaude && !ShowAntigravity),
        ProviderId.Claude => ShowClaude,
        ProviderId.Antigravity => ShowAntigravity,
        _ => false,
    };
}

public enum ClaudeCycleKind
{
    /// <summary>직접 조회가 상태줄보다 비정상적으로 높은 주기(이전 버전 파일의 기본값).</summary>
    Direct,
    /// <summary>상태줄이 직접 조회보다 비정상적으로 높은 주기.</summary>
    Statusline,
    /// <summary>불일치가 아니라 재시작 뒤 비교 기준으로 쓰는 마지막 직접 조회 값.</summary>
    Baseline,
}

/// <summary>재시작 뒤에도 유지하는 Claude 한도 주기별 판단 근거. 추가 속성은 이전 버전 파일에 없을 수 있다.</summary>
public sealed record ClaudeDivergedCycle(string AccountKey, string WindowId, DateTimeOffset ResetsAtUtc)
{
    public ClaudeCycleKind Kind { get; init; }
    /// <summary>Statusline: 거부한 리셋 전 높은 값.</summary>
    public double? RejectedHighPercent { get; init; }
    /// <summary>Statusline: 거부하지 않고 받아들인 가장 최근 상태줄 값(점진적 증가의 기준).</summary>
    public double? AcceptedPercent { get; init; }
    /// <summary>Baseline: 마지막 값과 관측 정보.</summary>
    public double? UsedPercent { get; init; }
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public SourceKind? Source { get; init; }
}

public sealed class SnapshotCache
{
    public List<ProviderSnapshot> Snapshots { get; set; } = new();
    public List<QuotaSeries> QuotaObservations { get; set; } = new();
    public List<ClaudeDivergedCycle> ClaudeDivergedCycles { get; set; } = new();
}

public sealed class AlertHistoryItem
{
    public DateTimeOffset AtUtc { get; set; }
    public ProviderId Provider { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
}

public sealed class AlertHistory
{
    public List<AlertHistoryItem> Items { get; set; } = new();
}

/// <summary>JSON files written atomically (temp + replace). Corrupt files are set aside and defaults are used.</summary>
public static class JsonStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 한글을 사람이 읽을 수 있게 저장
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static T Load<T>(string path, Func<T> fallback, Action<string>? log = null)
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            var text = File.ReadAllText(path, Encoding.UTF8);
            var value = JsonSerializer.Deserialize<T>(text, Options);
            if (value is null ||
                value is SnapshotCache cache && (cache.Snapshots == null || cache.Snapshots.Any(s => s == null || s.Windows == null)) ||
                value is NotificationState notifications && notifications.Windows == null ||
                value is AlertHistory history && history.Items == null)
                throw new JsonException("Required collections must not be null.");
            return value;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            log?.Invoke($"손상된 파일을 격리합니다: {Path.GetFileName(path)} ({ex.GetType().Name})");
            TrySetAside(path);
            return fallback();
        }
        catch (IOException ex)
        {
            log?.Invoke($"파일을 읽을 수 없습니다: {Path.GetFileName(path)} ({ex.GetType().Name})");
            return fallback();
        }
    }

    public static void Save<T>(string path, T value)
    {
        var json = JsonSerializer.Serialize(value, Options);
        WriteAtomic(path, json);
    }

    public static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(20 * (attempt + 1));
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
    }

    static void TrySetAside(string path)
    {
        try { File.Move(path, path + ".corrupt", overwrite: true); } catch { }
    }
}

public static class Privacy
{
    /// <summary>"user1234@example.com" → "us••••••@example.com".</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "";
        var at = email.IndexOf('@');
        if (at <= 0) return "•••";
        var local = email[..at];
        var keep = local.Length <= 2 ? 1 : 2;
        return local[..keep] + new string('•', Math.Max(3, Math.Min(6, local.Length - keep))) + email[at..];
    }
}
