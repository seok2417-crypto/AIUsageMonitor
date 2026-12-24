using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIUsageMonitor.Core;

public enum CliToolId { AIUsageMonitor, Codex, ClaudeCode, Antigravity }

public enum CliUpdateStatus
{
    Unknown,
    Checking,
    Available,
    UpToDate,
    HigherInstalled,
    Updating,
    Updated,
    Missing,
    ManualOnly,
    Failed,
    /// <summary>확인은 끝났지만 공개된 릴리스가 없다(아직 확인하지 않은 Unknown과 구분).</summary>
    NoRelease,
}

/// <summary>CLI 버전 표현 및 비교(SemVer 기준: 정식판이 동일 번호 프리릴리즈보다 높다).</summary>
public sealed record CliSemVer(int Major, int Minor, int Patch, string? Prerelease = null) : IComparable<CliSemVer>
{
    public int CompareTo(CliSemVer? other)
    {
        if (other is null) return 1;
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        if (string.IsNullOrEmpty(Prerelease) && string.IsNullOrEmpty(other.Prerelease)) return 0;
        if (string.IsNullOrEmpty(Prerelease)) return 1;
        if (string.IsNullOrEmpty(other.Prerelease)) return -1;
        return ComparePrerelease(Prerelease, other.Prerelease);
    }

    static int ComparePrerelease(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        var len = Math.Min(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            var na = int.TryParse(pa[i], out var ia);
            var nb = int.TryParse(pb[i], out var ib);
            int cmp = (na, nb) switch
            {
                (true, true) => ia.CompareTo(ib),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(pa[i], pb[i]),
            };
            if (cmp != 0) return cmp;
        }
        return pa.Length.CompareTo(pb.Length);
    }

    public override string ToString() => string.IsNullOrEmpty(Prerelease)
        ? $"{Major}.{Minor}.{Patch}"
        : $"{Major}.{Minor}.{Patch}-{Prerelease}";

    public static bool operator <(CliSemVer a, CliSemVer b) => a.CompareTo(b) < 0;
    public static bool operator >(CliSemVer a, CliSemVer b) => a.CompareTo(b) > 0;
    public static bool operator <=(CliSemVer a, CliSemVer b) => a.CompareTo(b) <= 0;
    public static bool operator >=(CliSemVer a, CliSemVer b) => a.CompareTo(b) >= 0;
}

public sealed record CliUpdateSummary(int Done, int UpToDate, int Higher, int Available, int Manual, int Missing, int Failed, int NoRelease = 0);

public sealed record AppReleaseInfo(
    CliSemVer Version,
    string HtmlUrl,
    string? ZipDownloadUrl,
    string? Sha256AssetUrl,
    string? InlineSha256);

/// <summary>CLI 및 앱 자체 버전 파싱·비교·매니페스트 해석·백업 파일 판별 등 순수 로직.</summary>
public static class CliUpdateLogic
{
    public const string AppZipAssetName = "AIUsageMonitor-win-x64.zip";
    public const string AppSha256AssetName = "SHA256SUMS.txt";
    public const string AppExeName = "AIUsageMonitor.exe";
    const string AppReleasePathPrefix = "/seok2417-crypto/AIUsageMonitor/releases/";

    static readonly Regex LocalVersionRegex = new(
        @"(?m)^(?:codex-cli |agy (?:version )?|v)?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?(?=\s|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex StrictStableRegex = new(
        @"^(\d+)\.(\d+)\.(\d+)$",
        RegexOptions.Compiled);

    static readonly Regex Sha256HexRegex = new(
        @"^[0-9a-fA-F]{64}$",
        RegexOptions.Compiled);

