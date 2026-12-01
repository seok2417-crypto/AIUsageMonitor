namespace AIUsageMonitor.Core.Tokens;

/// <summary>
/// 집계 출처. 값은 색인 캐시에 숫자로 저장되므로 기존 값의 순서를 바꾸지 않는다.
/// <see cref="Antigravity"/>는 여러 모델이 섞인 Antigravity 대화 기록 파일의 종류이며,
/// 집계 결과(<see cref="TokenDay"/>)에서는 모델 계열에 따라 AntigravityGemini/Claude/Gpt/Other로 나뉜다.
/// </summary>
internal enum TokenProvider { Codex, ClaudeCode, Antigravity, AntigravityGemini, AntigravityClaude, AntigravityGpt, AntigravityOther }
internal enum TokenPeriod { Today, Week, Month, All }

internal static class TokenProviders
{
    /// <summary>집계 화면에 표시하는 출처 순서.</summary>
    public static readonly TokenProvider[] Displayed =
    [
        TokenProvider.Codex, TokenProvider.ClaudeCode, TokenProvider.AntigravityGemini,
        TokenProvider.AntigravityClaude, TokenProvider.AntigravityGpt, TokenProvider.AntigravityOther
    ];

    public static bool IsAntigravity(TokenProvider provider) => provider is TokenProvider.Antigravity or
        TokenProvider.AntigravityGemini or TokenProvider.AntigravityClaude or TokenProvider.AntigravityGpt or TokenProvider.AntigravityOther;

    /// <summary>Antigravity 안에서 사용한 모델을 계열별 출처로 나눈다. 기존 Claude Code·Codex 집계와 섞지 않는다.</summary>
    public static TokenProvider ForAntigravityModel(string? model)
    {
        var name = model?.Trim() ?? "";
        if (name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)) return TokenProvider.AntigravityGemini;
        if (name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)) return TokenProvider.AntigravityClaude;
        if (name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase) || name.StartsWith("openai", StringComparison.OrdinalIgnoreCase) ||
            (name.Length > 1 && name[0] is 'o' or 'O' && char.IsDigit(name[1])))
            return TokenProvider.AntigravityGpt;
        return TokenProvider.AntigravityOther;
    }

    static readonly string[] EffortSuffixes = ["-minimal", "-low", "-medium", "-high", "-xhigh", "-max"];

    /// <summary>
    /// Antigravity 기록의 모델 id에서 추론 강도 접미사를 뗀다(예: gemini-4-neon-high → gemini-4-neon).
    /// Claude Code·Codex 기록처럼 모델 단위로 합쳐 보이게 하기 위함이다.
    /// </summary>
    public static string AntigravityModelName(string? model)
    {
        var name = model?.Trim() ?? "";
        foreach (var suffix in EffortSuffixes)
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name[..^suffix.Length];
        }
        return name;
    }

    public static string Label(TokenProvider provider) => provider switch
    {
        TokenProvider.Codex => "Codex",
        TokenProvider.ClaudeCode => "Claude Code",
        TokenProvider.AntigravityGemini => "Antigravity · Gemini",
        TokenProvider.AntigravityClaude => "Antigravity · Claude",
        TokenProvider.AntigravityGpt => "Antigravity · GPT",
        TokenProvider.AntigravityOther => "Antigravity · 기타",
        TokenProvider.Antigravity => "Antigravity",
        _ => provider.ToString()
    };
}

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
