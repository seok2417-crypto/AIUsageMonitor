using System.IO;
using System.Text;
using System.Text.Json;
using AIUsageMonitor.Core.Tokens;
using ZstdSharp;

namespace AIUsageMonitor.Tests;

public sealed class TokenStatisticsTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("aiusage-tokens-").FullName;
    string IndexPath => Path.Combine(_root, "index.json");
    string Codex => Path.Combine(_root, "codex");
    string Claude => Path.Combine(_root, "claude");
    string AntigravityCliBrain => Path.Combine(_root, "antigravity-cli", "brain");
    string AntigravityIdeBrain => Path.Combine(_root, "antigravity", "brain");
    TokenLogIndex Open(TimeZoneInfo? zone = null, bool withAntigravity = false) =>
        new(IndexPath, Codex, Claude, zone ?? TimeZoneInfo.Utc,
            withAntigravity ? [AntigravityCliBrain, AntigravityIdeBrain] : null);

    [Fact]
    public void CodexUsesDistinctSnapshotsAndNonOverlappingBuckets()
    {
        var path = Create(Codex, "sessions", "rollout-session.jsonl");
        File.WriteAllLines(path, [
            Context("model-one"),
            Count(100, 40, 30, 25, 100, 25),
            Count(100, 40, 30, 25, 100, 25),
            Context("model-two"),
            Count(150, 40, 30, 30)
        ]);

        var data = Open().Refresh();
        Assert.Equal(new TokenCounts(30, 25, 40, 30), data.Days.Single(day => day.Model == "model-one").Tokens);
        Assert.Equal(new TokenCounts(50, 5, 0, 0), data.Days.Single(day => day.Model == "model-two").Tokens);
    }

    [Fact]
    public void AppendIncompleteLineAndRestartDoNotDuplicateRecordedUsage()
    {
        var path = Create(Codex, "sessions", "rollout-session.jsonl");
        File.WriteAllLines(path, [Context("model-one"), Count(100, 0, 0, 20)]);
        var first = Open();
        Assert.Equal(120, first.Refresh().Days.Single().Tokens.Total);
        var next = Count(200, 0, 0, 30);
        File.AppendAllText(path, next[..40]);
        Assert.Equal(120, first.Refresh().Days.Single().Tokens.Total);
        File.AppendAllText(path, next[40..] + "\n");
        var restarted = Open();
        Assert.Equal(230, restarted.Refresh().Days.Single().Tokens.Total);
        Assert.Equal(230, Open().Refresh().Days.Single().Tokens.Total);
        File.WriteAllLines(path, [Context("model-two"), Count(30, 0, 0, 2)]);
        Assert.Equal(32, restarted.Refresh().Days.Single(day => day.Model == "model-two").Tokens.Total);
    }

    [Fact]
    public void CodexArchiveReadsZstandardWithoutCountingAnActiveCopy()
    {
        var archived = Create(Codex, "archived_sessions", "rollout-one.jsonl.zst");
        var second = Create(Codex, "archived_sessions", "rollout-two.jsonl.zst");
        var active = Create(Codex, "sessions", "rollout-one.jsonl");
        var text = Context("model-one") + "\n" + Count(100, 40, 30, 25) + "\n";
        using var compressor = new Compressor();
        File.WriteAllBytes(archived, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        File.WriteAllBytes(second, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        File.WriteAllText(active, text);

        var data = Open().Refresh();
        Assert.Equal(2, data.FileCount);
        Assert.Equal(0, data.ReadFailures);
        Assert.Equal(250, data.Days.Single().Tokens.Total);
    }

    [Fact]
    public void CodexForkDropsCopiedParentPrefixEvenWhenAllTimestampsAreEqual()
    {
        var parent = Create(Codex, "sessions", "rollout-parent.jsonl");
        var fork = Create(Codex, "sessions", "rollout-fork.jsonl");
        File.WriteAllLines(parent, [Meta("parent"), Context("parent-model"), Count(100, 0, 0, 20)]);
        File.WriteAllLines(fork, [
            Meta("fork", "parent"), Context("parent-model"), Count(100, 0, 0, 20),
            Context("child-model"), Count(125, 0, 0, 25)
        ]);

        var data = Open().Refresh();
        Assert.Equal(120, data.Days.Single(day => day.Model == "parent-model").Tokens.Total);
        Assert.Equal(30, data.Days.Single(day => day.Model == "child-model").Tokens.Total);
    }

    [Fact]
    public void CodexForkMatchesParentSuffixAtForkTimeInsteadOfEndOfLog()
    {
        var parent = Create(Codex, "sessions", "rollout-parent.jsonl");
        var fork = Create(Codex, "sessions", "rollout-fork.jsonl");
        File.WriteAllLines(parent, [
            Meta("parent"), Context("parent-model"), Count(100, 0, 0, 20),
            Count(120, 0, 0, 25), Count(150, 0, 0, 27, date: "2026-11-24T01:00:00Z")
        ]);
        File.WriteAllLines(fork, [
            Meta("fork", "parent"), Context("parent-model"), Count(20, 0, 0, 5),
            Context("child-model"), Count(45, 0, 0, 15)
        ]);

        var data = Open().Refresh();
        Assert.Equal(177, data.Days.Where(day => day.Model == "parent-model").Sum(day => day.Tokens.Total));
        Assert.Equal(35, data.Days.Single(day => day.Model == "child-model").Tokens.Total);
    }

    [Fact]
    public void ClaudeMergesStreamingAndSidechainCopiesAcrossFiles()
    {
        var main = Create(Claude, "projects/demo", "session.jsonl");
        var agent = Create(Claude, "projects/demo/session/subagents", "agent.jsonl");
        File.WriteAllLines(main, [ClaudeEntry("msg1", "req1", 1), ClaudeEntry("msg1", "req1", 10)]);
        File.WriteAllLines(agent, [
            ClaudeEntry("msg1", "req2", 20, sidechain: true),
            ClaudeEntry("msg2", "req3", 25, sidechain: true),
            ClaudeEntry("msg1", "req1", 10)
        ]);

        var open = Open();
        var data = open.Refresh();
        Assert.Equal(new TokenCounts(10, 35, 80, 60), data.Days.Single().Tokens);
        Assert.DoesNotContain("private-conversation-body", File.ReadAllText(IndexPath));
        Assert.DoesNotContain("req1", File.ReadAllText(IndexPath));
        Assert.Equal(data.Days.Single(), Open().Refresh().Days.Single());
    }

    [Fact]
    public void LocalDaysDriveTodayWeekMonthAndAll()
    {
        var path = Create(Claude, "projects/demo", "session.jsonl");
        File.WriteAllLines(path, [
            ClaudeEntry("msg1", "req1", 1, date: "2026-11-22T15:30:00Z"),
            ClaudeEntry("msg2", "req2", 1, date: "2026-11-15T15:30:00Z"),
            ClaudeEntry("msg3", "req3", 1, date: "2026-10-30T16:30:00Z")
        ]);
        var korea = TimeZoneInfo.CreateCustomTimeZone("UTC+9", TimeSpan.FromHours(9), "UTC+9", "UTC+9");
        var data = Open(korea).Refresh();
        var monday = new DateOnly(2026, 11, 23);
        Assert.Single(data.InPeriod(TokenPeriod.Today, monday));
        Assert.Single(data.InPeriod(TokenPeriod.Week, monday));
        Assert.Equal(2, data.InPeriod(TokenPeriod.Month, monday).Count());
        Assert.Equal(3, data.InPeriod(TokenPeriod.All, monday).Count());
    }

    [Fact]
    public void CopiesWithoutStepIdsKeepRepeatedRowsInOneConversation()
    {
        var first = Create(AntigravityCliBrain, "shared/.system_generated/logs", "transcript.jsonl");
        var second = Create(AntigravityIdeBrain, "shared/.system_generated/logs", "transcript.jsonl");
        var row = JsonSerializer.Serialize(new { source = "MODEL", model = "gemini", input_tokens = 50,
            created_at = "2026-11-23T01:00:00Z" });
        File.WriteAllLines(first, [row, row]);
        File.WriteAllLines(second, [row]);
        Assert.Equal(100, Open(withAntigravity: true).Refresh().Days.Single().Tokens.Total);
    }

    [Fact]
    public void MergeConversationCopiesByStep()
    {
        var orca = Path.Combine(_root, "agy-sessions");
        var first = Create(AntigravityCliBrain, "shared/.system_generated/logs", "transcript.jsonl");
        var second = Create(orca, "one/brain/shared/.system_generated/logs", "transcript.jsonl");
        var step = AntigravityStep(1, "gemini", 100, 0, 0);
        File.WriteAllLines(first, [step, AntigravityStep(3, "gemini", 50, 0, 0)]);
        File.WriteAllLines(second, [step, AntigravityStep(2, "gemini", 200, 0, 0)]);
        var index = new TokenLogIndex(IndexPath, Codex, Claude, TimeZoneInfo.Utc, [AntigravityCliBrain], orca);
        Assert.Equal(350, index.Refresh().Days.Single().Tokens.Total);
        File.AppendAllText(second, AntigravityStep(1, "gemini", 110, 0, 0) + "\n");
        Assert.Equal(360, index.Refresh().Days.Single().Tokens.Total);
    }

    [Fact]
    public void MissingRootKeepsOnlyItsCachedRecordsUntilRecovery()
    {
        var orca = Path.Combine(_root, "agy-sessions");
        TokenLogIndex NewIndex() => new(IndexPath, Codex, Claude, TimeZoneInfo.Utc, [AntigravityCliBrain], orca);
        var path = Create(orca, "one/brain/a/.system_generated/logs", "transcript.jsonl");
        File.WriteAllLines(path, [AntigravityStep(1, "gemini", 100, 0, 0)]);
        var cli = Create(AntigravityCliBrain, "b/.system_generated/logs", "transcript.jsonl");
        File.WriteAllLines(cli, [AntigravityStep(1, "gemini", 50, 0, 0)]);
        Assert.Equal(150, NewIndex().Refresh().Days.Single().Tokens.Total);
        Directory.Move(orca, orca + "-offline");
        File.AppendAllText(cli, AntigravityStep(2, "gemini", 20, 0, 0) + "\n");
        var missing = NewIndex().Refresh();
        Assert.Equal(170, missing.Days.Single().Tokens.Total);
        Assert.True(missing.ReadFailures > 0);
        Directory.Move(orca + "-offline", orca);
        File.Delete(path);
        var recovered = NewIndex().Refresh();
        Assert.Equal(70, recovered.Days.Single().Tokens.Total);
        Assert.Equal(0, recovered.ReadFailures);
    }

    [Fact]
    public void CompleteFinalJsonWithoutNewlineCountsOnce()
    {
        var path = Create(Codex, "sessions", "rollout-tail.jsonl");
        File.WriteAllText(path, Context("A") + "\n" + Count(100, 0, 0, 10));
        Assert.Equal(110, Open().Refresh().Days.Single().Tokens.Total);
        File.AppendAllText(path, "\n" + Count(200, 0, 0, 20));
        Assert.Equal(220, Open().Refresh().Days.Single().Tokens.Total);
        File.AppendAllText(path, "\n");
        Assert.Equal(220, Open().Refresh().Days.Single().Tokens.Total);
    }

    [Fact]
    public void MatchedResponseModelOverridesContextForOneResponse()
    {
        var path = Create(Codex, "sessions", "rollout-model.jsonl");
        var record = JsonSerializer.Serialize(new { type = "token_usage_record", timestamp = "2026-11-23T01:00:00Z",
            payload = new { response_id = "r", model = "B", usage = Usage(100, 0, 0, 10) } });
        File.WriteAllLines(path, [Context("A"), record, Count(100, 0, 0, 10), Count(120, 0, 0, 15)]);
        var days = Open().Refresh().Days;
        Assert.Equal(110, days.Single(d => d.Model == "B").Tokens.Total);
        Assert.Equal(25, days.Single(d => d.Model == "A").Tokens.Total);
    }

    [Fact]
    public async Task OrcaActivityFromNewSessionSignalsCollector()
    {
        var orca = Path.Combine(_root, "agy-sessions");
        await using var collector = new AIUsageMonitor.Services.AntigravityCollector([], null, orcaSessionsRoot: orca);
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        collector.DataMayHaveChanged += (_, _) => signaled.TrySetResult();
        collector.EnsureActivityWatchers();
        var db = Create(orca, "one/conversations", "test.db-wal");
        collector.EnsureActivityWatchers();
        File.WriteAllText(db, "test");
        await signaled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void OrcaSessionsDiscoveredOnRefreshWithoutCountingCliCopiesOrNestedWorkspaces()
    {
        var orca = Path.Combine(_root, "orca", "agy-sessions");
        var index = new TokenLogIndex(IndexPath, Codex, Claude, TimeZoneInfo.Utc, [AntigravityCliBrain], orca);
        void Write(string brain, string id) =>
            File.WriteAllLines(Create(brain, $"{id}/.system_generated/logs", "transcript.jsonl"),
                [AntigravityStep(1, "gemini-4-neon-high", 100, 200, 50)]);

        Write(AntigravityCliBrain, "shared");
        Assert.Equal(1, index.Refresh().FileCount);
        Write(Path.Combine(orca, "one", "brain"), "shared");
        Write(Path.Combine(orca, "one", "brain"), "a");
        Write(Path.Combine(orca, "one", "scratch", "brain"), "ignored");
        Assert.Equal(2, index.Refresh().FileCount);
        Write(Path.Combine(orca, "two", "brain"), "b");
        Assert.Equal(1050, index.Refresh().Days.Single().Tokens.Total);
    }

    [Fact]
    public void AntigravitySeparatesModelFamiliesAndDoesNotMixWithCodexOrClaude()
    {
        var codexPath = Create(Codex, "sessions", "rollout-session.jsonl");
        File.WriteAllLines(codexPath, [Context("gpt-5.4"), Count(100, 20, 0, 10)]);
        var claudePath = Create(Claude, "projects/demo", "session.jsonl");
        File.WriteAllLines(claudePath, [ClaudeEntry("msg1", "req1", 15)]);

        var agPath = Create(AntigravityCliBrain, "conv-a/.system_generated/logs", "transcript.jsonl");
        File.WriteAllLines(agPath, [
            AntigravityUser(0, "mentions \"input_tokens\": 999999 in private-conversation-body"),
            AntigravityStep(1, "gemini-4-neon-high", 1000, 5000, 200),
            AntigravityStep(2, "claude-opus-5-5-high", 300, 1200, 80, cacheWrite: 50),
            AntigravityStep(3, "gpt-5.4", 400, 800, 90),
            AntigravityStep(4, "o3-mini", 100, 200, 30),
            AntigravityStep(5, "custom-model", 50, 0, 10),
            JsonSerializer.Serialize(new { step_index = 6, source = "MODEL", type = "GENERIC", created_at = "2026-11-23T01:05:00Z", content = "tool-result" })
        ]);

        var data = Open(withAntigravity: true).Refresh();

        // 기존 Codex / Claude Code 집계는 Antigravity와 섞이지 않고 그대로 유지된다.
        Assert.Equal(new TokenCounts(80, 10, 20, 0), data.Days.Single(d => d.Provider == TokenProvider.Codex).Tokens);
        Assert.Equal(new TokenCounts(5, 15, 40, 30), data.Days.Single(d => d.Provider == TokenProvider.ClaudeCode).Tokens);

        // Antigravity 내부 모델은 계열별 별도 출처로 집계된다.
        Assert.Equal(new TokenCounts(1000, 200, 5000, 0), data.Days.Single(d => d.Provider == TokenProvider.AntigravityGemini).Tokens);
        Assert.Equal(new TokenCounts(300, 80, 1200, 50), data.Days.Single(d => d.Provider == TokenProvider.AntigravityClaude).Tokens);
        Assert.Equal(new TokenCounts(500, 120, 1000, 0),
            data.Days.Where(d => d.Provider == TokenProvider.AntigravityGpt).Aggregate(default(TokenCounts), (s, d) => s + d.Tokens));
        Assert.Equal(new TokenCounts(50, 10, 0, 0), data.Days.Single(d => d.Provider == TokenProvider.AntigravityOther).Tokens);

        Assert.Equal(3, data.FileCount);
        Assert.Equal(0, data.ReadFailures);
        Assert.Equal(0, data.SkippedRecords);
        Assert.DoesNotContain("private-conversation-body", File.ReadAllText(IndexPath));
        Assert.DoesNotContain("conv-a", File.ReadAllText(IndexPath));

        // 캐시 재로드 후에도 같은 수치를 유지한다.
        var reloaded = Open(withAntigravity: true).Refresh();
        Assert.Equal(data.Days.Sum(d => d.Tokens.Total), reloaded.Days.Sum(d => d.Tokens.Total));
    }

    [Fact]
    public void AntigravityDeduplicatesSameStepIgnoresChunksAndResumesIncrementalAppend()
    {
        var cliLog = Create(AntigravityCliBrain, "conv-dup/.system_generated/logs", "transcript.jsonl");
        var fullCopy = Create(AntigravityCliBrain, "conv-dup/.system_generated/logs", "transcript_full.jsonl");
        var chunkCopy = Create(AntigravityCliBrain, "conv-dup/.system_generated/logs/chunks/transcript", "00000000.jsonl");
        var scratchNoise = Create(AntigravityCliBrain, "conv-dup/scratch", "transcript.jsonl");
        var ideDuplicate = Create(AntigravityIdeBrain, "conv-dup/.system_generated/logs", "transcript.jsonl");

        var step1Small = AntigravityStep(1, "gemini-4-neon-medium", 100, 200, 10);
        var step1Final = AntigravityStep(1, "gemini-4-neon-medium", 100, 200, 50);
        File.WriteAllLines(cliLog, [step1Small, step1Final]);
        File.WriteAllLines(fullCopy, [step1Final]);
        File.WriteAllLines(chunkCopy, [step1Final]);
        File.WriteAllLines(scratchNoise, [AntigravityStep(99, "gemini-4-neon-medium", 9999, 0, 0)]);
        File.WriteAllLines(ideDuplicate, [step1Final]);

        var index = Open(withAntigravity: true);
        var first = index.Refresh();
        Assert.Equal(1, first.FileCount);
        Assert.Equal(new TokenCounts(100, 50, 200, 0), first.Days.Single().Tokens);

        // 불완전한 줄을 먼저 추가했다가 완성해도 중복 집계하지 않는다.
        var step2 = AntigravityStep(2, "gemini-4-neon-medium", 250, 350, 40);
        File.AppendAllText(cliLog, step2[..30]);
        Assert.Equal(350, index.Refresh().Days.Single().Tokens.Total);
        File.AppendAllText(cliLog, step2[30..] + "\n");

        var second = Open(withAntigravity: true).Refresh();
        Assert.Equal(new TokenCounts(350, 90, 550, 0), second.Days.Single().Tokens);
    }

    [Fact]
    public void AntigravityModelClassificationAndLabels()
    {
        var cases = new (string Model, TokenProvider Provider, string Label)[]
        {
            ("gemini-4-neon-high", TokenProvider.AntigravityGemini, "Antigravity · Gemini"),
            ("claude-opus-5-5-high", TokenProvider.AntigravityClaude, "Antigravity · Claude"),
            ("gpt-5.4", TokenProvider.AntigravityGpt, "Antigravity · GPT"),
            ("openai-o4", TokenProvider.AntigravityGpt, "Antigravity · GPT"),
            ("o3-mini", TokenProvider.AntigravityGpt, "Antigravity · GPT"),
            ("unknown-model", TokenProvider.AntigravityOther, "Antigravity · 기타"),
            ("", TokenProvider.AntigravityOther, "Antigravity · 기타"),
        };
        foreach (var (model, expectedProvider, expectedLabel) in cases)
        {
            var provider = TokenProviders.ForAntigravityModel(model);
            Assert.Equal(expectedProvider, provider);
            Assert.Equal(expectedLabel, TokenProviders.Label(provider));
        }
    }

    [Theory]
    [InlineData("gemini-4-neon-high", "gemini-4-neon")]
    [InlineData("gemini-4-neon-medium", "gemini-4-neon")]
    [InlineData("gemini-4-hydrogen-xhigh", "gemini-4-hydrogen")]
    [InlineData("claude-opus-5-5-high", "claude-opus-5-5")]
    [InlineData("claude-sonnet-5-5-low", "claude-sonnet-5-5")]
    [InlineData("gemini-pro-orchestrator-neon", "gemini-pro-orchestrator-neon")]
    [InlineData("gpt-5.4", "gpt-5.4")]
    [InlineData("high", "high")]
    [InlineData("", "")]
    public void AntigravityModelNameDropsEffortSuffix(string model, string expected) =>
        Assert.Equal(expected, TokenProviders.AntigravityModelName(model));

    static string AntigravityStep(int stepIndex, string model, int input, int cacheRead, int output,
        int cacheWrite = 0, string date = "2026-11-23T01:00:00Z") =>
        JsonSerializer.Serialize(new
        {
            step_index = stepIndex,
            source = "MODEL",
            type = "PLANNER_RESPONSE",
            status = "DONE",
            created_at = date,
            model,
            input_tokens = input,
            cache_read_tokens = cacheRead,
            cache_write_tokens = cacheWrite,
            output_tokens = output,
            thinking = "private-conversation-body"
        });

    static string AntigravityUser(int stepIndex, string content, string date = "2026-11-23T01:00:00Z") =>
        JsonSerializer.Serialize(new
        {
            step_index = stepIndex,
            source = "USER_EXPLICIT",
            type = "USER_INPUT",
            status = "DONE",
            created_at = date,
            content
        });

    static string Context(string model) => JsonSerializer.Serialize(new { type = "turn_context", payload = new { model } });

    static string Meta(string id, string? forked_from_id = null) =>
        JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, forked_from_id, timestamp = "2026-11-23T01:00:00Z" } });

    static string Count(int input, int read, int write, int output, int? lastInput = null, int? lastOutput = null,
        string date = "2026-11-23T01:00:00Z") =>
        JsonSerializer.Serialize(new
        {
            type = "event_msg",
            timestamp = date,
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = Usage(input, read, write, output),
                    last_token_usage = lastInput.HasValue ? Usage(lastInput.Value, read, write, lastOutput!.Value) : null
                }
            }
        });

    static object Usage(int input, int read, int write, int output) =>
        new { input_tokens = input, cached_input_tokens = read, cache_write_input_tokens = write, output_tokens = output, reasoning_output_tokens = output / 2 };

    static string ClaudeEntry(string id, string requestId, int output, bool sidechain = false, string date = "2026-11-23T01:00:00Z") =>
        JsonSerializer.Serialize(new
        {
            type = "assistant",
            timestamp = date,
            isSidechain = sidechain,
            requestId,
            sessionId = "session",
            message = new
            {
                id,
                model = "claude",
                content = "private-conversation-body",
                usage = new { input_tokens = 5, output_tokens = output, cache_read_input_tokens = 40, cache_creation_input_tokens = 30 }
            }
        });

    static string Create(string root, string folder, string file) =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, file);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
