using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>One model call's token counts. <see cref="OutputTokens"/> includes <see cref="ReasoningTokens"/>.</summary>
public sealed record AntigravityTokenRecord(
    DateTimeOffset Timestamp,
    string Model,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens);

/// <summary>
/// Reads per-call token usage from Antigravity's per-conversation SQLite stores
/// (<c>conversations\*.db</c>) for the desktop app, the agy CLI and T3 Code's agy profile.
/// Only metadata blobs are decoded; prompts and responses are never read.
/// </summary>
public sealed class AntigravityConversationReader
{
    private readonly ILogger<AntigravityConversationReader> _logger;
    private readonly IReadOnlyList<string>? _roots;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CachedDatabase> _cache = new(StringComparer.OrdinalIgnoreCase);

    public AntigravityConversationReader(ILogger<AntigravityConversationReader> logger)
    {
        _logger = logger;
    }

    internal AntigravityConversationReader(ILogger<AntigravityConversationReader> logger, IReadOnlyList<string> roots)
    {
        _logger = logger;
        _roots = roots;
    }

    public async Task<IReadOnlyList<AntigravityTokenRecord>> ReadAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Read(since, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static IEnumerable<string> DefaultRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var gemini = Path.Combine(home, ".gemini");
        var t3 = Path.Combine(home, ".t3", "userdata", "providers", "antigravity");

        foreach (var appData in SafeDirectories(gemini))
        {
            yield return Path.Combine(appData, "conversations");
        }

        foreach (var profile in SafeDirectories(t3))
        {
            foreach (var appData in SafeDirectories(profile))
            {
                yield return Path.Combine(appData, "conversations");
            }
        }
    }

    private List<AntigravityTokenRecord> Read(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var databases = new List<DatabaseUsage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in _roots ?? DefaultRoots())
        {
            foreach (var path in SafeDatabaseFiles(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(path);
                if (!seen.Add(full))
                {
                    continue;
                }

                if (ReadCached(full, since) is { } usage)
                {
                    databases.Add(usage);
                }
            }
        }

        foreach (var stale in _cache.Keys.Where(key => !seen.Contains(key)).ToList())
        {
            _cache.Remove(stale);
        }

        return Resolve(databases, since);
    }

    private DatabaseUsage? ReadCached(string path, DateTimeOffset since)
    {
        var db = new FileInfo(path);
        var wal = new FileInfo(path + "-wal");
        var lastWrite = wal.Exists && wal.LastWriteTimeUtc > db.LastWriteTimeUtc ? wal.LastWriteTimeUtc : db.LastWriteTimeUtc;
        if (lastWrite < since.UtcDateTime)
        {
            return null;
        }

        var fingerprint = $"{db.Length}:{db.LastWriteTimeUtc.Ticks}/{(wal.Exists ? $"{wal.Length}:{wal.LastWriteTimeUtc.Ticks}" : "-")}";
        if (_cache.TryGetValue(path, out var cached) && cached.Fingerprint == fingerprint)
        {
            return cached.Usage;
        }

        try
        {
            var usage = ReadDatabase(path, new DateTimeOffset(lastWrite, TimeSpan.Zero));
            _cache[path] = new CachedDatabase(fingerprint, usage);
            return usage;
        }
        catch (Exception ex) when (ex is SqliteException or FormatException or IOException or InvalidCastException)
        {
            _logger.LogDebug(ex, "Skipping unreadable Antigravity conversation store {Path}", path);
            return cached?.Usage;
        }
    }

    /// <summary>Decodes one conversation store, or returns null when it is not one (e.g. conversation_summaries.db).</summary>
    internal static DatabaseUsage? ReadDatabase(string path, DateTimeOffset fallbackTimestamp)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table'"))
        {
            tables.Add(row.GetString(0));
        }

        var hasGenerations = tables.Contains("gen_metadata");
        var hasSteps = tables.Contains("steps");
        if (!hasGenerations && !hasSteps)
        {
            return null;
        }

