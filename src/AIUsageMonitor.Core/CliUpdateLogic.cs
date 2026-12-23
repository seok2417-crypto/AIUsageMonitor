using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIUsageMonitor.Core;

public enum CliToolId { Codex, ClaudeCode, Antigravity }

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

public sealed record CliUpdateSummary(int Done, int UpToDate, int Higher, int Available, int Manual, int Missing, int Failed);

/// <summary>CLI 버전 파싱·비교·매니페스트 해석·백업 파일 판별 등 순수 로직.</summary>
public static class CliUpdateLogic
{
    static readonly Regex LocalVersionRegex = new(
        @"(?m)^(?:codex-cli |agy (?:version )?|v)?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?(?=\s|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex StrictStableRegex = new(
        @"^(\d+)\.(\d+)\.(\d+)$",
        RegexOptions.Compiled);

    static readonly Regex ClaudeBackupRegex = new(
        @"^claude\.exe\.old\.\d+\.\d+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex AgyBackupRegex = new(
        @"^agy\.exe\.\d+\.old$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string DisplayName(CliToolId tool) => tool switch
    {
        CliToolId.Codex => "Codex",
        CliToolId.ClaudeCode => "Claude Code",
        CliToolId.Antigravity => "Antigravity",
        _ => tool.ToString(),
    };

    public static ProviderId ToProvider(CliToolId tool) => tool switch
    {
        CliToolId.Codex => ProviderId.Codex,
        CliToolId.ClaudeCode => ProviderId.Claude,
        CliToolId.Antigravity => ProviderId.Antigravity,
        _ => ProviderId.Codex,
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
        CliToolId.ClaudeCode => ClaudeBackupRegex.IsMatch(fileName),
        CliToolId.Antigravity => AgyBackupRegex.IsMatch(fileName),
        _ => false,
    };

    public static CliUpdateSummary Summarize(IEnumerable<CliUpdateStatus> statuses)
    {
        int done = 0, upToDate = 0, higher = 0, available = 0, manual = 0, missing = 0, failed = 0;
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
            }
        }
        return new CliUpdateSummary(done, upToDate, higher, available, manual, missing, failed);
    }
}
