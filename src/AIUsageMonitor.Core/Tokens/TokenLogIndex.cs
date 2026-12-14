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
    const int Version = 3;
    const int BufferSize = 128 * 1024;
    const int MaxLineLength = 32 * 1024 * 1024;
    static readonly JsonSerializerOptions CacheOptions = new() { IgnoreReadOnlyProperties = true };
    static readonly EnumerationOptions Discovery = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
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
        foreach (var (file, provider) in Discover())
        {
            token.ThrowIfCancellationRequested();
            var key = TokenLogParsers.Key(file.FullName.ToUpperInvariant());
            current.Files.TryGetValue(key, out var previous);
            try
            {
                next.Files.Add(key, Scan(file, provider, previous, token));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
            {
                readFailures++;
                if (previous is not null) next.Files.Add(key, previous);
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

    IEnumerable<(FileInfo File, TokenProvider Provider)> Discover()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Path.Combine(codexHome, "sessions"), Path.Combine(codexHome, "archived_sessions") })
        {
            // A live copy wins over an archive. Within the same root the plain file wins.
            foreach (var pattern in new[] { "rollout-*.jsonl", "rollout-*.jsonl.zst" })
            {
                foreach (var file in FindFiles(root, pattern))
                {
                    var name = file.Name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? file.Name[..^4] : file.Name;
                    if (seen.Add(name)) yield return (file, TokenProvider.Codex);
                }
            }
        }

        foreach (var file in FindFiles(Path.Combine(claudeHome, "projects"), "*.jsonl"))
            yield return (file, TokenProvider.ClaudeCode);

        // Antigravity: 대화 폴더 바로 아래만 본다. 작업 폴더(scratch 등)는 재귀 탐색하지 않는다.
        var conversations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = antigravityBrainRoots ?? [];
        var orcaBrains = Subdirectories(orcaSessionsRoot).Select(dir => Path.Combine(dir.FullName, "brain"));
        foreach (var root in roots.Concat(orcaBrains))
        {
            foreach (var folder in Subdirectories(root))
            {
                var transcript = new FileInfo(Path.Combine(folder.FullName, ".system_generated", "logs", "transcript.jsonl"));
                if (transcript.Exists && !transcript.Attributes.HasFlag(FileAttributes.ReparsePoint) && conversations.Add(folder.Name))
                    yield return (transcript, TokenProvider.Antigravity);
            }
        }
    }

    static DirectoryInfo[] Subdirectories(string? root)
    {
        if (string.IsNullOrEmpty(root)) return [];
        try
        {
            var directory = new DirectoryInfo(root);
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
            return directory.EnumerateDirectories("*", Shallow).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    static readonly EnumerationOptions Shallow = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    static IEnumerable<FileInfo> FindFiles(string root, string pattern)
    {
        var directory = new DirectoryInfo(root);
        return directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? directory.EnumerateFiles(pattern, Discovery) : [];
    }

    static FileState Scan(FileInfo file, TokenProvider provider, FileState? previous, CancellationToken token)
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
            : new FileState { Provider = provider };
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

            if (sealedFile && line.WrittenCount > 0 && !dropping) Parse(line.WrittenMemory);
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

        void Parse(ReadOnlyMemory<byte> bytes)
        {
            if (!TokenLogParsers.MightContainUsage(state.Provider, bytes.Span)) return;
            // The first line may contain a UTF-8 byte order mark.
            if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            try
            {
                using var json = JsonDocument.Parse(bytes);
                if (state.Provider == TokenProvider.Codex)
                    TokenLogParsers.ReadCodex(json.RootElement, state.Codex, state.Entries);
                else if (state.Provider == TokenProvider.Antigravity)
                    TokenLogParsers.ReadAntigravity(json.RootElement, session, state.Entries);
                else
                    TokenLogParsers.ReadClaude(json.RootElement, session, state.Entries);
            }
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

        var antigravity = files.Where(file => file.Provider == TokenProvider.Antigravity).SelectMany(file => file.Entries);
        foreach (var entry in TokenLogParsers.DistinctAntigravity(antigravity))
            Add(TokenProviders.ForAntigravityModel(entry.Model), entry, TokenProviders.AntigravityModelName(entry.Model));

        return new TokenStatisticsData(totals.Select(pair =>
            new TokenDay(pair.Key.Date, pair.Key.Provider, pair.Key.Model, pair.Value)).ToArray(),
            files.Count, readFailures, files.Sum(file => file.Skipped));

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
