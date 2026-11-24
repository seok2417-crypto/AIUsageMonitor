namespace AIUsageMonitor.Core.Parsing;

public static class WindowNames
{
    /// <summary>Names a window from its provider-defined duration, not from calendar assumptions.</summary>
    public static string FromDuration(long? minutes, string fallback)
    {
        if (minutes is not long m || m <= 0) return fallback;
        if (m == 10080) return "주간 한도 (7일)";
        if (m % 1440 == 0) return $"{m / 1440}일 한도";
        if (m % 60 == 0) return $"{m / 60}시간 한도";
        return $"{m}분 한도";
    }

    public static string PlanDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim().ToLowerInvariant();
        return s switch
        {
            "free" => "Free",
            "go" => "Go",
            "plus" => "Plus",
            "pro" => "Pro",
            "prolite" => "Pro Lite",
            "promax" => "Pro Max",
            "team" => "Team",
            "business" => "Business",
            "enterprise" => "Enterprise",
            "edu" => "Edu",
            "unknown" => "",
            "claude_pro" => "Pro",
            "claude_max" => "Max",
            "claude_team" => "Team",
            "claude_enterprise" => "Enterprise",
            _ => raw.Trim(),
        };
    }
}
