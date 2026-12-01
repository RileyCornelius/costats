namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>Antigravity groups models into pools that share a quota.</summary>
public enum AntigravityPool
{
    Other = 0,
    Gemini = 1,

    /// <summary>The "Claude and GPT models" pool (bucket ids prefixed <c>3p-</c>).</summary>
    ThirdParty = 2
}

public enum AntigravityWindow
{
    Unknown = 0,
    FiveHour = 1,
    Weekly = 2
}

/// <summary>
/// One quota bucket. <see cref="RemainingFraction"/> is 0..1, or null when the server gave
/// no usable value (the bucket's usage is unknown).
/// </summary>
public sealed record AntigravityBucket(
    string? BucketId,
    AntigravityPool Pool,
    AntigravityWindow Window,
    double? RemainingFraction,
    DateTimeOffset? ResetTime,
    bool IsStandard)
{
    public static TimeSpan DurationOf(AntigravityWindow window) => window switch
    {
        AntigravityWindow.FiveHour => TimeSpan.FromHours(5),
        _ => TimeSpan.FromDays(7)
    };
}

public sealed record AntigravityQuotaPayload(
    IReadOnlyList<AntigravityBucket> Buckets,
    string? Email,
    string? Plan,
    DateTimeOffset FetchedAt);

/// <summary>Identity and per-model fallback data from <c>GetUserStatus</c>.</summary>
public sealed record AntigravityUserStatus(
    string? Email,
    string? Plan,
    IReadOnlyList<AntigravityBucket> ModelBuckets);
