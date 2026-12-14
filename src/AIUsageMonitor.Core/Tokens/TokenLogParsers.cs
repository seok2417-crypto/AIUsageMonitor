using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIUsageMonitor.Core.Tokens;

// Usage normalization and replay/deduplication rules adapted from ccusage (MIT).
// https://github.com/ccusage/ccusage/tree/main/rust/adapters
internal static class TokenLogParsers
{
    public static bool MightContainUsage(TokenProvider provider, ReadOnlySpan<byte> line) => provider switch
    {
        TokenProvider.ClaudeCode => line.IndexOf("\"usage\""u8) >= 0,
        TokenProvider.Antigravity => line.IndexOf("\"output_tokens\""u8) >= 0 ||
                                     line.IndexOf("\"input_tokens\""u8) >= 0 ||
                                     line.IndexOf("\"cache_read_tokens\""u8) >= 0,
        _ => line.IndexOf("\"token_count\""u8) >= 0 || line.IndexOf("\"token_usage_record\""u8) >= 0 ||
             line.IndexOf("\"turn_context\""u8) >= 0 || line.IndexOf("\"session_meta\""u8) >= 0 ||
             line.IndexOf("\"compacted\""u8) >= 0 || line.IndexOf("\"thread_settings_applied\""u8) >= 0
    };

    /// <summary>
    /// Antigravity 대화 기록(brain/&lt;대화 ID&gt;/.system_generated/logs/transcript.jsonl)의 모델 응답 한 줄.
    /// 형식: {"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"…Z","model":"gemini-…",
    /// "input_tokens":n,"cache_read_tokens":n,"output_tokens":n,…}. input_tokens는 캐시 읽기를 뺀 일반 입력이다.
    /// 본문·도구 인자는 읽지 않는다.
    /// </summary>
    public static void ReadAntigravity(JsonElement row, string conversationId, List<TokenUsage> entries)
    {
        if (row.ValueKind != JsonValueKind.Object) return;
        if (!Has(row, "input_tokens") && !Has(row, "output_tokens") && !Has(row, "cache_read_tokens")) return;
        if (Text(row, "source") is { } source && source != "MODEL") return;
        var counts = new TokenCounts(ReadNumber(row, "input_tokens"), ReadNumber(row, "output_tokens"),
            ReadNumber(row, "cache_read_tokens"), ReadNumber(row, "cache_write_tokens") + ReadNumber(row, "cache_creation_tokens"));
        if (counts.Total == 0) return;
        if (!TryTime(row, "created_at", out var time) && !TryTime(row, "timestamp", out time))
            throw new JsonException("Missing usage timestamp.");
        var step = Field(row, "step_index");
        var conversation = conversationId.ToUpperInvariant();
        var key = step.ValueKind == JsonValueKind.Number && step.TryGetInt64(out var index)
            ? Key($"antigravity\0{conversation}\0{index}")
            : null;
        entries.Add(new TokenUsage(time, Text(row, "model") ?? "", counts, key));

        static bool Has(JsonElement obj, string name) => obj.TryGetProperty(name, out _);
    }

    /// <summary>같은 대화의 같은 단계가 여러 번(재기록·다른 기록 폴더) 남으면 가장 큰 값 하나만 센다.</summary>
    public static IEnumerable<TokenUsage> DistinctAntigravity(IEnumerable<IEnumerable<TokenUsage>> copies)
    {
        var byStep = new Dictionary<string, TokenUsage>(StringComparer.Ordinal);
        // 단계 번호가 없으면 같은 대화의 사본 사이에서만 동일 시각·모델·토큰 기록을 중복 제거한다.
        var maxOccurrences = new Dictionary<TokenUsage, int>();
        foreach (var entries in copies)
        {
            var occurrences = new Dictionary<TokenUsage, int>();
            foreach (var entry in entries)
            {
                if (entry.Key is { } key) KeepBest(byStep, key, entry);
                else
                {
                    var count = occurrences[entry] = occurrences.GetValueOrDefault(entry) + 1;
                    if (count <= maxOccurrences.GetValueOrDefault(entry)) continue;
                    maxOccurrences[entry] = count;
                    yield return entry;
                }
            }
        }
        foreach (var entry in byStep.Values) yield return entry;
    }

