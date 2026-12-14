using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using ZstdSharp;

namespace AIUsageMonitor.Core.Tokens;

/// <summary>Indexes only token metadata. All file access is synchronous and belongs on a worker thread.</summary>
/// <param name="antigravityBrainRoots">
/// Antigravity 대화 폴더 목록(예: %USERPROFILE%\.gemini\antigravity-cli\brain). 각 대화의
/// &lt;대화 ID&gt;\.system_generated\logs\transcript.jsonl만 읽는다.
/// </param>
/// <param name="orcaSessionsRoot">Orca의 agy-sessions 폴더. 새 세션이 생길 수 있어 갱신할 때마다 확인한다.</param>
internal sealed class TokenLogIndex(string cachePath, string codexHome, string claudeHome, TimeZoneInfo timeZone,
    IReadOnlyList<string>? antigravityBrainRoots = null, string? orcaSessionsRoot = null)
{
    const int Version = 4;
    const int BufferSize = 128 * 1024;
    const int MaxLineLength = 32 * 1024 * 1024;
    static readonly JsonSerializerOptions CacheOptions = new() { IgnoreReadOnlyProperties = true };
    static readonly EnumerationOptions Discovery = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    readonly object _gate = new();
    IndexData? _index;

    public TokenStatisticsData Refresh(CancellationToken cancellationToken = default)
    {
        lock (_gate) return RefreshCore(cancellationToken);
    }

    TokenStatisticsData RefreshCore(CancellationToken token)
    {
        var current = _index ??= Load();
        var next = new IndexData();
        var readFailures = 0;
        var codexNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (root, provider, enumerate) in Sources())
        {
            var rootKey = TokenLogParsers.Key(Path.GetFullPath(root).ToUpperInvariant());
            FileInfo[] discovered;
            try
            {
                discovered = enumerate().ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A missing optional installation is normal. A previously indexed root going offline is not.
                var cached = current.Files.Where(pair => pair.Value.RootKey == rootKey).ToArray();
                if (cached.Length != 0 || ex is not (DirectoryNotFoundException or FileNotFoundException))
                    readFailures++;
                foreach (var (key, old) in cached)
                    if (old.Provider != TokenProvider.Codex || codexNames.Add(old.LogKey))
                        next.Files.TryAdd(key, old);
                continue;
            }

            foreach (var file in discovered)
            {
                token.ThrowIfCancellationRequested();
                var key = TokenLogParsers.Key(file.FullName.ToUpperInvariant());
                if (next.Files.ContainsKey(key)) continue;
                var logKey = provider switch
                {
                    TokenProvider.Codex => TokenLogParsers.Key((file.Name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                        ? file.Name[..^4] : file.Name).ToUpperInvariant()),
                    TokenProvider.Antigravity => TokenLogParsers.Key(file.Directory!.Parent!.Parent!.Name.ToUpperInvariant()),
                    _ => key
                };
                if (provider == TokenProvider.Codex && !codexNames.Add(logKey)) continue;
                current.Files.TryGetValue(key, out var previous);
                try
                {
                    next.Files.Add(key, Scan(file, provider, previous, rootKey, logKey, token));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
                {
                    readFailures++;
                    if (previous is not null) next.Files.Add(key, previous);
                }
            }
        }

        token.ThrowIfCancellationRequested();
        if (current.Files.Count != next.Files.Count ||
            next.Files.Any(pair => !current.Files.TryGetValue(pair.Key, out var old) || !ReferenceEquals(old, pair.Value)))
        {
            JsonStore.WriteAtomic(cachePath, JsonSerializer.Serialize(next, CacheOptions));
        }
        _index = next;
        return Summarize(next.Files.Values, readFailures, token);
    }

    IndexData Load()
    {
        try
        {
            using var stream = File.OpenRead(cachePath);
            var cache = JsonSerializer.Deserialize<IndexData>(stream, CacheOptions);
            if (cache is { Schema: Version, Files: not null } &&
                cache.Files.Values.All(file => file is { Entries: not null, Codex: { Responses: not null, Compactions: not null } }))
                return cache;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new IndexData();
    }

    IEnumerable<(string Root, TokenProvider Provider, Func<IEnumerable<FileInfo>> Enumerate)> Sources()
    {
        // Prefer live Codex sessions over archives and plain files over compressed copies.
        foreach (var root in new[] { Path.Combine(codexHome, "sessions"), Path.Combine(codexHome, "archived_sessions") })
            yield return (root, TokenProvider.Codex, () => FindFiles(root, "rollout-*.jsonl")
                .Concat(FindFiles(root, "rollout-*.jsonl.zst")));

        var projects = Path.Combine(claudeHome, "projects");
        yield return (projects, TokenProvider.ClaudeCode, () => FindFiles(projects, "*.jsonl"));
        foreach (var root in antigravityBrainRoots ?? [])
            yield return (root, TokenProvider.Antigravity, () => Transcripts(new DirectoryInfo(root)));
        if (!string.IsNullOrEmpty(orcaSessionsRoot))
            yield return (orcaSessionsRoot, TokenProvider.Antigravity, () =>
                Subdirectories(new DirectoryInfo(orcaSessionsRoot))
                    .SelectMany(session => session.EnumerateDirectories("brain", Shallow))
                    .SelectMany(Transcripts));
    }

    static IEnumerable<DirectoryInfo> Subdirectories(DirectoryInfo directory) =>
        File.GetAttributes(directory.FullName).HasFlag(FileAttributes.ReparsePoint)
            ? [] : directory.EnumerateDirectories("*", Shallow);

    // Inspect only the expected paths, never scratch workspaces or linked directories.
    static IEnumerable<FileInfo> Transcripts(DirectoryInfo brain) =>
        Subdirectories(brain)
            .SelectMany(folder => folder.EnumerateDirectories(".system_generated", Shallow))
            .SelectMany(system => system.EnumerateDirectories("logs", Shallow))
            .SelectMany(logs => logs.EnumerateFiles("transcript.jsonl", Shallow));

    static readonly EnumerationOptions Shallow = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    static IEnumerable<FileInfo> FindFiles(string root, string pattern)
    {
        var directory = new DirectoryInfo(root);
        return !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)
            ? directory.EnumerateFiles(pattern, Discovery) : [];
    }

    static FileState Scan(FileInfo file, TokenProvider provider, FileState? previous, string rootKey, string logKey, CancellationToken token)
    {
        var created = file.CreationTimeUtc.Ticks;
        var modified = file.LastWriteTimeUtc.Ticks;
        var length = file.Length;
        if (previous is not null && previous.Created == created && previous.Modified == modified && previous.Length == length)
            return previous;

        var compressed = file.Extension.Equals(".zst", StringComparison.OrdinalIgnoreCase);
        using var source = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var resume = !compressed && previous is { Offset: > 0 } && previous.Created == created &&
            length > previous.Length && ReadSignature(source, previous.Offset) == previous.Signature;
        var state = resume
            ? previous! with { Entries = new(previous!.Entries), Codex = previous.Codex.Copy() }
            : new FileState { Provider = provider, RootKey = rootKey, LogKey = logKey };
        state = state with { Created = created, Modified = modified, Length = length };
        source.Position = state.Offset;
        if (compressed)
        {
            using var decoded = new DecompressionStream(source, checkEndOfStream: true, leaveOpen: true);
            ScanLines(decoded, long.MaxValue, state, file, sealedFile: true, token);
        }
        else
        {
            ScanLines(source, length - state.Offset, state, file, sealedFile: false, token);
            state.Signature = ReadSignature(source, state.Offset);
        }
        return state;
    }

    static string ReadSignature(FileStream source, long end)
    {
        Span<byte> signature = stackalloc byte[(int)Math.Min(end, 4096)];
        source.Position = end - signature.Length;
        source.ReadExactly(signature);
        return Convert.ToHexString(SHA256.HashData(signature).AsSpan(0, 16));
    }

    static void ScanLines(Stream source, long remaining, FileState state, FileInfo file, bool sealedFile, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var line = new ArrayBufferWriter<byte>(BufferSize);
        var dropping = false;
        var bytesRead = state.Offset;
        var session = Path.GetFileNameWithoutExtension(file.Name);
        // Antigravity 기록 파일명은 항상 transcript.jsonl이므로 대화 ID(폴더 이름)를 쓴다.
        if (state.Provider == TokenProvider.Antigravity) session = file.Directory?.Parent?.Parent?.Name ?? session;
        try
        {
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                var count = source.Read(buffer, 0, (int)Math.Min(BufferSize, remaining));
                if (count == 0) break;
                remaining -= count;
                var chunk = buffer.AsMemory(0, count);
                while (!chunk.IsEmpty)
                {
                    var newline = chunk.Span.IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        Append(chunk.Span);
                        bytesRead += chunk.Length;
                        break;
                    }

                    if (line.WrittenCount == 0 && !dropping)
                        Parse(chunk[..newline]);
                    else
                    {
                        Append(chunk.Span[..newline]);
                        if (dropping) state.Skipped++;
                        else Parse(line.WrittenMemory);
                    }
                    line.ResetWrittenCount();
                    dropping = false;
                    bytesRead += newline + 1;
                    state.Offset = bytesRead;
                    chunk = chunk[(newline + 1)..];
                }
            }

            if (line.WrittenCount > 0 && !dropping) Parse(line.WrittenMemory, tail: !sealedFile);
            if (sealedFile && dropping) state.Skipped++;
            if (!sealedFile && remaining > 0) throw new EndOfStreamException();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        void Append(ReadOnlySpan<byte> part)
        {
            if (dropping) return;
            if (line.WrittenCount + part.Length > MaxLineLength)
            {
                dropping = true;
                line.ResetWrittenCount();
                return;
            }
            line.Write(part);
        }

        void Parse(ReadOnlyMemory<byte> bytes, bool tail = false)
        {
            if (!TokenLogParsers.MightContainUsage(state.Provider, bytes.Span)) return;
            // The first line may contain a UTF-8 byte order mark.
            if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            try
            {
                using var json = JsonDocument.Parse(bytes);
                // A valid record without LF is provisional. Rebuild on the next edit to avoid replay.
                if (tail)
                {
                    state.Offset = 0;
                    tail = false;
                }
                if (state.Provider == TokenProvider.Codex)
                    TokenLogParsers.ReadCodex(json.RootElement, state.Codex, state.Entries);
                else if (state.Provider == TokenProvider.Antigravity)
                    TokenLogParsers.ReadAntigravity(json.RootElement, session, state.Entries);
                else
                    TokenLogParsers.ReadClaude(json.RootElement, session, state.Entries);
            }
            catch (JsonException) when (tail) { /* Still being written. Retry from the last newline. */ }
            catch (JsonException) { state.Skipped++; }
        }
    }

    TokenStatisticsData Summarize(ICollection<FileState> files, int readFailures, CancellationToken token)
    {
        var totals = new Dictionary<(DateOnly Date, TokenProvider Provider, string Model), TokenCounts>();
        var codexResponses = new HashSet<string>(StringComparer.Ordinal);
        var codex = files.Where(file => file.Provider == TokenProvider.Codex).ToArray();
        var bySession = new Dictionary<string, FileState>(StringComparer.Ordinal);
        foreach (var file in codex)
            if (file.Codex.SessionKey is { } session) bySession.TryAdd(session, file);
        foreach (var file in codex)
        {
            var parent = file.Codex.ParentKey is { } parentKey ? bySession.GetValueOrDefault(parentKey) : null;
            foreach (var entry in TokenLogParsers.DistinctCodex(file.Codex, file.Entries, parent?.Entries))
            {
                if (entry.Key is null || codexResponses.Add(entry.Key)) Add(TokenProvider.Codex, entry);
            }
        }

        var claude = files.Where(file => file.Provider == TokenProvider.ClaudeCode).SelectMany(file => file.Entries);
        foreach (var entry in TokenLogParsers.DistinctClaude(claude)) Add(TokenProvider.ClaudeCode, entry);

        var conversations = files.Where(file => file.Provider == TokenProvider.Antigravity)
            .GroupBy(file => file.LogKey, file => file.Entries);
        foreach (var copies in conversations)
            foreach (var entry in TokenLogParsers.DistinctAntigravity(copies))
                Add(TokenProviders.ForAntigravityModel(entry.Model), entry, TokenProviders.AntigravityModelName(entry.Model));

        return new TokenStatisticsData(totals.Select(pair =>
            new TokenDay(pair.Key.Date, pair.Key.Provider, pair.Key.Model, pair.Value)).ToArray(),
            files.Select(file => file.LogKey).Distinct().Count(), readFailures, files.Sum(file => file.Skipped));

        void Add(TokenProvider provider, TokenUsage usage, string? model = null)
        {
            token.ThrowIfCancellationRequested();
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(usage.Time, timeZone).DateTime);
            var key = (day, provider, model ?? usage.Model);
            totals[key] = totals.GetValueOrDefault(key) + usage.Tokens;
        }
    }

    sealed class IndexData
    {
        public int Schema { get; init; } = Version;
        public Dictionary<string, FileState> Files { get; init; } = new(StringComparer.Ordinal);
    }

    sealed record FileState
    {
        public TokenProvider Provider { get; init; }
        public required string RootKey { get; init; }
        public required string LogKey { get; init; }
        public long Created { get; init; }
        public long Modified { get; init; }
        public long Length { get; init; }
        public long Offset { get; set; }
        public string Signature { get; set; } = "";
        public int Skipped { get; set; }
        public List<TokenUsage> Entries { get; init; } = [];
        public TokenLogParsers.CodexState Codex { get; init; } = new();
    }
}
