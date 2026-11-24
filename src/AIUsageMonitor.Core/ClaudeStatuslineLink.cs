using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIUsageMonitor.Core;

/// <summary>
/// Edits only the <c>statusLine</c> property of Claude Code's <c>settings.json</c>. An existing status line is kept:
/// its definition is returned so the bridge can run it and print its output, and it is restored on unlink.
/// </summary>
public static class ClaudeStatuslineLink
{
    public const string BridgeArg = "--statusline";
    const string LinkIdProperty = "aiUsageMonitorLinkId";
    /// <summary>연동 시 기록한 명령. 사용자가 command만 바꾸면 이 값과 달라지므로 그 명령은 사용자 것으로 본다.</summary>
    const string LinkedCommandProperty = "aiUsageMonitorCommand";

    /// <summary>사람이 읽고 고칠 수 있도록 따옴표·한글을 이스케이프하지 않고 저장한다.</summary>
    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public sealed record LinkResult(string NewSettingsText, string? OriginalStatusLineJson, bool Changed);

    /// <summary>
    /// Claude Code는 Windows에서 Git Bash가 있으면 bash, 없으면 PowerShell로 상태줄 명령을 실행한다.
    /// 따옴표로 시작하는 명령은 PowerShell에서 문자열 식이 되므로 앞부분(<c>C:/</c> 또는 <c>//</c>)은 따옴표 없이 두고
    /// 나머지를 작은따옴표로 감싼다. 두 셸 모두 이를 하나의 명령 이름으로 이어 붙이고 <c>$</c>·백틱·명령 치환을 해석하지 않는다.
    /// 경로 안의 작은따옴표는 <c>'"'"'</c>로 넣는다(두 셸 모두 큰따옴표 안의 <c>'</c>를 그대로 둔다).
    /// </summary>
    public static string BuildCommand(string exePath)
    {
        var path = exePath.Replace('\\', '/');
        var head = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '/' ? 3
            : path.StartsWith("//", StringComparison.Ordinal) ? 2 : 0;
        return $"{path[..head]}'{path[head..].Replace("'", "'\"'\"'")}' {BridgeArg}";
    }

    /// <summary>현재 형식(두 셸에서 실행 가능)으로 만든 명령인지. 이전 형식(<c>'C:/...' --statusline</c>)은 재연동 대상이다.</summary>
    public static bool IsPortableCommand(string? command) => CommandPath(command) is string path && command == BuildCommand(path);

    public static string NormalizePath(string path) => Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar)).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();

    /// <summary>
    /// <c>&lt;경로&gt; --statusline</c> 형식의 경로를 꺼낸다. 경로는 따옴표 없는 부분, 작은따옴표 부분,
    /// 확장 문자가 없는 큰따옴표 부분을 이어 붙인 한 단어여야 한다(현재·이전 형식과 손으로 쓴 단순 형식 지원).
    /// </summary>
    static string? CommandPath(string? command)
    {
        if (command == null || !command.TrimEnd().EndsWith(" " + BridgeArg, StringComparison.Ordinal)) return null;
        var word = command.TrimEnd()[..^(BridgeArg.Length + 1)].Trim();
        var path = new StringBuilder();
        for (var i = 0; i < word.Length;)
        {
            var c = word[i];
            if (c is '\'' or '"')
            {
                var end = word.IndexOf(c, i + 1);
                if (end < 0) return null;
                var part = word[(i + 1)..end];
                if (c == '"' && (part.Contains('$') || part.Contains('`'))) return null;
                path.Append(part);
                i = end + 1;
            }
            else if (char.IsWhiteSpace(c) || c is '$' or '`') return null;
            else { path.Append(c); i++; }
        }
        return string.IsNullOrWhiteSpace(path.ToString()) ? null : path.ToString();
    }

    public static bool CommandsEqual(string? first, string? second)
    {
        var otherPath = CommandPath(second);
        return otherPath != null && IsOurCommand(first, otherPath);
    }

    public static bool IsOurCommand(string? command, string? exePath = null)
    {
        var path = CommandPath(command);
        if (path == null) return false;
        try
        {
            // Exact legacy filename support permits upgrading links made before link IDs were stored.
            return exePath != null ? NormalizePath(path) == NormalizePath(exePath)
                : string.Equals(Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar)), "AIUsageMonitor.exe", StringComparison.OrdinalIgnoreCase)
                  || (Environment.ProcessPath != null && NormalizePath(path) == NormalizePath(Environment.ProcessPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    public static string? LinkId(string? settingsText)
    {
        try
        {
            var id = ParseObject(settingsText)["statusLine"]?[LinkIdProperty]?.GetValue<string>();
            return Guid.TryParse(id, out _) ? id : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 현재 상태줄 명령이 이 앱의 연동인지. 식별자만으로는 판정하지 않는다: 연동 때 기록한 명령
    /// (settings의 기록, 없으면 앱이 보관한 <paramref name="linkedCommand"/>)과 같은 실행 파일을 가리켜야 하며,
    /// 사용자가 command를 다른 실행 파일로 바꿨다면 그 명령은 사용자 것이다.
    /// 기록이 없는 이전 연동은 현재 실행 파일 경로나 기존 파일 이름 규칙으로 인정한다.
    /// </summary>
    public static bool IsLinked(string? settingsText, string? exePath = null, string? linkedCommand = null)
    {
        var command = CurrentCommand(settingsText);
        if (CommandPath(command) == null) return false;
        if (exePath != null && IsOurCommand(command, exePath)) return true;
        if (LinkId(settingsText) != null && (RecordedCommand(settingsText) ?? linkedCommand) is string recorded)
            return CommandsEqual(recorded, command);
        return IsOurCommand(command);
    }

    static string? RecordedCommand(string? settingsText)
    {
        try { return ParseObject(settingsText)["statusLine"]?[LinkedCommandProperty]?.GetValue<string>(); }
        catch { return null; }
    }

    static JsonObject ParseObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return node as JsonObject ?? throw new InvalidDataException("settings.json의 최상위가 객체가 아닙니다.");
    }

    public static string? CurrentCommand(string? settingsText)
    {
        try { return ParseObject(settingsText)["statusLine"]?["command"]?.GetValue<string>(); }
        catch { return null; }
    }

    /// <exception cref="JsonException">settings.json is not valid JSON; caller must not overwrite it.</exception>
    /// <param name="linkedCommand">앱이 보관한 이전 연동 명령(settings에 기록이 없는 이전 버전 연동의 이동 인식용).</param>
    public static LinkResult Link(string? settingsText, string exePath, string? linkedCommand = null)
    {
        var root = ParseObject(settingsText);
        var ours = BuildCommand(exePath);
        var existing = root["statusLine"] as JsonObject;
        var existingCommand = existing?["command"]?.GetValue<string>();

        if (IsLinked(settingsText, exePath, linkedCommand))
        {
            if (IsOurCommand(existingCommand, exePath) && IsPortableCommand(existingCommand) && LinkId(settingsText) != null
                && RecordedCommand(settingsText) == existingCommand)
                return new LinkResult(settingsText ?? "{}", null, false);
            // exe 이동·이전 명령 형식: 경로와 형식만 갱신하고 나머지는 유지
            existing!["command"] = ours;
            existing[LinkedCommandProperty] = ours;
            if (LinkId(settingsText) == null) existing[LinkIdProperty] = Guid.NewGuid().ToString("N");
            return new LinkResult(root.ToJsonString(WriteOptions), null, true);
        }

        // 사용자가 남겨 둔 이전 연동 식별자는 원본에 넣지 않는다(복원 후 연동으로 오인하지 않게).
        var kept = existing?.DeepClone() as JsonObject;
        kept?.Remove(LinkIdProperty);
        kept?.Remove(LinkedCommandProperty);
        string? original = kept?.ToJsonString();
        var replacement = new JsonObject
        {
            ["type"] = "command", ["command"] = ours,
            [LinkIdProperty] = Guid.NewGuid().ToString("N"), [LinkedCommandProperty] = ours,
        };
        if (existing != null)
        {
            // Preserve layout options of the user's own status line.
            foreach (var key in new[] { "padding", "refreshInterval" })
                if (existing[key] is JsonNode v) replacement[key] = v.DeepClone();
        }
        root["statusLine"] = replacement;
        return new LinkResult(root.ToJsonString(WriteOptions), original, true);
    }

    /// <summary>Restores the original status line if ours is still installed. Leaves user changes untouched.</summary>
    public static LinkResult Unlink(string? settingsText, string? originalStatusLineJson, string? linkedCommand = null)
    {
        var root = ParseObject(settingsText);
        if (!IsLinked(settingsText, null, linkedCommand)) return new LinkResult(settingsText ?? "{}", null, false);
        if (!string.IsNullOrWhiteSpace(originalStatusLineJson))
            root["statusLine"] = JsonNode.Parse(originalStatusLineJson);
        else
            root.Remove("statusLine");
        return new LinkResult(root.ToJsonString(WriteOptions), null, true);
    }
}
