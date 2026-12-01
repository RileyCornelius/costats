using System.Text;
using costats.Infrastructure.Providers.Antigravity;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace costats.Tests.Providers;

public sealed class AntigravityConversationReaderTests : IDisposable
{
    private static readonly DateTimeOffset StepTime = DateTimeOffset.Parse("2026-11-29T18:00:00Z");
    private static readonly DateTimeOffset TrajectoryTime = DateTimeOffset.Parse("2026-11-29T17:00:00Z");
    private static readonly DateTimeOffset Since = DateTimeOffset.Parse("2026-11-01T00:00:00Z");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "costats-agy-" + Guid.NewGuid().ToString("N"));

    public AntigravityConversationReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Step_and_generation_copies_of_a_call_merge_into_one_record()
    {
        CreateStore("a.db",
            steps: [Step(StepTime, modelId: 1532, name: "gemini-4-neon-high",
                Usage(1532, input: 100, output: 50, cached: 1000, thinking: 20, response: 30, key: "call-1"))],
            generations: [Generation(modelId: 1532, name: "",
                Usage(1532, input: 120, output: 50, cached: 1000, key: "call-1"))]);

        var records = await ReadAsync();

        var record = Assert.Single(records);
        Assert.Equal(StepTime, record.Timestamp);
        Assert.Equal("gemini-4-neon-high", record.Model);
        Assert.Equal(120, record.InputTokens);
        Assert.Equal(1000, record.CachedInputTokens);
        Assert.Equal(50, record.OutputTokens);
        Assert.Equal(20, record.ReasoningTokens);
    }

    [Fact]
    public async Task Calls_shared_across_stores_count_once()
    {
        var step = Step(StepTime, modelId: 1532, name: "gemini-4-neon", Usage(1532, input: 10, output: 5, key: "shared"));
        CreateStore("parent.db", steps: [step]);
        CreateStore(Path.Combine("sub", "child.db"), steps: [step]);

        var records = await ReadAsync();

        Assert.Single(records);
    }

    [Fact]
    public async Task Role_names_fall_back_to_the_known_model_id()
    {
        CreateStore("a.db", steps: [Step(StepTime, modelId: 1669, name: "gemini-flash-worker-agy",
            Usage(1669, input: 10, output: 5, key: "k"))]);

        var record = Assert.Single(await ReadAsync());

        Assert.Equal("gemini-4-hydrogen-orchestrator", record.Model);
        Assert.Equal("gemini-4-hydrogen", AntigravityModels.RateModel(record.Model));
    }

    [Fact]
    public async Task Unnamed_ids_take_the_name_another_record_gives_them()
    {
        CreateStore("a.db", steps: [Step(StepTime, modelId: 1438, name: "gemini-4-carbon-high", Usage(1438, input: 1, output: 1, key: "named"))]);
        CreateStore("b.db", steps: [Step(StepTime, modelId: 1438, name: "", Usage(1438, input: 2, output: 2, key: "unnamed"))]);

        var records = await ReadAsync();

        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal("gemini-4-carbon-high", r.Model));
    }

    [Fact]
    public async Task Unknown_unnamed_ids_get_a_stable_name()
    {
        CreateStore("a.db", steps: [Step(StepTime, modelId: 9999, name: "", Usage(9999, input: 1, output: 1, key: "k"))]);

        Assert.Equal("antigravity-model-9999", Assert.Single(await ReadAsync()).Model);
    }

    [Fact]
    public async Task Generations_without_a_step_use_the_trajectory_timestamp()
    {
        CreateStore("a.db",
            generations: [Generation(modelId: 1532, name: "gemini-4-neon", Usage(1532, input: 5, output: 5, key: "k"))],
            trajectoryTime: TrajectoryTime);

        Assert.Equal(TrajectoryTime, Assert.Single(await ReadAsync()).Timestamp);
    }

    [Fact]
    public async Task Out_of_range_timestamps_fall_back_instead_of_failing()
    {
        var badTime = Concat(Len(8, Var(1, long.MaxValue)), Len(9, Usage(1532, input: 5, output: 5, key: "k")),
            Len(24, Concat(Var(1, 1532), Str(12, "gemini-4-neon"))));
        CreateStore("a.db", steps: [badTime], trajectoryTime: TrajectoryTime);

        Assert.Equal(TrajectoryTime, Assert.Single(await ReadAsync()).Timestamp);
    }

    [Fact]
    public async Task Retry_list_copy_of_the_primary_usage_counts_once_without_a_usage_id()
    {
        var usage = Usage(1532, input: 100, output: 50, key: "");
        var step = Concat(Len(8, Timestamp(StepTime)), Len(9, usage), Len(28, Len(2, usage)),
            Len(24, Concat(Var(1, 1532), Str(12, "gemini-4-neon"))));
        CreateStore("a.db", steps: [step]);

        var record = Assert.Single(await ReadAsync());
        Assert.Equal(100, record.InputTokens);
    }

    [Fact]
    public async Task A_malformed_row_does_not_drop_the_rest_of_the_store()
    {
        CreateStore("a.db",
            steps: [Step(StepTime, modelId: 1532, name: "gemini-4-neon", Usage(1532, input: 5, output: 5, key: "k"))],
            generations: [[0x0A, 0x10], Len(2, [1, 2, 3])]);

        Assert.Single(await ReadAsync());
    }

    [Fact]
    public async Task Records_before_the_window_are_dropped()
    {
        CreateStore("a.db", steps: [Step(Since.AddDays(-1), modelId: 1532, name: "gemini-4-neon", Usage(1532, input: 5, output: 5, key: "k"))]);

        Assert.Empty(await ReadAsync());
    }

    [Fact]
    public async Task Stores_without_conversation_tables_are_skipped()
    {
        var path = Path.Combine(_root, "conversation_summaries.db");
        using (var connection = Open(path))
        {
            Execute(connection, "CREATE TABLE summaries (id TEXT, data BLOB)");
        }

        Assert.Null(AntigravityConversationReader.ReadDatabase(path, DateTimeOffset.UtcNow));
        Assert.Empty(await ReadAsync());
    }

    private Task<IReadOnlyList<AntigravityTokenRecord>> ReadAsync() =>
        new AntigravityConversationReader(NullLogger<AntigravityConversationReader>.Instance, [_root])
            .ReadAsync(Since, CancellationToken.None);

    private void CreateStore(
        string relativePath,
        byte[][]? steps = null,
        byte[][]? generations = null,
        DateTimeOffset? trajectoryTime = null)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open(path);
        Execute(connection, "CREATE TABLE steps (idx INTEGER PRIMARY KEY, step_type INTEGER NOT NULL DEFAULT 0, metadata BLOB)");
        Execute(connection, "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB, size INTEGER NOT NULL DEFAULT 0)");
        Execute(connection, "CREATE TABLE trajectory_metadata_blob (id TEXT PRIMARY KEY DEFAULT 'main', data BLOB)");

        for (var i = 0; i < (steps?.Length ?? 0); i++)
        {
            Insert(connection, "INSERT INTO steps (idx, metadata) VALUES ($idx, $data)", i, steps![i]);
        }

        for (var i = 0; i < (generations?.Length ?? 0); i++)
        {
            Insert(connection, "INSERT INTO gen_metadata (idx, data) VALUES ($idx, $data)", i, generations![i]);
        }

        if (trajectoryTime is { } time)
        {
            Insert(connection, "INSERT INTO trajectory_metadata_blob (id, data) VALUES ('main', $data)", 0, Len(2, Timestamp(time)));
        }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Insert(SqliteConnection connection, string sql, int idx, byte[] data)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$idx", idx);
        command.Parameters.AddWithValue("$data", data);
        command.ExecuteNonQuery();
    }

    private static byte[] Step(DateTimeOffset time, long modelId, string name, byte[] usage) =>
        Concat(Len(8, Timestamp(time)), Len(9, usage), Len(24, Concat(Var(1, modelId), Str(12, name))));

    private static byte[] Generation(long modelId, string name, byte[] usage) =>
        Len(1, Concat(Var(3, modelId), Str(19, name), Len(4, usage)));

    private static byte[] Usage(long modelId, long input, long output, string key, long cached = 0, long thinking = 0, long response = 0) =>
        Concat(Var(1, modelId), Var(2, input), Var(3, output), Var(5, cached), Var(9, thinking), Var(10, response), Str(11, key));

    private static byte[] Timestamp(DateTimeOffset time) => Var(1, time.ToUnixTimeSeconds());

    private static byte[] Var(int field, long value) => value == 0 ? [] : Concat(Varint((ulong)field << 3), Varint((ulong)value));

    private static byte[] Str(int field, string value) => value.Length == 0 ? [] : Len(field, Encoding.UTF8.GetBytes(value));

    private static byte[] Len(int field, byte[] payload) =>
        Concat(Varint(((ulong)field << 3) | 2), Varint((ulong)payload.Length), payload);

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            bytes.Add(value == 0 ? b : (byte)(b | 0x80));
        }
        while (value != 0);

        return [.. bytes];
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
