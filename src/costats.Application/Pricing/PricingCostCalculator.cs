using costats.Core.Pulse;

namespace costats.Application.Pricing;

public static class PricingCostCalculator
{
    private const long LongContextThreshold = 200_000;

    /// <summary>
    /// Prices one request. When its prompt (uncached, cache-read and cache-write input) exceeds
    /// 200k tokens, every token in the request is billed at the long-context rates, as Google and
    /// Anthropic do. A missing cache-write rate falls back to the input rate.
    /// </summary>
    public static decimal ComputeCost(ModelPricing pricing, TokenLedger ledger)
    {
        var longContext = ledger.NetInput + ledger.CachedInput > LongContextThreshold;

        decimal? Rate(decimal? baseRate, decimal? aboveRate) => longContext ? aboveRate ?? baseRate : baseRate;

        var input = Rate(pricing.InputCostPerToken, pricing.InputCostPerTokenAbove200k);
        var output = Rate(pricing.OutputCostPerToken, pricing.OutputCostPerTokenAbove200k);
        var reasoningRate = pricing.ReasoningOutputCostPerToken
            ?? pricing.ReasoningCostPerToken
            ?? pricing.OutputCostPerReasoningToken;
        var reasoning = reasoningRate is not null
            ? Rate(reasoningRate, pricing.ReasoningOutputCostPerTokenAbove200k)
            : Rate(pricing.OutputCostPerToken, pricing.ReasoningOutputCostPerTokenAbove200k ?? pricing.OutputCostPerTokenAbove200k);
        var cacheRead = Rate(pricing.CacheReadInputTokenCost, pricing.CacheReadInputTokenCostAbove200k);
        var cacheWrite = Rate(pricing.CacheCreationInputTokenCost, pricing.CacheCreationInputTokenCostAbove200k) ?? input;

        return Cost(ledger.StandardInput, input)
            + Cost(ledger.GeneratedOutput, output)
            + Cost(ledger.ReasoningOutput, reasoning)
            + Cost(ledger.CachedInput, cacheRead)
            + Cost(ledger.CacheWriteInput, cacheWrite);
    }

    private static decimal Cost(int tokens, decimal? rate) => tokens > 0 ? tokens * (rate ?? 0m) : 0m;
}