        DateTimeOffset? trajectoryTimestamp = null;
        if (tables.Contains("trajectory_metadata_blob"))
        {
            foreach (var row in Query(connection, "SELECT data FROM trajectory_metadata_blob WHERE data IS NOT NULL"))
            {
                try
                {
                    trajectoryTimestamp ??= ProtoFields.Parse(Blob(row, 0)).Nested(2).Timestamp();
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    // A corrupt start time falls back to the store's write time.
                }
            }
        }

        var generations = hasGenerations
            ? ReadEntries(connection, "SELECT idx, data FROM gen_metadata WHERE data IS NOT NULL ORDER BY idx", step: false)
            : [];
        var steps = hasSteps
            ? ReadEntries(connection, "SELECT idx, metadata FROM steps WHERE metadata IS NOT NULL ORDER BY idx", step: true)
            : [];

        var models = new Dictionary<long, string?>();
        foreach (var (_, entry) in steps.Concat(generations))
        {
            if (entry.ModelId > 0 && AntigravityModels.IsConcrete(entry.Model))
            {
                RememberModel(models, entry.ModelId, entry.Model);
            }
        }

        var source = Path.GetFileNameWithoutExtension(path);
        var generationsByIdx = generations.GroupBy(g => g.Idx).ToDictionary(g => g.Key, g => g.First().Entry);
        var candidates = new List<UsageCandidate>();
        AddCandidates(candidates, steps, generationsByIdx, $"{source}:step", trajectoryTimestamp, fallbackTimestamp);
        AddCandidates(candidates, generations, null, $"{source}:generation", trajectoryTimestamp, fallbackTimestamp);

