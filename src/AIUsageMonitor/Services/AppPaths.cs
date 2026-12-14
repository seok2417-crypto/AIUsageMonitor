using System;
using System.IO;

namespace AIUsageMonitor.Services;

/// <summary>현재 사용자 범위의 표준 앱 데이터 위치. 실행 파일 옆 쓰기 권한에 의존하지 않는다.</summary>
public static class AppPaths
{
    public static string DataDir { get; } = InitDataDir();

    static string InitDataDir()
    {
        var overrideDir = Environment.GetEnvironmentVariable("AIUSAGEMONITOR_DATA_DIR");
        var dir = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIUsageMonitor");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string Settings => Path.Combine(DataDir, "settings.json");
    public static string Cache => Path.Combine(DataDir, "snapshots.json");
    public static string NotificationState => Path.Combine(DataDir, "notification-state.json");
    public static string AlertHistory => Path.Combine(DataDir, "alert-history.json");
    internal static string ClaudeProfileFile(string name, string settingsPath) => Path.Combine(DataDir, $"{name}.{FileMutex.PathKey(settingsPath)}.json");
    public static string ClaudeBridge => ClaudeProfileFile("claude-statusline", ClaudeSettings);
    public static string ClaudeOriginalStatusLine => ClaudeProfileFile("claude-statusline-original", ClaudeSettings);

    /// <summary>
    /// 1.0.0 초기 빌드는 설정 경로 구분 없이 <c>claude-statusline.json</c>에 기록했다. 기본 Claude 설정 폴더를 쓰는 경우
    /// 새 이름의 기록이 아직 없으면 예전 기록을 읽는다(계정 키로 다른 계정 값은 걸러진다).
    /// </summary>
    public static string? ClaudeBridgeForRead
    {
        get
        {
            if (File.Exists(ClaudeBridge)) return ClaudeBridge;
            var legacy = Path.Combine(DataDir, "claude-statusline.json");
            return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")) && File.Exists(legacy) ? legacy : null;
        }
    }
    public static string BackupDir => Path.Combine(DataDir, "backups");
    public static string LogDir => Path.Combine(DataDir, "logs");

    /// <summary>Claude Code 설정 폴더. Claude Code와 같은 규칙(CLAUDE_CONFIG_DIR 우선)을 따른다.</summary>
    public static string ClaudeConfigDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }
    }

    public static string ClaudeSettings => Path.Combine(ClaudeConfigDir, "settings.json");

    /// <summary>계정 프로필(<c>oauthAccount</c>)이 있는 파일. CLAUDE_CONFIG_DIR 지정 시 그 안의 .claude.json.</summary>
    public static string ClaudeGlobalConfig
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            return !string.IsNullOrWhiteSpace(env)
                ? Path.Combine(env, ".claude.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
        }
    }

    public static string ClaudeCredentials => Path.Combine(ClaudeConfigDir, ".credentials.json");

    /// <summary>
    /// Antigravity 데이터 폴더. CLI(agy)는 %USERPROFILE%\.gemini\antigravity-cli, IDE는 %USERPROFILE%\.gemini\antigravity를 쓴다.
    /// 둘 다 대화별로 brain\&lt;대화 ID&gt;, conversations\&lt;대화 ID&gt;.* 를 둔다.
    /// </summary>
    public static string[] AntigravityHomes
    {
        get
        {
            var gemini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
            return [Path.Combine(gemini, "antigravity-cli"), Path.Combine(gemini, "antigravity")];
        }
    }

    /// <summary>토큰 통계가 읽는 Antigravity 대화 기록 폴더(brain). 대화 본문은 저장하지 않고 토큰 수만 집계한다.</summary>
    public static string[] AntigravityBrainDirs => Array.ConvertAll(AntigravityHomes, home => Path.Combine(home, "brain"));
    public static string OrcaAgySessions => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "orca", "agy-sessions");

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AIUsageMonitor.exe");
}
