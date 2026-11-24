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
    TokenLogIndex Open(TimeZoneInfo? zone = null) => new(IndexPath, Codex, Claude, zone ?? TimeZoneInfo.Utc);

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
