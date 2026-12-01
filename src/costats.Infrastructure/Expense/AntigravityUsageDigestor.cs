using costats.Application.Pricing;
using costats.Core.Pulse;
using costats.Infrastructure.Providers.Antigravity;

namespace costats.Infrastructure.Expense;

/// <summary>
/// Aggregates Antigravity conversation records into daily slices per base model, priced at
/// the model maker's API list rates in effect on the day of each call. Unpriced models keep
/// their tokens at $0.
/// </summary>
public static class AntigravityUsageDigestor
{
    /// <summary>
    /// Google list prices that changed. The catalog carries only today's rate, so calls made on or
    /// before <c>Through</c> (UTC date) use the older rate. Sources: the Gemini API changelog
    /// (Carbon and Argon introductory pricing ended 2026-11-30) and pricing page (Flash rates).
    /// </summary>
    private static readonly (string Model, DateOnly Through, ModelPricing Pricing)[] FormerRates =
    [
        ("gemini-4-carbon", new DateOnly(2026, 11, 30), PerMillion(2m, 10m, 0.10m)),
        ("gemini-4-argon", new DateOnly(2026, 11, 30), PerMillion(2m, 10m, 0.10m)),
        ("gemini-3.6-flash", new DateOnly(2026, 12, 31), PerMillion(0.75m, 3.75m, 0.075m)),
        ("gemini-3.8-flash", new DateOnly(2026, 12, 31), PerMillion(0.75m, 3.75m, 0.075m)),
    ];

    public static async Task<IReadOnlyList<ConsumptionSlice>> DigestAsync(
        IPricingCatalog pricingCatalog,
        IReadOnlyList<AntigravityTokenRecord> records,
        DateOnly since,
        DateOnly until,
        CancellationToken cancellationToken = default)
    {
        var aggregates = new Dictionary<DateOnly, Dictionary<string, SliceAccumulator>>();

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var period = DateOnly.FromDateTime(record.Timestamp.LocalDateTime);
            if (period < since || period > until)
            {
                continue;
            }

            var reasoning = Math.Min(record.ReasoningTokens, record.OutputTokens);
            var ledger = new TokenLedger
            {
                StandardInput = ClampToInt(record.InputTokens),
                CachedInput = ClampToInt(record.CachedInputTokens),
                CacheWriteInput = ClampToInt(record.CacheWriteTokens),
                GeneratedOutput = ClampToInt(record.OutputTokens - reasoning),
                ReasoningOutput = ClampToInt(reasoning)
            };

            if (ledger.TotalConsumed == 0)
            {
                continue;
            }

            var rateModel = AntigravityModels.RateModel(record.Model);
            var pricing = FormerRate(rateModel, record.Timestamp)
                ?? await pricingCatalog.LookupAsync(AntigravityModels.CatalogId(rateModel), null, cancellationToken).ConfigureAwait(false);
            var cost = pricing is null ? 0m : PricingCostCalculator.ComputeCost(pricing, ledger);

            ConsumptionSliceAggregator.Add(aggregates, period, rateModel, ledger, cost);
        }

        return ConsumptionSliceAggregator.Build(aggregates);
    }

    private static ModelPricing? FormerRate(string rateModel, DateTimeOffset timestamp)
    {
        var day = DateOnly.FromDateTime(timestamp.UtcDateTime);
        foreach (var (model, through, pricing) in FormerRates)
        {
            if (day <= through && string.Equals(model, rateModel, StringComparison.OrdinalIgnoreCase))
            {
                return pricing;
            }
        }

        return null;
    }

    private static ModelPricing PerMillion(decimal input, decimal output, decimal cacheRead) => new()
    {
        InputCostPerToken = input / 1_000_000m,
        OutputCostPerToken = output / 1_000_000m,
        CacheReadInputTokenCost = cacheRead / 1_000_000m,
        LiteLlmProvider = "gemini"
    };

    private static int ClampToInt(long value) => value > int.MaxValue ? int.MaxValue : (int)Math.Max(0, value);
}
