using System.Text.Json;

namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>
/// Stops costats from running <c>agy -p /usage</c> again after agy answered it with a model turn
/// instead of the local command, so a changed agy can spend quota at most once per build. The
/// block lasts until the agy executable changes (an update) and survives app restarts.
/// </summary>
internal sealed class AgyUsageGuard
{
    private readonly string _stateFile;
    private readonly object _gate = new();

    public AgyUsageGuard(string stateFile)
    {
        _stateFile = stateFile;
    }

    public static AgyUsageGuard Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "costats",
        "antigravity",
        "agy-usage-blocked.json"));

    public bool IsBlocked(string executable, DateTime writeTimeUtc)
    {
        lock (_gate)
        {
            return Read() is { } state
                && string.Equals(state.Executable, executable, StringComparison.OrdinalIgnoreCase)
                && state.WriteTimeUtc == writeTimeUtc;
        }
    }

    public void Block(string executable, DateTime writeTimeUtc)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            File.WriteAllText(_stateFile, JsonSerializer.Serialize(new State(executable, writeTimeUtc)));
        }
    }

    /// <summary>
    /// True when agy's print-mode JSON shows the model ran: any turn, any token usage, or a reply
    /// in place of the <c>command</c> object that a locally handled <c>/usage</c> returns.
    /// </summary>
    public static bool ShowsModelTurn(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("num_turns", out var turns) && IsPositive(turns))
            {
                return true;
            }

            if (root.TryGetProperty("usage", out var usage) && HasPositiveNumber(usage))
            {
                return true;
            }

            return !root.TryGetProperty("command", out _)
                && root.TryGetProperty("response", out var response)
                && response.ValueKind == JsonValueKind.String;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsPositive(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && value > 0;

    private static bool HasPositiveNumber(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => IsPositive(element),
        JsonValueKind.Object => element.EnumerateObject().Any(p => HasPositiveNumber(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(HasPositiveNumber),
        _ => false
    };

    private State? Read()
    {
        try
        {
            return File.Exists(_stateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_stateFile)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed record State(string Executable, DateTime WriteTimeUtc);
}