    static readonly Regex AppBackupRegex = new(
        @"^AIUsageMonitor\.exe\.old\.\d+\.[0-9a-f]{8,}$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex AppPendingRegex = new(
        @"^AIUsageMonitor\.exe\.new\.[0-9a-f]{32}$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex ClaudeBackupRegex = new(
        @"^claude\.exe\.old\.\d+\.\d+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex AgyBackupRegex = new(
        @"^agy\.exe\.\d+\.old$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string DisplayName(CliToolId tool) => tool switch
    {
        CliToolId.AIUsageMonitor => "AIUsageMonitor",
        CliToolId.Codex => "Codex",
        CliToolId.ClaudeCode => "Claude Code",
        CliToolId.Antigravity => "Antigravity",
        _ => tool.ToString(),
    };

    public static ProviderId? ToProvider(CliToolId tool) => tool switch
    {
        CliToolId.AIUsageMonitor => null,
        CliToolId.Codex => ProviderId.Codex,
        CliToolId.ClaudeCode => ProviderId.Claude,
        CliToolId.Antigravity => ProviderId.Antigravity,
        _ => null,
    };

    public static bool TryParseInstalledVersion(string? output, out CliSemVer? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(output)) return false;
        var m = LocalVersionRegex.Match(output);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major) ||
            !int.TryParse(m.Groups[2].Value, out var minor) ||
            !int.TryParse(m.Groups[3].Value, out var patch))
            return false;
        var pre = m.Groups[4].Success ? m.Groups[4].Value : null;
        version = new CliSemVer(major, minor, patch, pre);
        return true;
    }

    public static bool TryParseStrictStable(string? text, out CliSemVer? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = StrictStableRegex.Match(text.Trim());
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major) ||
            !int.TryParse(m.Groups[2].Value, out var minor) ||
            !int.TryParse(m.Groups[3].Value, out var patch))
            return false;
        version = new CliSemVer(major, minor, patch);
        return true;
    }

    public static bool TryParseReleaseResponse(CliToolId tool, string? body, out CliSemVer? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            string? raw = tool switch
            {
                CliToolId.ClaudeCode => body.Trim(),
                CliToolId.Codex or CliToolId.Antigravity => ReadJsonVersion(body),
                _ => null,
            };
            return TryParseStrictStable(raw, out version);
        }
        catch (JsonException) { return false; }
    }

    static string? ReadJsonVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
               doc.RootElement.TryGetProperty("version", out var v) &&
               v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
    }

    public static CliUpdateStatus EvaluateStatus(CliSemVer installed, CliSemVer latest, bool canAutoUpgrade)
    {
        var cmp = installed.CompareTo(latest);
        if (cmp > 0) return CliUpdateStatus.HigherInstalled;
        if (cmp == 0) return CliUpdateStatus.UpToDate;
        return canAutoUpgrade ? CliUpdateStatus.Available : CliUpdateStatus.ManualOnly;
    }

    public static bool IsRemovableBackupFile(CliToolId tool, string fileName) => tool switch
    {
        CliToolId.AIUsageMonitor => AppBackupRegex.IsMatch(fileName),
        CliToolId.ClaudeCode => ClaudeBackupRegex.IsMatch(fileName),
        CliToolId.Antigravity => AgyBackupRegex.IsMatch(fileName),
        _ => false,
    };

    /// <summary>자체 업데이트가 교체 전에 만드는 임시 새 실행 파일(AIUsageMonitor.exe.new.&lt;guid&gt;)인지 판별한다.</summary>
    public static bool IsPendingAppFile(string fileName) => AppPendingRegex.IsMatch(fileName);

    /// <summary>
    /// 이 저장소의 github.com 릴리스 주소이거나 GitHub가 자산을 내려주는 리다이렉트 호스트인지 확인한다.
    /// 둘 다 HTTPS 기본 포트여야 하고 사용자 정보(user@)가 없어야 한다.
    /// </summary>
    public static bool IsTrustedGitHubUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || uri.UserInfo.Length > 0) return false;
        if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith(AppReleasePathPrefix, StringComparison.OrdinalIgnoreCase) &&
                   !uri.AbsolutePath.Contains("..", StringComparison.Ordinal);
        return uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>GitHub Releases latest API JSON을 해석한다. draft/prerelease는 무시한다.</summary>
    public static bool TryParseGitHubRelease(string? json, out AppReleaseInfo? release)
    {
        release = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return false;
            if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return false;

            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(tag)) return false;
            if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag[1..];
            if (!TryParseStrictStable(tag, out var ver) || ver == null) return false;

            var htmlUrl = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            if (!IsTrustedGitHubUrl(htmlUrl)) return false;

            string? zipUrl = null;
            string? shaUrl = null;
            string? inlineSha = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    var dl = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (string.Equals(name, AppZipAssetName, StringComparison.OrdinalIgnoreCase) && IsTrustedGitHubUrl(dl))
                    {
                        zipUrl = dl;
                        if (a.TryGetProperty("digest", out var dig) && dig.ValueKind == JsonValueKind.String &&
                            TryParseDigestField(dig.GetString(), out var hex))
                            inlineSha = hex;
                    }
                    else if (string.Equals(name, AppSha256AssetName, StringComparison.OrdinalIgnoreCase) && IsTrustedGitHubUrl(dl))
                    {
                        shaUrl = dl;
                    }
                }
            }

            release = new AppReleaseInfo(ver, htmlUrl!, zipUrl, shaUrl, inlineSha);
            return true;
        }
        catch (JsonException) { return false; }
    }

    static bool TryParseDigestField(string? digest, out string? hex)
    {
        hex = null;
        if (string.IsNullOrWhiteSpace(digest)) return false;
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var candidate = digest[prefix.Length..].Trim();
        if (!Sha256HexRegex.IsMatch(candidate)) return false;
        hex = candidate.ToUpperInvariant();
        return true;
    }

    /// <summary>SHA256SUMS.txt 형식(&lt;64hex&gt;  filename 또는 &lt;64hex&gt; *filename)에서 대상 파일의 SHA-256을 추출한다.</summary>
    public static bool TryParseSha256Sums(string? text, string targetFileName, out string? hex)
    {
        hex = null;
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(targetFileName)) return false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 66) continue;
            var parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !Sha256HexRegex.IsMatch(parts[0])) continue;
            var name = parts[1].Trim().TrimStart('*');
            if (string.Equals(name, targetFileName, StringComparison.OrdinalIgnoreCase))
            {
                hex = parts[0].ToUpperInvariant();
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// GitHub 자산 digest와 SHA256SUMS.txt 해시를 교차 확인한다. 둘 다 있는데 서로 다르면 false.
    /// 하나만 있으면 그 값을, 둘 다 없으면 null을 돌려준다.
    /// </summary>
    public static bool TryResolveExpectedSha256(string? assetDigest, string? sumsHash, out string? expected)
    {
        expected = null;
        if (!string.IsNullOrEmpty(assetDigest) && !string.IsNullOrEmpty(sumsHash) &&
            !string.Equals(assetDigest, sumsHash, StringComparison.OrdinalIgnoreCase))
            return false;
        expected = string.IsNullOrEmpty(assetDigest) ? sumsHash : assetDigest;
        if (string.IsNullOrEmpty(expected)) expected = null;
        return true;
    }

    public static CliUpdateSummary Summarize(IEnumerable<CliUpdateStatus> statuses)
    {
        int done = 0, upToDate = 0, higher = 0, available = 0, manual = 0, missing = 0, failed = 0, noRelease = 0;
        foreach (var s in statuses)
        {
            switch (s)
            {
                case CliUpdateStatus.Updated: done++; break;
                case CliUpdateStatus.UpToDate: upToDate++; break;
                case CliUpdateStatus.HigherInstalled: higher++; break;
                case CliUpdateStatus.Available: available++; break;
                case CliUpdateStatus.ManualOnly: manual++; break;
                case CliUpdateStatus.Missing: missing++; break;
                case CliUpdateStatus.Failed: failed++; break;
                case CliUpdateStatus.NoRelease: noRelease++; break;
            }
        }
        return new CliUpdateSummary(done, upToDate, higher, available, manual, missing, failed, noRelease);
    }
}
