using costats.Application.Pulse;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Expense;
using costats.Infrastructure.Providers.Antigravity;
using Microsoft.Extensions.Logging;
using static costats.Core.Pulse.UsageFormatter;

namespace costats.Infrastructure.Providers;

/// <summary>
/// Antigravity quota from the local language server. The session slot carries the Gemini
/// 5-hour bucket and the week slot the Gemini weekly bucket. Cost comes from the token counts
/// in Antigravity's local conversation stores.
/// </summary>
public sealed class AntigravityUsageSource : ISignalSource
{
    private const int ConsumptionWindowDays = 30;
    private static readonly TimeSpan ConsumptionCacheTtl = TimeSpan.FromMinutes(5);

    private readonly AppSettings _settings;
    private readonly AntigravityUsageFetcher _fetcher;
    private readonly AntigravityConversationReader _conversationReader;
    private readonly ExpenseAnalyzer _expenseAnalyzer;
    private readonly ILogger<AntigravityUsageSource> _logger;

    private readonly object _cacheGate = new();
    private AntigravityQuotaPayload? _lastPayload;
    private ConsumptionDigest? _cachedConsumption;
    private DateTimeOffset _consumptionComputedAt = DateTimeOffset.MinValue;

    public AntigravityUsageSource(
        AppSettings settings,
        AntigravityUsageFetcher fetcher,
        AntigravityConversationReader conversationReader,
        ExpenseAnalyzer expenseAnalyzer,
        ILogger<AntigravityUsageSource> logger)
    {
        _settings = settings;
        _fetcher = fetcher;
        _conversationReader = conversationReader;
        _expenseAnalyzer = expenseAnalyzer;
        _logger = logger;
    }

    public ProviderProfile Profile => ProviderCatalog.Antigravity;

    public async Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        if (!_settings.AntigravityEnabled)
        {
            return Unavailable("Antigravity disabled in Settings", now, null);
        }

