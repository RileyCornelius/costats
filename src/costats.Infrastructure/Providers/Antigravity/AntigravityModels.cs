using System.Text.RegularExpressions;

namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>
/// Model naming for Antigravity conversation records: turns agy's display names and numeric
/// model IDs into names, and names into the base model they are priced as.
/// </summary>
internal static partial class AntigravityModels
{
    /// <summary>
    /// Used only when no record in any conversation names the ID. Learned names win.
    /// Source: T3 Code's antigravityUsageReader (pingdotgg/t3code).
    /// </summary>
    private static readonly Dictionary<long, string> KnownIds = new()
    {
        [1016] = "gemini-3.1-pro",
        [1036] = "gemini-3.1-pro",
        [1037] = "gemini-3.1-pro",
        [1018] = "gemini-3-flash-preview",
        [1047] = "gemini-3-flash-preview",
        [1084] = "gemini-3-flash-preview",
        [1026] = "claude-opus-4-6",
        [1035] = "claude-sonnet-4-6",
        [1050] = "gemini-3.1-flash-lite",
        [1402] = "claude-opus-5-5",
        [1417] = "gemini-4-argon",
        [1418] = "gemini-4-argon",
        [1419] = "gemini-4-argon",
        [1427] = "gemini-4-carbon",
        [1437] = "gemini-4-carbon",
        [1525] = "gemini-4-hydrogen",
        [1526] = "gemini-4-hydrogen",
        [1527] = "gemini-4-hydrogen",
        [1532] = "gemini-4-neon",
        [1533] = "gemini-4-neon",
        [1537] = "gemini-pro-orchestrator-neon",
        [1667] = "gemini-pro-orchestrator",
        [1669] = "gemini-4-hydrogen-orchestrator",
    };

    private static readonly Dictionary<string, string> OrchestratorRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini-pro-orchestrator"] = "gemini-4-carbon",
        ["gemini-pro-orchestrator-neon"] = "gemini-4-neon",
        ["gemini-pro-orchestrator-argon"] = "gemini-4-argon",
        ["gemini-pro-orchestrator-g1-pro"] = "gemini-4-argon",
    };

    /// <summary>Names LiteLLM lists only as previews.</summary>
    private static readonly Dictionary<string, string> PreviewRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini-3.1-pro"] = "gemini-3.1-pro-preview",
        ["gemini-3-flash"] = "gemini-3-flash-preview",
    };

    /// <summary>"Gemini 4 Neon (High)" → "gemini-4-neon-high"; "Claude 4.5 Sonnet" → "claude-sonnet-4-5".</summary>
    public static string Normalize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var normalized = WhitespaceRegex().Replace(
            ParenthesizedSuffixRegex().Replace(name.Trim().ToLowerInvariant(), "-$1"),
            "-");

        return normalized.StartsWith("claude-", StringComparison.Ordinal)
            ? ClaudeVersionFirstRegex().Replace(normalized, "claude-$2-$1").Replace('.', '-')
            : normalized;
    }

    /// <summary>True for names that identify a real model rather than a role such as "gemini-flash-worker-agy".</summary>
    public static bool IsConcrete(string model) =>
        ConcreteRegex().IsMatch(model)
        && !IsFlashRouting(model);

    private static bool IsFlashRouting(string model) =>
        FlashRoutingRegex().IsMatch(model)
        || FlashRoutingRegex().IsMatch(VariantSuffixRegex().Replace(model, string.Empty));

    public static string? FromId(long id) => KnownIds.GetValueOrDefault(id);

    /// <summary>The base model an Antigravity model is priced as: effort and routing variants share its rate.</summary>
    public static string RateModel(string model)
    {
        if (OrchestratorRates.TryGetValue(model, out var orchestrator))
        {
            return orchestrator;
        }

        // Flash routing labels such as "gemini-3-flash-agent-a" run Gemini 3.5 Flash (T3 Code's mapping).
        if (IsFlashRouting(model))
        {
            return "gemini-3.5-flash";
        }

        var stripped = VariantSuffixRegex().Replace(model, string.Empty);
        stripped = OrchestratorRates.GetValueOrDefault(stripped, stripped);
        return PreviewRates.GetValueOrDefault(stripped, stripped);
    }

    /// <summary>
    /// LiteLLM lists Gemini under provider-prefixed keys only, so Gemini rate models are looked
    /// up as "gemini/…" (Google's own API price rather than a reseller's).
    /// </summary>
    public static string CatalogId(string rateModel) =>
        rateModel.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) ? $"gemini/{rateModel}" : rateModel;

    [GeneratedRegex(@"\s*\(([^)]*)\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ParenthesizedSuffixRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^claude-(\d+(?:\.\d+)?)-(sonnet|opus|haiku)", RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeVersionFirstRegex();

    [GeneratedRegex(@"^(?:gemini-\d|claude-(?:sonnet|opus|haiku)-\d|gpt-)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ConcreteRegex();

    [GeneratedRegex(@"^gemini-3-flash-(?:agent(?:-[ab])?|[ab])$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FlashRoutingRegex();

    [GeneratedRegex(@"-(?:extra-low|low|medium|high|xhigh|tiered|control|thinking|agent|orchestrator|trial)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex VariantSuffixRegex();
}
