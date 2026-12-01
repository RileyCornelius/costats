using System.Globalization;
using System.Text.Json;

namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>
/// Parses the Connect-JSON responses of the Antigravity language server. The protocol is
/// internal and unversioned, so parsing accepts the field-name variants seen across builds.
/// </summary>
public static class AntigravityResponseParser
{
    private static readonly HashSet<string> StandardBucketIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "gemini-5h",
        "gemini-weekly",
        "3p-5h",
        "3p-weekly"
    };

    /// <summary>
    /// Parses a <c>RetrieveUserQuotaSummary</c> response, or the output of
    /// <c>agy -p /usage --output-format json</c>. Returns null when the payload holds no quota
    /// groups.
    /// </summary>
    public static IReadOnlyList<AntigravityBucket>? ParseQuotaSummary(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // The local server wraps the summary in "response" (older builds: "summary"), agy's
        // print mode in "command.data", and the cloud endpoint returns "groups" at the root.
        JsonElement container;
        if (TryGetObject(root, "command") is { } command)
        {
            if (!string.Equals(GetString(root, "status"), "SUCCESS", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(GetString(command, "name"), "usage", StringComparison.OrdinalIgnoreCase)
                || TryGetObject(command, "data") is not { } data)
            {
                return null;
            }

            container = data;
        }
        else
        {
            container = TryGetObject(root, "response") ?? TryGetObject(root, "summary") ?? root;
        }

        if (!container.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var buckets = new List<AntigravityBucket>();
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var groupName = GetString(group, "displayName") ?? GetString(group, "name");
            if (!group.TryGetProperty("buckets", out var groupBuckets) || groupBuckets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var bucket in groupBuckets.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object || GetBool(bucket, "disabled"))
                {
                    continue;
                }

                var bucketId = GetString(bucket, "bucketId") ?? GetString(bucket, "id");
                var bucketName = GetString(bucket, "displayName") ?? GetString(bucket, "name");
                // agy's print mode uses snake_case field names.
                var resetTime = GetTimestamp(bucket, "resetTime") ?? GetTimestamp(bucket, "reset_time");
                var hasRemainingAmount = bucket.TryGetProperty("remainingAmount", out _) || bucket.TryGetProperty("remaining_amount", out _);
                var fraction = ResolveFraction(ReadFraction(bucket), resetTime, now, hasRemainingAmount);

                var pool = ClassifyPool(bucketId, groupName);
                var window = ClassifyWindow(GetString(bucket, "window"), bucketId, bucketName, resetTime, now);

                buckets.Add(new AntigravityBucket(
                    bucketId,
                    pool,
                    window,
                    fraction,
                    resetTime,
                    bucketId is not null && StandardBucketIds.Contains(bucketId)));
            }
        }

        return buckets.Count > 0 ? buckets : null;
    }

    /// <summary>
    /// Parses a <c>GetUserStatus</c> response: identity, plan, and per-model quota rows used
    /// as a fallback when the server has no quota summary.
    /// </summary>
    public static AntigravityUserStatus? ParseUserStatus(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var status = TryGetObject(doc.RootElement, "userStatus");
        if (status is not { } userStatus)
        {
            return null;
        }

        var email = GetString(userStatus, "email");

        // userTier ("Google AI Pro", id "g1-pro-tier") is more accurate than planInfo.planName,
        // which reports "Pro" for Ultra subscribers.
        var tier = TryGetObject(userStatus, "userTier");
        var plan = NormalizePlan(tier is { } t ? GetString(t, "name") ?? GetString(t, "id") : null);
        if (plan is null
            && TryGetObject(userStatus, "planStatus") is { } planStatus
            && TryGetObject(planStatus, "planInfo") is { } planInfo)
        {
            plan = NormalizePlan(GetString(planInfo, "planName"));
        }

        var modelBuckets = new List<AntigravityBucket>();
        if (TryGetObject(userStatus, "cascadeModelConfigData") is { } configData
            && configData.TryGetProperty("clientModelConfigs", out var configs)
            && configs.ValueKind == JsonValueKind.Array)
        {
            foreach (var config in configs.EnumerateArray())
            {
                if (config.ValueKind != JsonValueKind.Object || GetBool(config, "disabled"))
                {
                    continue;
                }

                var label = GetString(config, "label");
                var modelId = GetString(config, "modelId");
                var pool = ClassifyModel(label, modelId);
                if (pool == AntigravityPool.Other || TryGetObject(config, "quotaInfo") is not { } quotaInfo)
                {
                    continue;
                }

                var resetTime = GetTimestamp(quotaInfo, "resetTime");
                var fraction = ResolveFraction(ReadFraction(quotaInfo), resetTime, now, hasRemainingAmount: false);
                if (fraction is null)
                {
                    continue;
                }

                modelBuckets.Add(new AntigravityBucket(
                    modelId,
                    pool,
                    ClassifyWindow(null, null, null, resetTime, now),
                    fraction,
                    resetTime,
                    IsStandard: false));
            }
        }

        return new AntigravityUserStatus(email, plan, modelBuckets);
    }

    /// <summary>
    /// Maps a Google AI tier name or id to the plan chip label: Ultra, Pro, Plus, or Simply for
    /// any other named tier (free and standard). Null when there is no tier.
    /// </summary>
    internal static string? NormalizePlan(string? tier)
    {
        if (string.IsNullOrWhiteSpace(tier))
        {
            return null;
        }

        if (Contains(tier, "ultra"))
        {
            return "Ultra";
        }

        if (Contains(tier, "pro"))
        {
            return "Pro";
        }

        return Contains(tier, "plus") ? "Plus" : "Simply";
    }

    /// <summary>
    /// Picks the bucket for one window of a pool: the standard bucket when present (so
    /// model-specific extra groups cannot dominate), else the most constrained known bucket.
    /// </summary>
    public static AntigravityBucket? SelectBucket(IEnumerable<AntigravityBucket> buckets, AntigravityPool pool, AntigravityWindow window)
    {
        var known = buckets
            .Where(b => b.Pool == pool && b.Window == window && b.RemainingFraction is not null)
            .ToList();

        var candidates = known.Any(b => b.IsStandard) ? known.Where(b => b.IsStandard).ToList() : known;

        return candidates
            .OrderBy(b => b.RemainingFraction)
            .ThenByDescending(b => b.ResetTime.HasValue)
            .ThenBy(b => b.ResetTime)
            .FirstOrDefault();
    }

    /// <summary>
    /// Proto3 JSON omits zero values, so a bucket with a future reset time but no fraction
    /// is exhausted. With neither field the usage is unknown.
    /// </summary>
    internal static double? ResolveFraction(double? fraction, DateTimeOffset? resetTime, DateTimeOffset now, bool hasRemainingAmount)
    {
        if (fraction is { } value)
        {
            return double.IsFinite(value) ? Math.Clamp(value, 0, 1) : null;
        }

        if (hasRemainingAmount)
        {
            return null;
        }

        return resetTime is { } reset && reset > now ? 0 : null;
    }

    internal static AntigravityPool ClassifyPool(string? bucketId, string? groupName)
    {
        if (bucketId is not null)
        {
            if (bucketId.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
            {
                return AntigravityPool.Gemini;
            }

            if (bucketId.StartsWith("3p", StringComparison.OrdinalIgnoreCase))
            {
                return AntigravityPool.ThirdParty;
            }
        }

        if (groupName is not null)
        {
            if (Contains(groupName, "claude") || Contains(groupName, "gpt"))
            {
                return AntigravityPool.ThirdParty;
            }

            if (Contains(groupName, "gemini"))
            {
                return AntigravityPool.Gemini;
            }
        }

        return AntigravityPool.Other;
    }

    internal static AntigravityPool ClassifyModel(string? label, string? modelId)
    {
        var text = $"{label} {modelId}";
        if (Contains(text, "lite") || Contains(text, "tab_") || Contains(text, "image") || Contains(text, "autocomplete"))
        {
            return AntigravityPool.Other;
        }

        if (Contains(text, "claude") || Contains(text, "gpt") || Contains(text, "openai"))
        {
            return AntigravityPool.ThirdParty;
        }

        if (Contains(text, "gemini") || Contains(text, "orchestrator"))
        {
            return AntigravityPool.Gemini;
        }

        return AntigravityPool.Other;
    }

    internal static AntigravityWindow ClassifyWindow(string? window, string? bucketId, string? bucketName, DateTimeOffset? resetTime, DateTimeOffset now)
    {
        foreach (var hint in new[] { window, bucketId, bucketName })
        {
            if (string.IsNullOrWhiteSpace(hint))
            {
                continue;
            }

            if (Contains(hint, "week"))
            {
                return AntigravityWindow.Weekly;
            }

            if (Contains(hint, "5h") || Contains(hint, "five") || Contains(hint, "session"))
            {
                return AntigravityWindow.FiveHour;
            }
        }

        // No explicit cadence: a reset within the next five hours can only be the 5h window.
        if (resetTime is { } reset)
        {
            return reset - now <= TimeSpan.FromHours(5) ? AntigravityWindow.FiveHour : AntigravityWindow.Weekly;
        }

        return AntigravityWindow.Unknown;
    }

    private static double? ReadFraction(JsonElement element)
    {
        if ((element.TryGetProperty("remainingFraction", out var direct) || element.TryGetProperty("remaining_fraction", out direct))
            && TryGetDouble(direct, out var value))
        {
            return value;
        }

        // Oneof encoding: "remaining": { "remainingFraction": x } or { "case": "remainingFraction", "value": x }.
        if (TryGetObject(element, "remaining") is { } remaining)
        {
            if (remaining.TryGetProperty("remainingFraction", out var nested) && TryGetDouble(nested, out value))
            {
                return value;
            }

            if (string.Equals(GetString(remaining, "case"), "remainingFraction", StringComparison.OrdinalIgnoreCase)
                && remaining.TryGetProperty("value", out var caseValue)
                && TryGetDouble(caseValue, out value))
            {
                return value;
            }
        }

        return null;
    }

    private static DateTimeOffset? GetTimestamp(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        DateTimeOffset? parsed = null;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var iso))
            {
                parsed = iso;
            }
            else if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            {
                parsed = FromEpoch(seconds);
            }
        }
        else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var epoch))
        {
            parsed = FromEpoch(epoch);
        }
        else if (value.ValueKind == JsonValueKind.Object
                 && value.TryGetProperty("seconds", out var secondsElement)
                 && TryGetDouble(secondsElement, out var secondsValue))
        {
            parsed = double.IsFinite(secondsValue) ? FromEpoch((long)secondsValue) : null;
        }

        // Proto default timestamps arrive as the Unix epoch and mean "not set".
        return parsed is { } result && result.ToUnixTimeSeconds() > 0 ? result : null;
    }

    /// <summary>Epoch seconds, or milliseconds when too large to be seconds; null when out of range.</summary>
    private static DateTimeOffset? FromEpoch(long value)
    {
        const long maxSeconds = 253_402_300_799;
        return value switch
        {
            > 0 and <= maxSeconds => DateTimeOffset.FromUnixTimeSeconds(value),
            > maxSeconds and <= maxSeconds * 1000 => DateTimeOffset.FromUnixTimeMilliseconds(value),
            _ => null
        };
    }

    private static bool TryGetDouble(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetDouble(out value);
        }

        if (element.ValueKind == JsonValueKind.String
            && double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static JsonElement? TryGetObject(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool Contains(string text, string value) =>
        text.Contains(value, StringComparison.OrdinalIgnoreCase);
}
