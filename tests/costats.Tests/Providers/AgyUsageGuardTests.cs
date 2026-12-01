using costats.Infrastructure.Providers.Antigravity;
using Xunit;

namespace costats.Tests.Providers;

public sealed class AgyUsageGuardTests : IDisposable
{
    private const string LocalUsage = """
        {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[]}}}
        """;

    // What agy 1.5.20 printed when Git Bash turned /usage into a path and it reached the model.
    private const string ModelReply = """
        {"conversation_id":"8b060f93","status":"SUCCESS","response":"Git Bash rewrote `/usage`...",
         "duration_seconds":33.6,"num_turns":1,
         "usage":{"input_tokens":16758,"output_tokens":2109,"thinking_tokens":1831,"cache_read_tokens":23364,"total_tokens":18867}}
        """;

    private readonly string _stateFile = Path.Combine(Path.GetTempPath(), $"costats-guard-{Guid.NewGuid():N}", "state.json");

    public void Dispose()
    {
        var directory = Path.GetDirectoryName(_stateFile)!;
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Local_usage_output_is_not_a_model_turn() =>
        Assert.False(AgyUsageGuard.ShowsModelTurn(LocalUsage));

    [Fact]
    public void Model_reply_is_a_model_turn() =>
        Assert.True(AgyUsageGuard.ShowsModelTurn(ModelReply));

    [Theory]
    [InlineData("""{"status":"SUCCESS","response":"text"}""")]
    [InlineData("""{"status":"SUCCESS","usage":{"output_tokens":3}}""")]
    [InlineData("""{"num_turns":2}""")]
    [InlineData("""{"usage":{"models":{"gemini-4-neon":{"output_tokens":3}}}}""")]
    [InlineData("""{"num_turns":"2","usage":{"input_tokens":"n/a","output_tokens":1}}""")]
    public void Any_sign_of_a_model_call_counts(string output) =>
        Assert.True(AgyUsageGuard.ShowsModelTurn(output));

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"status":"ERROR","error":"not signed in"}""")]
    public void Failures_without_a_model_call_do_not_block(string output) =>
        Assert.False(AgyUsageGuard.ShowsModelTurn(output));

    [Fact]
    public void Block_lasts_until_the_executable_changes_and_survives_restarts()
    {
        var built = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        new AgyUsageGuard(_stateFile).Block(@"C:\agy.exe", built);

        var afterRestart = new AgyUsageGuard(_stateFile);

        Assert.True(afterRestart.IsBlocked(@"C:\AGY.exe", built));
        Assert.False(afterRestart.IsBlocked(@"C:\agy.exe", built.AddDays(1)));
        Assert.False(afterRestart.IsBlocked(@"D:\agy.exe", built));
    }

    [Fact]
    public void Nothing_is_blocked_without_state() =>
        Assert.False(new AgyUsageGuard(_stateFile).IsBlocked(@"C:\agy.exe", DateTime.UtcNow));
}