        try
        {
            var consumptionTask = GetConsumptionAsync(cancellationToken);
            var result = await _fetcher.FetchAsync(cancellationToken).ConfigureAwait(false);
            var consumption = await consumptionTask.ConfigureAwait(false);

            if (result.Payload is { } payload)
            {
                lock (_cacheGate)
                {
                    _lastPayload = payload;
                }

                return BuildReading(payload, now, live: true, consumption);
            }

            AntigravityQuotaPayload? cached;
            lock (_cacheGate)
            {
                cached = _lastPayload;
            }

            // When no source answers, keep showing the last reading, aged forward so passed
            // resets read as fresh quota.
            if (cached is not null && result.Status != AntigravityFetchStatus.Unauthorized)
            {
                return BuildReading(cached, now, live: false, consumption);
            }

            return Unavailable(result.StatusSummary, now, cached, consumption);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Antigravity usage read failed");
            ConsumptionDigest? cachedConsumption;
            lock (_cacheGate)
            {
                cachedConsumption = _cachedConsumption;
            }

            return Unavailable("Antigravity usage unavailable", now, null, cachedConsumption);
        }
    }

    internal static ProviderReading BuildReading(
        AntigravityQuotaPayload payload,
        DateTimeOffset now,
        bool live,
        ConsumptionDigest? consumption = null)
    {
        var profile = ProviderCatalog.Antigravity;
        var buckets = live ? payload.Buckets : payload.Buckets.Select(b => AgeBucket(b, now)).ToList();

        var fiveHour = AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.FiveHour);
        var weekly = AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.Weekly);

        var identity = new IdentityCard(profile.ProviderId, profile.DisplayName, payload.Email, null, payload.Plan, "Local");

        if (fiveHour is null && weekly is null)
        {
            return new ProviderReading(
                Usage: CostOnly(now, consumption),
                Identity: identity,
                StatusSummary: "No Antigravity quota data available",
                CapturedAt: now,
                Confidence: ReadingConfidence.Low,
                Source: ReadingSource.Api,
                Alert: ReadingAlert.QuotaUnavailable);
        }

        var usage = new UsagePulse(
            ProviderId: profile.ProviderId,
            CapturedAt: payload.FetchedAt,
            SessionUsed: UsedPercent(fiveHour),
            SessionLimit: fiveHour is null ? null : 100,
            WeekUsed: UsedPercent(weekly),
            WeekLimit: weekly is null ? null : 100,
            SpendingBucket: null,
            Consumption: consumption,
            SessionWindow: WindowOf(fiveHour),
            WeekWindow: WindowOf(weekly));

        var statusSummary = live
            ? $"Updated {FormatRelativeTime(payload.FetchedAt, now)}"
            : $"Antigravity unavailable · last read {FormatRelativeTime(payload.FetchedAt, now)}";

        return new ProviderReading(
            Usage: usage,
            Identity: identity,
            StatusSummary: statusSummary,
            CapturedAt: payload.FetchedAt,
            Confidence: live ? ReadingConfidence.High : ReadingConfidence.Low,
            Source: ReadingSource.Api,
            Alert: live ? ReadingAlert.None : ReadingAlert.QuotaUnavailable);
    }

    /// <summary>
    /// The cost digest from local conversation stores, recomputed at most every
    /// <see cref="ConsumptionCacheTtl"/>. Failures keep the last good digest.
    /// </summary>
    private async Task<ConsumptionDigest?> GetConsumptionAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_cacheGate)
        {
            if (_cachedConsumption is not null && now - _consumptionComputedAt < ConsumptionCacheTtl)
            {
                return _cachedConsumption;
            }
        }

        try
        {
            var since = new DateTimeOffset(DateTime.Today.AddDays(-(ConsumptionWindowDays - 1)));
            var records = await _conversationReader.ReadAsync(since, cancellationToken).ConfigureAwait(false);
            var digest = await _expenseAnalyzer.AnalyzeAntigravityAsync(records, cancellationToken).ConfigureAwait(false);
            lock (_cacheGate)
            {
                _cachedConsumption = digest;
                _consumptionComputedAt = now;
            }

            return digest;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Antigravity consumption digest failed");
            lock (_cacheGate)
            {
                return _cachedConsumption;
            }
        }
    }

    /// <summary>A bucket whose reset time has passed has refilled.</summary>
    internal static AntigravityBucket AgeBucket(AntigravityBucket bucket, DateTimeOffset now) =>
        bucket.ResetTime is { } reset && reset <= now
            ? bucket with { RemainingFraction = 1, ResetTime = null }
            : bucket;

    private static long? UsedPercent(AntigravityBucket? bucket) =>
        bucket?.RemainingFraction is { } remaining
            ? (long)Math.Round((1 - remaining) * 100)
            : null;

    private static QuotaWindow? WindowOf(AntigravityBucket? bucket) =>
        bucket is null ? null : new QuotaWindow(AntigravityBucket.DurationOf(bucket.Window), bucket.ResetTime);

    /// <summary>Local cost stays visible when no quota source answers.</summary>
    private static UsagePulse? CostOnly(DateTimeOffset now, ConsumptionDigest? consumption) =>
        consumption is null
            ? null
            : new UsagePulse(ProviderCatalog.Antigravity.ProviderId, now, null, null, null, null, null, consumption, null, null);

    private ProviderReading Unavailable(string summary, DateTimeOffset now, AntigravityQuotaPayload? cached, ConsumptionDigest? consumption = null) =>
        new(
            Usage: CostOnly(now, consumption),
            Identity: new IdentityCard(Profile.ProviderId, Profile.DisplayName, cached?.Email, null, cached?.Plan, "Local"),
            StatusSummary: summary,
            CapturedAt: now,
            Confidence: ReadingConfidence.Low,
            Source: ReadingSource.Api,
            Alert: ReadingAlert.QuotaUnavailable);
}
