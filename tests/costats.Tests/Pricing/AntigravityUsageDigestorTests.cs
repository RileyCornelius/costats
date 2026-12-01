using costats.Application.Pricing;
using costats.Core.Pulse;
using costats.Infrastructure.Expense;
using costats.Infrastructure.Pricing;
using costats.Infrastructure.Providers;
using costats.Infrastructure.Providers.Antigravity;
using Xunit;

namespace costats.Tests.Pricing;

public sealed class AntigravityUsageDigestorTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);

    [Theory]
    [InlineData("gemini-4-neon-xhigh", "gemini-4-neon")]
    [InlineData("gemini-4-neon-low", "gemini-4-neon")]
    [InlineData("gemini-4-carbon-medium", "gemini-4-carbon")]
    [InlineData("gemini-4-hydrogen-high", "gemini-4-hydrogen")]
    [InlineData("gemini-4-hydrogen-orchestrator", "gemini-4-hydrogen")]
    [InlineData("gemini-pro-orchestrator", "gemini-4-carbon")]
    [InlineData("gemini-pro-orchestrator-neon", "gemini-4-neon")]
    [InlineData("gemini-pro-orchestrator-argon", "gemini-4-argon")]
    [InlineData("claude-opus-4-6-thinking", "claude-opus-4-6")]
    [InlineData("claude-sonnet-5-5", "claude-sonnet-5-5")]
    [InlineData("gemini-3.1-pro", "gemini-3.1-pro-preview")]
    [InlineData("gemini-3-flash-high", "gemini-3-flash-preview")]
    [InlineData("gemini-3-flash-agent-a", "gemini-3.5-flash")]
    [InlineData("gemini-3-flash-b", "gemini-3.5-flash")]
    [InlineData("gemini-3-flash-agent-a-high", "gemini-3.5-flash")]
    [InlineData("gemini-3-flash-agent", "gemini-3.5-flash")]
    public void Variants_price_as_their_base_model(string model, string expected) =>
        Assert.Equal(expected, AntigravityModels.RateModel(model));

    [Theory]
    [InlineData("Gemini 4 Neon (High)", "gemini-4-neon-high")]
    [InlineData("Claude 4.5 Sonnet", "claude-sonnet-4-5")]
    [InlineData("  ", "")]
    public void Display_names_normalize_to_model_ids(string name, string expected) =>
        Assert.Equal(expected, AntigravityModels.Normalize(name));

    [Theory]
    [InlineData("gemini-4-neon", "gemini/gemini-4-neon")]
    [InlineData("claude-opus-4-6", "claude-opus-4-6")]
    public void Gemini_models_use_googles_catalog_keys(string rateModel, string expected) =>
        Assert.Equal(expected, AntigravityModels.CatalogId(rateModel));

    [Theory]
    [InlineData("gemini-4-neon")]
    [InlineData("gemini-4-carbon")]
    [InlineData("gemini-4-hydrogen")]
    [InlineData("gemini-4-argon")]
    public async Task Embedded_snapshot_prices_every_gemini_4_model(string rateModel)
    {
        var catalog = await SnapshotCatalog.LoadAsync();

        var pricing = await catalog.LookupAsync(AntigravityModels.CatalogId(rateModel));

        Assert.NotNull(pricing);
        Assert.True(pricing!.InputCostPerToken > 0);
    }

    [Fact]
    public async Task Digest_prices_at_base_model_rate_without_double_counting_reasoning()
    {
        var records = new[]
        {
            Record("gemini-4-neon-high", input: 1_000_000, cached: 1_000_000, output: 1_000_000, reasoning: 400_000)
        };

        var slices = await AntigravityUsageDigestor.DigestAsync(await SnapshotCatalog.LoadAsync(), records, Today.AddDays(-29), Today);

        var slice = Assert.Single(slices);
        Assert.Equal("gemini-4-neon", slice.ModelIdentifier);
        Assert.Equal(600_000, slice.Tokens.GeneratedOutput);
        Assert.Equal(400_000, slice.Tokens.ReasoningOutput);
        Assert.Equal(3_000_000, slice.Tokens.TotalConsumed);
        // $3/M input + $0.15/M cached + $15/M output (reasoning included).
        Assert.Equal(18.15m, slice.ComputedCostUsd);
    }

    [Theory]
    [InlineData("2026-11-30T23:59:00Z", 0.30)]
    [InlineData("2026-12-01T00:00:00Z", 0.60)]
    public async Task Digest_prices_carbon_at_the_rate_in_effect_on_the_call_date(string timestamp, double expected)
    {
        var at = DateTimeOffset.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture);
        var records = new[] { new AntigravityTokenRecord(at, "gemini-4-carbon-high", 100_000, 0, 0, 10_000, 0) };
        var day = DateOnly.FromDateTime(at.LocalDateTime);

        var slices = await AntigravityUsageDigestor.DigestAsync(await SnapshotCatalog.LoadAsync(), records, day, day);

        Assert.Equal((decimal)expected, Assert.Single(slices).ComputedCostUsd);
    }

    [Fact]
    public void Flash_routing_labels_are_not_concrete_model_names()
    {
        Assert.False(AntigravityModels.IsConcrete("gemini-3-flash-agent-a"));
        Assert.False(AntigravityModels.IsConcrete("gemini-3-flash-a"));
        Assert.False(AntigravityModels.IsConcrete("gemini-3-flash-agent"));
        Assert.False(AntigravityModels.IsConcrete("gemini-3-flash-agent-a-high"));
        Assert.True(AntigravityModels.IsConcrete("gemini-3.5-flash-high"));
    }

    [Fact]
    public async Task Digest_keeps_tokens_of_unpriced_models_at_zero_cost()
    {
        var records = new[] { Record("antigravity-model-9999", input: 10, cached: 0, output: 5, reasoning: 0) };

        var slices = await AntigravityUsageDigestor.DigestAsync(await SnapshotCatalog.LoadAsync(), records, Today.AddDays(-29), Today);

        var slice = Assert.Single(slices);
        Assert.Equal(15, slice.Tokens.TotalConsumed);
        Assert.Equal(0m, slice.ComputedCostUsd);
    }

    [Fact]
    public void Ledger_totals_do_not_overflow()
    {
        var big = new TokenLedger { StandardInput = 0, CachedInput = 2_000_000_000, GeneratedOutput = 0 };

        var combined = big.Combine(big);

        Assert.Equal(int.MaxValue, combined.CachedInput);
        Assert.Equal(4_000_000_000L, big.TotalConsumed + big.TotalConsumed);
        Assert.True(combined.TotalConsumed > 0);
    }

    [Fact]
    public void Reading_carries_the_cost_digest()
    {
        var digest = ConsumptionDigest.None with { TodayCostUsd = 1.5m };
        var payload = new AntigravityQuotaPayload(
            [new AntigravityBucket("gemini-5h", AntigravityPool.Gemini, AntigravityWindow.FiveHour, 0.5, null, IsStandard: true)],
            null,
            null,
            DateTimeOffset.UtcNow);

        var reading = AntigravityUsageSource.BuildReading(payload, DateTimeOffset.UtcNow, live: false, digest);

        Assert.Same(digest, reading.Usage?.Consumption);
    }

    [Fact]
    public void Reading_keeps_the_cost_digest_without_gemini_quota()
    {
        var digest = ConsumptionDigest.None with { TodayCostUsd = 1.5m };
        var payload = new AntigravityQuotaPayload([], null, null, DateTimeOffset.UtcNow);

        var reading = AntigravityUsageSource.BuildReading(payload, DateTimeOffset.UtcNow, live: true, digest);

        Assert.Same(digest, reading.Usage?.Consumption);
        Assert.Null(reading.Usage?.SessionUsed);
        Assert.Null(reading.Usage?.WeekWindow);
    }

    private static AntigravityTokenRecord Record(string model, long input, long cached, long output, long reasoning) =>
        new(DateTimeOffset.Now, model, input, cached, 0, output, reasoning);

    private sealed class SnapshotCatalog(IReadOnlyDictionary<string, ModelPricing> pricing) : IPricingCatalog
    {
        private readonly ModelMatcher _matcher = new();

        public static async Task<SnapshotCatalog> LoadAsync() =>
            new(await new EmbeddedPricingSnapshot().LoadAsync(CancellationToken.None));

        public ValueTask<ModelPricing?> LookupAsync(string modelId, string? providerHint = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_matcher.Match(modelId, pricing, providerHint)?.Pricing);
    }
}