    public static void ReadClaude(JsonElement row, string fallbackSession, List<TokenUsage> entries)
    {
        var rowType = Text(row, "type");
        if (rowType is not (null or "assistant")) return;
        var message = Field(row, "message");
        var usage = Field(message, "usage");
        if (usage.ValueKind != JsonValueKind.Object) return;
        if (!TryTime(row, "timestamp", out var time)) throw new JsonException("Missing usage timestamp.");

        var model = Text(message, "model");
        if (model == "<synthetic>") return;
        var requestId = Text(row, "requestId");
        var messageId = Text(message, "id");
        var sessionId = Text(row, "sessionId") ?? fallbackSession;
        var sidechain = Field(row, "isSidechain").ValueKind == JsonValueKind.True;
        var requestKey = requestId is null ? null : Key($"request\0{requestId}\0{messageId}");
        var messageKey = messageId is null ? null : Key($"message\0{sessionId}\0{messageId}\0{time.UtcTicks}");
        var sessionKey = messageId is null ? null : Key($"session\0{sessionId}\0{messageId}");
        Add(usage, model, "");

        var iterations = Field(usage, "iterations");
        if (iterations.ValueKind != JsonValueKind.Array) return;
        var advisorIndex = 0;
        foreach (var iteration in iterations.EnumerateArray())
        {
            if (Text(iteration, "type") == "advisor_message")
                Add(iteration, Text(iteration, "model") ?? Text(row, "advisorModel"), $"-{advisorIndex++}");
        }

        void Add(JsonElement value, string? usageModel, string suffix)
        {
            var counts = ClaudeCounts(value);
            if (counts.Total == 0) return;
            entries.Add(new TokenUsage(time, usageModel ?? "", counts,
                requestKey is null ? null : requestKey + suffix,
                messageKey is null ? null : messageKey + suffix,
                sessionKey is null ? null : sessionKey + suffix, sidechain));
        }
    }

    static TokenCounts ClaudeCounts(JsonElement usage)
    {
        var creation = Field(usage, "cache_creation");
        var cacheWrite = ReadNumber(usage, "cache_creation_input_tokens");
        if (cacheWrite == 0)
            cacheWrite = ReadNumber(creation, "ephemeral_5m_input_tokens") + ReadNumber(creation, "ephemeral_1h_input_tokens");
        return new TokenCounts(ReadNumber(usage, "input_tokens"), ReadNumber(usage, "output_tokens"),
            ReadNumber(usage, "cache_read_input_tokens"), cacheWrite);
    }

