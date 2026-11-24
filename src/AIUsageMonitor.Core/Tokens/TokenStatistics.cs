namespace AIUsageMonitor.Core.Tokens;

internal enum TokenProvider { Codex, ClaudeCode }
internal enum TokenPeriod { Today, Week, Month, All }

internal readonly record struct TokenCounts(long Input, long Output, long CacheRead, long CacheWrite)
{
    public long Total => Input + Output + CacheRead + CacheWrite;

    public static TokenCounts operator +(TokenCounts a, TokenCounts b) =>
        new(a.Input + b.Input, a.Output + b.Output, a.CacheRead + b.CacheRead, a.CacheWrite + b.CacheWrite);
}

internal sealed record TokenUsage(DateTimeOffset Time, string Model, TokenCounts Tokens,
    string? Key = null, string? MessageKey = null, string? SessionMessageKey = null, bool Sidechain = false);

internal sealed record TokenDay(DateOnly Date, TokenProvider Provider, string Model, TokenCounts Tokens);
internal sealed record TokenStatisticsData(IReadOnlyList<TokenDay> Days, int FileCount, int ReadFailures, int SkippedRecords)
{
    public static readonly TokenStatisticsData Empty = new([], 0, 0, 0);

    public IEnumerable<TokenDay> InPeriod(TokenPeriod period, DateOnly today)
    {
        if (period == TokenPeriod.All) return Days;
        var start = period switch
        {
            TokenPeriod.Week => today.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
            TokenPeriod.Month => new DateOnly(today.Year, today.Month, 1),
            _ => today
        };
        return Days.Where(day => day.Date >= start && day.Date <= today);
    }
}