        return new DatabaseUsage(candidates, models);
    }

    private static void AddCandidates(
        List<UsageCandidate> candidates,
        List<(long Idx, Metadata Entry)> entries,
        Dictionary<long, Metadata>? generationsByIdx,
        string sourceKey,
        DateTimeOffset? trajectoryTimestamp,
        DateTimeOffset fallbackTimestamp)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            var (idx, entry) = entries[index];
            for (var usageIndex = 0; usageIndex < entry.Usages.Count; usageIndex++)
            {
                var usage = entry.Usages[usageIndex];
                var output = Math.Max(usage.Number(3), usage.Number(9) + usage.Number(10));
                var input = usage.Number(2);
                var cached = usage.Number(5);
                var cacheWrite = usage.Number(4);
                if (input + cached + cacheWrite + output == 0)
                {
                    continue;
                }

                // A retry can use a different model than the generation or step that holds it.
                var modelId = usage.Number(1) is > 0 and var id ? id : entry.ModelId;
                bool Matches(Metadata metadata) => modelId == 0 || metadata.ModelId == modelId;
                var model = Matches(entry) && entry.Model.Length > 0
                    ? entry.Model
                    : generationsByIdx?.GetValueOrDefault(idx) is { } generation && Matches(generation)
                        ? generation.Model
                        : string.Empty;

                var keys = new[] { 11, 12, 7 }
                    .Select(field => (Field: field, Id: usage.Text(field)))
                    .Where(key => key.Id.Length > 0)
                    .Select(key => $"{key.Field}:{key.Id}")
                    .ToArray();

                var (timestamp, timestampQuality) = entry.Timestamp is { } own
                    ? (own, 2)
                    : trajectoryTimestamp is { } trajectory
                        ? (trajectory, 1)
                        : (fallbackTimestamp, 0);

                candidates.Add(new UsageCandidate
                {
                    Model = model,
                    ModelId = modelId,
                    Keys = keys.Length > 0 ? keys : [$"{sourceKey}:{index}:{usageIndex}"],
                    Timestamp = timestamp,
                    TimestampQuality = timestampQuality,
                    InputTokens = input,
                    CachedInputTokens = cached,
                    CacheWriteTokens = cacheWrite,
                    OutputTokens = output,
                    ReasoningTokens = Math.Min(output, usage.Number(9))
                });
            }
        }
    }

    /// <summary>
    /// Names each record and merges the copies that steps, generations and other conversation
    /// stores keep of the same call (matched on any shared usage ID).
    /// </summary>
    internal static List<AntigravityTokenRecord> Resolve(IReadOnlyList<DatabaseUsage> databases, DateTimeOffset since)
    {
        var learned = new Dictionary<long, string?>();
        foreach (var database in databases)
        {
            foreach (var (id, model) in database.Models)
            {
                RememberModel(learned, id, model);
            }
        }

        var groups = new List<UsageCandidate>();
        var parents = new List<int>();
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);

        int Find(int index)
        {
            while (parents[index] != index)
            {
                parents[index] = parents[parents[index]];
                index = parents[index];
            }

            return index;
        }

        foreach (var database in databases)
        {
            foreach (var candidate in database.Candidates)
            {
                var named = Name(candidate, learned);
                var index = groups.Count;
                groups.Add(named);
                parents.Add(index);

                foreach (var key in named.Keys)
                {
                    if (byKey.TryGetValue(key, out var existing))
                    {
                        var (target, source) = (Find(existing), Find(index));
                        if (target != source)
                        {
                            groups[target] = Merge(groups[target], groups[source]);
                            parents[source] = target;
                        }
                    }
                    else
                    {
                        byKey[key] = index;
                    }
                }
            }
        }

        var records = new List<AntigravityTokenRecord>();
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (parents[i] != i || group.Timestamp < since)
            {
                continue;
            }

            records.Add(new AntigravityTokenRecord(
                group.Timestamp,
                group.Model,
                group.InputTokens,
                group.CachedInputTokens,
                group.CacheWriteTokens,
                group.OutputTokens,
                group.ReasoningTokens));
        }

        return records;
    }

    private static UsageCandidate Name(UsageCandidate candidate, Dictionary<long, string?> learned)
    {
        if (AntigravityModels.IsConcrete(candidate.Model))
        {
            return candidate with { ModelQuality = 4 };
        }

        var hasLearned = learned.TryGetValue(candidate.ModelId, out var learnedName);
        if (learnedName is not null)
        {
            return candidate with { Model = learnedName, ModelQuality = 3 };
        }

        // A learned conflict (null) means the ID is reused for different models; don't guess.
        if (!hasLearned && AntigravityModels.FromId(candidate.ModelId) is { } known)
        {
            return candidate with { Model = known, ModelQuality = 2 };
        }

        if (candidate.Model.Length > 0)
        {
            return candidate with { ModelQuality = 1 };
        }

        return candidate with
        {
            Model = candidate.ModelId > 0 ? $"antigravity-model-{candidate.ModelId}" : "antigravity-unknown",
            ModelQuality = 0
        };
    }

    private static UsageCandidate Merge(UsageCandidate target, UsageCandidate source)
    {
        var bestModel = source.ModelQuality > target.ModelQuality ? source : target;
        var bestTime = source.TimestampQuality > target.TimestampQuality
            || (source.TimestampQuality == target.TimestampQuality && source.Timestamp < target.Timestamp)
                ? source
                : target;

        return target with
        {
            Model = bestModel.Model,
            ModelQuality = bestModel.ModelQuality,
            Timestamp = bestTime.Timestamp,
            TimestampQuality = bestTime.TimestampQuality,
            InputTokens = Math.Max(target.InputTokens, source.InputTokens),
            CachedInputTokens = Math.Max(target.CachedInputTokens, source.CachedInputTokens),
            CacheWriteTokens = Math.Max(target.CacheWriteTokens, source.CacheWriteTokens),
            OutputTokens = Math.Max(target.OutputTokens, source.OutputTokens),
            ReasoningTokens = Math.Max(target.ReasoningTokens, source.ReasoningTokens)
        };
    }

    private static void RememberModel(Dictionary<long, string?> models, long id, string? model)
    {
        if (!models.TryGetValue(id, out var previous))
        {
            models[id] = model;
        }
        else if (previous != model
            && (previous is null || model is null || AntigravityModels.RateModel(previous) != AntigravityModels.RateModel(model)))
        {
            models[id] = null;
        }
    }

    private static IEnumerable<SqliteDataReader> Query(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return reader;
        }
    }

    private static byte[] Blob(SqliteDataReader row, int ordinal) => row.GetFieldValue<byte[]>(ordinal);

    private static List<(long Idx, Metadata Entry)> ReadEntries(SqliteConnection connection, string sql, bool step)
    {
        var entries = new List<(long Idx, Metadata Entry)>();
        foreach (var row in Query(connection, sql))
        {
            if (Metadata.TryParse(Blob(row, 1), step) is { } entry)
            {
                entries.Add((row.GetInt64(0), entry));
            }
        }

        return entries;
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeDatabaseFiles(string root)
    {
        try
        {
            return Directory.Exists(root)
                ? Directory.GetFiles(root, "*.db", SearchOption.AllDirectories)
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private sealed record CachedDatabase(string Fingerprint, DatabaseUsage? Usage);

    internal sealed record DatabaseUsage(IReadOnlyList<UsageCandidate> Candidates, IReadOnlyDictionary<long, string?> Models);

    internal sealed record UsageCandidate
    {
        public required string Model { get; init; }
        public required long ModelId { get; init; }
        public required IReadOnlyList<string> Keys { get; init; }
        public required DateTimeOffset Timestamp { get; init; }
        public required int TimestampQuality { get; init; }
        public int ModelQuality { get; init; }
        public long InputTokens { get; init; }
        public long CachedInputTokens { get; init; }
        public long CacheWriteTokens { get; init; }
        public long OutputTokens { get; init; }
        public long ReasoningTokens { get; init; }
    }

    /// <summary>
    /// Field layout of a step's metadata (step = true) or a generation's metadata. Field numbers
    /// follow T3 Code's reader, cross-checked against agy 1.5.20 stores.
    /// </summary>
    private sealed record Metadata(string Model, long ModelId, DateTimeOffset? Timestamp, IReadOnlyList<ProtoFields> Usages)
    {
        /// <summary>Decodes one row, or returns null when it is malformed or not a model call.</summary>
        public static Metadata? TryParse(byte[] blob, bool step)
        {
            try
            {
                return Parse(blob, step);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        private static Metadata? Parse(byte[] blob, bool step)
        {
            var root = ProtoFields.Parse(blob);
            if (!step && root.Bytes(1) is null)
            {
                return null;
            }

            var data = step ? root : root.Nested(1);
            var model = step ? data.Nested(24) : data;

            var usages = new List<ProtoFields>();
            var primary = data.Bytes(step ? 9 : 4);
            if (primary is { } primaryUsage)
            {
                usages.Add(ProtoFields.Parse(primaryUsage));
            }

            foreach (var retry in data.AllBytes(step ? 28 : 17))
            {
                // The retry list repeats the primary usage; without a usage ID it would count twice.
                if (ProtoFields.Parse(retry).Bytes(2) is { } retryUsage
                    && !(primary is { } first && first.Span.SequenceEqual(retryUsage.Span)))
                {
                    usages.Add(ProtoFields.Parse(retryUsage));
                }
            }

            var names = new[]
            {
                AntigravityModels.Normalize(model.Text(step ? 12 : 19)),
                AntigravityModels.Normalize(model.Text(step ? 8 : 21))
            };
            var name = names.FirstOrDefault(AntigravityModels.IsConcrete)
                ?? names.FirstOrDefault(n => n.Length > 0 && !n.StartsWith("model_", StringComparison.Ordinal) && !n.StartsWith("model-", StringComparison.Ordinal))
                ?? string.Empty;

            var modelId = model.Number(step ? 1 : 3);
            if (modelId == 0 && usages.Count > 0)
            {
                modelId = usages[0].Number(1);
            }

            var timestamp = step
                ? data.Nested(8).Timestamp() ?? data.Nested(1).Timestamp()
                : data.Nested(9).Nested(4).Timestamp();

            return new Metadata(name, modelId, timestamp, usages);
        }
    }
}