    public static IEnumerable<TokenUsage> DistinctClaude(IEnumerable<TokenUsage> entries)
    {
        var byRequest = new Dictionary<string, TokenUsage>(StringComparer.Ordinal);
        var byMessage = new Dictionary<string, TokenUsage>(StringComparer.Ordinal);
        var sidechains = new Dictionary<string, TokenUsage>(StringComparer.Ordinal);
        var parentMessages = new HashSet<string>(StringComparer.Ordinal);
        var requestedMessages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.SessionMessageKey is { } sessionKey)
            {
                if (entry.Sidechain)
                {
                    KeepBest(sidechains, sessionKey, entry);
                    continue;
                }
                parentMessages.Add(sessionKey);
            }
            if (entry.Key is { } request)
            {
                KeepBest(byRequest, request, entry);
                if (entry.MessageKey is { } message) requestedMessages.Add(message);
            }
            else if (entry.MessageKey is { } message)
                KeepBest(byMessage, message, entry);
            else
                yield return entry;
        }

        var countedRequests = byRequest.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var entry in byRequest.Values) yield return entry;
        foreach (var (message, entry) in byMessage)
            if (!requestedMessages.Contains(message)) yield return entry;
        foreach (var (sessionMessage, entry) in sidechains)
            if (!parentMessages.Contains(sessionMessage) &&
                (entry.Key is null || countedRequests.Add(entry.Key))) yield return entry;
    }

    static void KeepBest(Dictionary<string, TokenUsage> entries, string key, TokenUsage candidate)
    {
        if (!entries.TryGetValue(key, out var current) || candidate.Tokens.Total > current.Tokens.Total ||
            (candidate.Tokens.Total == current.Tokens.Total && candidate.Tokens.Output > current.Tokens.Output))
            entries[key] = candidate;
        else if (candidate.Tokens == current.Tokens && candidate.Time < current.Time)
            entries[key] = current with { Time = candidate.Time };
    }

    internal sealed record class CodexState
    {
        public string Model { get; set; } = "";
        public CodexCounts? Previous { get; set; }
        public string? SessionKey { get; set; }
        public string? ParentKey { get; set; }
        public DateTimeOffset? ForkedAt { get; set; }
        public int? FirstOwnEntry { get; set; }
        public int? FirstForeignEntry { get; set; }
        public string? LatestResponseKey { get; set; }
        public Dictionary<string, CodexResponse> Responses { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> Compactions { get; set; } = new(StringComparer.Ordinal);

        public CodexState Copy() => this with
        {
            Responses = new(Responses, StringComparer.Ordinal),
            Compactions = new(Compactions, StringComparer.Ordinal)
        };
    }

    internal sealed record CodexResponse(TokenUsage Usage, CodexCounts? ThreadTotal, bool Counted = false, string? ExplicitModel = null);

    internal readonly record struct CodexCounts(long Input, long Read, long Write, long Output)
    {
        public CodexCounts Since(CodexCounts prior) =>
            new(Math.Max(0, Input - prior.Input), Math.Max(0, Read - prior.Read),
                Math.Max(0, Write - prior.Write), Math.Max(0, Output - prior.Output));

        public TokenCounts Normalize()
        {
            var read = Math.Clamp(Read, 0, Input);
            var write = Math.Clamp(Write, 0, Input - read);
            return new TokenCounts(Input - read - write, Output, read, write);
        }
    }

    public static void ReadCodex(JsonElement row, CodexState state, List<TokenUsage> entries)
    {
        var type = Text(row, "type");
        var payload = Field(row, "payload");
        switch (type)
        {
            case "session_meta":
                state.Model = Text(payload, "model") ?? state.Model;
                if (Text(payload, "id") is { } sessionId) state.SessionKey = Key(sessionId);
                var spawned = Field(Field(Field(payload, "source"), "subagent"), "thread_spawn");
                var parent = Text(payload, "forked_from_id") ?? Text(payload, "parent_thread_id") ?? Text(spawned, "parent_thread_id");
                if (parent is not null && Field(payload, "history_base").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                {
                    state.ParentKey = Key(parent);
                    if (TryTime(row, "timestamp", out var start) || TryTime(payload, "timestamp", out start))
                        state.ForkedAt = start;
                }
                return;
            case "turn_context":
                state.Model = CodexModel(payload) ?? state.Model;
                return;
            case "token_usage_record":
                ObserveCodexOwner(payload, state, entries.Count);
                var responseId = Text(payload, "response_id");
                var usage = ReadCodexCounts(Field(payload, "usage"));
                if (responseId is null || usage is null || !TryTime(row, "timestamp", out var responseTime)) return;
                var key = Key(responseId);
                state.LatestResponseKey = key;
                var model = CodexModel(payload);
                var record = new TokenUsage(responseTime, model ?? state.Model, usage.Value.Normalize(), key);
                state.Responses.TryAdd(key, new CodexResponse(record, ReadCodexCounts(Field(payload, "thread_token_usage")), ExplicitModel: model));
                TryCountCompaction(state, entries, key);
                return;
            case "compacted":
                var id = Text(payload, "compaction_response_id");
                if (id is null) return;
                var compaction = Key(id);
                state.Compactions.Add(compaction);
                TryCountCompaction(state, entries, compaction);
                return;
            case "event_msg" when Text(payload, "type") == "token_count":
                ReadCodexCount(row, payload, state, entries);
                return;
            case "event_msg" when Text(payload, "type") == "thread_settings_applied":
                ObserveCodexOwner(payload, state, entries.Count);
                return;
        }
    }

    static void ReadCodexCount(JsonElement row, JsonElement payload, CodexState state, List<TokenUsage> entries)
    {
        var info = Field(payload, "info");
        var total = ReadCodexCounts(Field(info, "total_token_usage"));
        var last = ReadCodexCounts(Field(info, "last_token_usage"));
        if (total is null && last is null) return;
        if (!TryTime(row, "timestamp", out var time)) throw new JsonException("Missing usage timestamp.");
        var previous = state.Previous;
        if (total is not null) state.Previous = total;
        if (total is not null && total == previous) return;
        var delta = last ?? (total ?? default).Since(previous ?? default);
        var tokens = delta.Normalize();
        if (tokens.Total == 0) return;

        string? responseKey = null, responseModel = null;
        if (state.LatestResponseKey is { } latest && state.Responses.TryGetValue(latest, out var response) &&
            (response.Usage.Tokens == tokens || (total is not null && response.ThreadTotal == total)))
        {
            responseKey = latest;
            responseModel = response.ExplicitModel;
            state.LatestResponseKey = null;
            state.Responses.Remove(latest);
            if (response.Counted) return;
        }
        state.Model = CodexModel(payload) ?? CodexModel(info) ?? state.Model;
        entries.Add(new TokenUsage(time, responseModel ?? state.Model, tokens, responseKey));
    }

    static string? CodexModel(JsonElement value) =>
        Text(value, "model") ?? Text(value, "model_name") ?? Text(Field(value, "metadata"), "model");

    static void ObserveCodexOwner(JsonElement payload, CodexState state, int entryCount)
    {
        if (state.ParentKey is null || state.FirstOwnEntry.HasValue || Text(payload, "thread_id") is not { } owner) return;
        if (Key(owner) == state.SessionKey) state.FirstOwnEntry = entryCount;
        else state.FirstForeignEntry ??= entryCount;
    }

    public static IEnumerable<TokenUsage> DistinctCodex(CodexState state, IReadOnlyList<TokenUsage> entries,
        IReadOnlyList<TokenUsage>? parentEntries)
    {
        var boundary = state.FirstOwnEntry ?? entries.Count;
        var prefix = 0;
        if (parentEntries is not null)
        {
            // A fork can preserve the beginning or the end of its parent's accounting history.
            var parentCounts = parentEntries.TakeWhile(entry => state.ForkedAt is null || entry.Time <= state.ForkedAt)
                .Select(entry => entry.Tokens).ToArray();
            var leading = entries.Take(boundary).Select(entry => entry.Tokens).ToArray();
            prefix = ReplayLength(parentCounts, leading);
        }
        else if (state.ParentKey is not null && state.ForkedAt is { } start)
        {
            while (prefix < boundary && entries[prefix].Time < start) prefix++;
        }

        for (var i = prefix; i < entries.Count; i++)
        {
            if (state.FirstOwnEntry is { } own && state.FirstForeignEntry is { } foreign && i >= foreign && i < own)
                continue;
            yield return entries[i];
        }
    }

    static int ReplayLength(TokenCounts[] parent, TokenCounts[] child)
    {
        var length = Math.Min(parent.Length, child.Length);
        if (length == 0) return 0;
        var prefix = 0;
        while (prefix < length && parent[prefix] == child[prefix]) prefix++;
        if (prefix == length) return prefix;

        // Match the child's prefix against the end of the parent's sequence in linear time.
        var failure = new int[length];
        for (var i = 1; i < length; i++)
        {
            var matched = failure[i - 1];
            while (matched > 0 && child[i] != child[matched]) matched = failure[matched - 1];
            failure[i] = child[i] == child[matched] ? matched + 1 : 0;
        }
        var suffix = 0;
        for (var i = parent.Length - length; i < parent.Length; i++)
        {
            while (suffix > 0 && parent[i] != child[suffix]) suffix = failure[suffix - 1];
            if (parent[i] == child[suffix]) suffix++;
        }
        return Math.Max(prefix, suffix);
    }

    static void TryCountCompaction(CodexState state, List<TokenUsage> entries, string key)
    {
        if (!state.Compactions.Contains(key) || !state.Responses.TryGetValue(key, out var response) || response.Counted) return;
        entries.Add(response.Usage);
        state.Responses[key] = response with { Counted = true };
    }

    static CodexCounts? ReadCodexCounts(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? new CodexCounts(ReadNumber(value, "input_tokens"), ReadNumber(value, "cached_input_tokens"),
            ReadNumber(value, "cache_write_input_tokens"), ReadNumber(value, "output_tokens"))
        : null;

    static long ReadNumber(JsonElement obj, string key)
    {
        var field = Field(obj, key);
        if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return 0;
        // Recorded counts are far below Int32.MaxValue per request. The upper bound
        // rejects corrupt values while leaving room for long-running thread totals.
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var value) && value is >= 0 and <= 1_000_000_000_000_000)
            return value;
        throw new JsonException("Invalid token count.");
    }

    static bool TryTime(JsonElement obj, string property, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(Text(obj, property), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time);

    static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    public static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}
