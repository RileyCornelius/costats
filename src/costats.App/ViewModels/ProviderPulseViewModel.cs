using CommunityToolkit.Mvvm.ComponentModel;
using costats.Core.Pulse;

namespace costats.App.ViewModels;

public sealed partial class ProviderPulseViewModel : ObservableObject
{
    private ProviderReading? _reading;

    public ProviderPulseViewModel(string providerId, string displayName)
    {
        ProviderId = providerId;
        DisplayName = displayName;
    }

    public string ProviderId { get; }

    public string DisplayName { get; }

    [ObservableProperty]
    private bool isExpanded;

    public string StatusSummary { get; private set; } = "Checking usage…";

    public string StatusBadge { get; private set; } = "Checking";

    public string PlanText { get; private set; } = string.Empty;

    public bool NeedsSignIn { get; private set; }

    public double SessionProgress { get; private set; }

    public string SessionUsageLabel { get; private set; } = "--";

    public string SessionResetText { get; private set; } = string.Empty;

    public string SessionPaceText { get; private set; } = string.Empty;

    public double WeekProgress { get; private set; }

    public string WeekUsageLabel { get; private set; } = "--";

    public string WeekResetText { get; private set; } = string.Empty;

    public string WeekPaceText { get; private set; } = string.Empty;

    public bool HasCostData { get; private set; }

    public string ExtraUsageLabel { get; private set; } = string.Empty;

    public decimal TodayCostUsd { get; private set; }

    public decimal WeekCostUsd { get; private set; }

    public decimal MonthCostUsd { get; private set; }

    public long TodayTokensCount { get; private set; }

    public long WeekTokensCount { get; private set; }

    public long MonthTokensCount { get; private set; }

    public string SessionBarLabel => ProviderId.ToLowerInvariant() switch
    {
        "copilot" => "Premium",
        "cursor" => "Models",
        _ => "Session"
    };

    public string WeekBarLabel => ProviderId.ToLowerInvariant() switch
    {
        "copilot" => "Chat",
        "cursor" => "API",
        _ => "Weekly"
    };

    public string CompactSessionValue => FormatCompactUsage(SessionUsageLabel);

    public string CompactWeekValue => FormatCompactUsage(WeekUsageLabel);

    public string CompactSessionReset => FormatCompactReset(SessionResetText);

    public string CompactWeekReset => FormatCompactReset(WeekResetText);

    public string CompactTodayCostText => UsageFormatter.FormatCompactCurrency(TodayCostUsd);

    public string CompactTodayTokensText => UsageFormatter.FormatCompactTokenCount(TodayTokensCount);

    public string CompactMonthCostText => UsageFormatter.FormatCompactCurrency(MonthCostUsd);

    public string CompactMonthTokensText => UsageFormatter.FormatCompactTokenCount(MonthTokensCount);

    public bool ShowsCost => HasCostData && !ProviderId.Equals("copilot", StringComparison.OrdinalIgnoreCase);

    public string UsageDetails
    {
        get
        {
            var lines = new List<string> { StatusSummary };
            AddWindowTooltipLine(lines, SessionBarLabel, SessionUsageLabel, SessionResetText);
            AddWindowTooltipLine(lines, WeekBarLabel, WeekUsageLabel, WeekResetText);

            if (!string.IsNullOrWhiteSpace(SessionPaceText))
            {
                lines.Add($"{SessionBarLabel}: {SessionPaceText}");
            }

            if (!string.IsNullOrWhiteSpace(WeekPaceText))
            {
                lines.Add($"{WeekBarLabel}: {WeekPaceText}");
            }

            if (!string.IsNullOrWhiteSpace(ExtraUsageLabel))
            {
                lines.Add(ExtraUsageLabel);
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public string OverviewTooltip
    {
        get
        {
            var title = string.IsNullOrWhiteSpace(PlanText) ? DisplayName : $"{DisplayName} ({PlanText})";
            var details = $"{title}{Environment.NewLine}{UsageDetails}";
            if (!ShowsCost)
            {
                return details;
            }

            return $"{details}{Environment.NewLine}" +
                   $"Today: {UsageFormatter.FormatCurrency(TodayCostUsd)} ({UsageFormatter.FormatTokenCount(TodayTokensCount)} tokens){Environment.NewLine}" +
                   $"Last 7 days: {UsageFormatter.FormatCurrency(WeekCostUsd)} ({UsageFormatter.FormatTokenCount(WeekTokensCount)} tokens){Environment.NewLine}" +
                   $"Last 30 days: {UsageFormatter.FormatCurrency(MonthCostUsd)} ({UsageFormatter.FormatTokenCount(MonthTokensCount)} tokens)";
        }
    }

    private static void AddWindowTooltipLine(List<string> lines, string label, string usageLabel, string resetText)
    {
        var hasUsage = !string.IsNullOrWhiteSpace(usageLabel) && usageLabel != "--";
        var hasReset = !string.IsNullOrWhiteSpace(resetText);
        if (!hasUsage && !hasReset)
        {
            return;
        }

        if (hasUsage && hasReset)
        {
            lines.Add($"{label}: {usageLabel} ({resetText})");
        }
        else if (hasUsage)
        {
            lines.Add($"{label}: {usageLabel}");
        }
        else
        {
            lines.Add($"{label}: {resetText}");
        }
    }

    public void ApplyReading(ProviderReading reading)
    {
        if (ReferenceEquals(_reading, reading))
        {
            return;
        }

        _reading = reading;
        StatusSummary = FormatStatusSummary(reading);
        PlanText = reading.Identity?.Plan ?? string.Empty;
        NeedsSignIn = reading.Alert == ReadingAlert.SignInRequired;
        StatusBadge = reading switch
        {
            { Alert: ReadingAlert.SignInRequired } => "Sign in",
            { Alert: ReadingAlert.CheckInProgress } => "Checking",
            { Usage: null } => "Unavailable",
            { Alert: ReadingAlert.QuotaUnavailable, Usage: { SessionUsed: null, WeekUsed: null } } => "Unavailable",
            { Alert: ReadingAlert.QuotaUnavailable } => "Stale",
            _ => string.Empty
        };
        PopulateSessionMetrics(reading);
        PopulateWeekMetrics(reading);
        PopulateExtraUsage(reading);
        PopulateCostData(reading);
        OnPropertyChanged(string.Empty);
    }

    private void PopulateSessionMetrics(ProviderReading reading)
    {
        SessionProgress = 0;
        SessionUsageLabel = "--";
        SessionResetText = string.Empty;
        SessionPaceText = string.Empty;
        var usage = reading.Usage;
        if (usage is null)
        {
            return;
        }

        // No session data or window while weekly data exists means the provider
        // reports no session limit (e.g. OpenAI temporarily suspending the
        // 5-hour window) — say so instead of showing an empty 0% bar.
        if (usage.SessionUsed is null && usage.SessionLimit is null && usage.SessionWindow is null && usage.WeekWindow is not null)
        {
            SessionUsageLabel = "No limit";
            return;
        }

        if (usage.SessionUsed is null && usage.SessionLimit is null && usage.SessionWindow is null)
        {
            return;
        }

        var usedPercent = CalculateUsedPercent(usage.SessionUsed, usage.SessionLimit);
        SessionProgress = usedPercent / 100.0;
        SessionUsageLabel = FormatUsageLabel(usedPercent, usage.SessionUsed, usage.SessionLimit);

        // Reset text
        if (usage.SessionWindow?.ResetsAt is { } sessionResets)
        {
            SessionResetText = $"Resets {UsageFormatter.ResetCountdown(sessionResets)}";

            // Pace needs a real percentage; raw log token counts have no known limit.
            var pace = usage.SessionLimit is null
                ? null
                : UsagePace.Calculate(
                    usedPercent,
                    sessionResets,
                    usage.SessionWindow.Duration);

            if (pace is not null)
            {
                SessionPaceText = UsageFormatter.FormatPace(pace) ?? string.Empty;
            }
        }
    }

    private void PopulateWeekMetrics(ProviderReading reading)
    {
        WeekProgress = 0;
        WeekUsageLabel = "--";
        WeekResetText = string.Empty;
        WeekPaceText = string.Empty;
        var usage = reading.Usage;
        if (usage is null || (usage.WeekUsed is null && usage.WeekLimit is null && usage.WeekWindow is null))
        {
            return;
        }

        var usedPercent = CalculateUsedPercent(usage.WeekUsed, usage.WeekLimit);
        WeekProgress = usedPercent / 100.0;
        WeekUsageLabel = FormatUsageLabel(usedPercent, usage.WeekUsed, usage.WeekLimit);

        // Reset text
        if (usage.WeekWindow?.ResetsAt is { } weekResets)
        {
            WeekResetText = $"Resets {UsageFormatter.ResetCountdown(weekResets)}";

            // Pace needs a real percentage; raw log token counts have no known limit.
            var pace = usage.WeekLimit is null
                ? null
                : UsagePace.Calculate(
                    usedPercent,
                    weekResets,
                    usage.WeekWindow.Duration);

            if (pace is not null)
            {
                WeekPaceText = UsageFormatter.FormatPace(pace) ?? string.Empty;
            }
        }
    }

    private void PopulateExtraUsage(ProviderReading reading)
    {
        ExtraUsageLabel = string.Empty;
        var bucket = reading.Usage?.SpendingBucket;
        if (bucket is null)
        {
            return;
        }

        switch (bucket.Kind)
        {
            case BucketKind.OverageSpend:
                // Claude-style: show spent / ceiling
                ExtraUsageLabel = $"Overage: {bucket.CurrencySymbol}{bucket.Consumed:F2} / {bucket.CurrencySymbol}{bucket.Ceiling:F2}";
                break;

            case BucketKind.PrepaidBalance:
                // Codex-style: show remaining balance
                ExtraUsageLabel = $"Balance: {bucket.CurrencySymbol}{bucket.Available:F2} remaining";
                break;
        }
    }

    private void PopulateCostData(ProviderReading reading)
    {
        var consumption = reading.Usage?.Consumption;
        if (consumption is null || (consumption.TodayTokens.TotalConsumed == 0 && consumption.RollingWindowTokens.TotalConsumed == 0))
        {
            HasCostData = false;
            TodayCostUsd = WeekCostUsd = MonthCostUsd = 0;
            TodayTokensCount = WeekTokensCount = MonthTokensCount = 0;
            return;
        }

        HasCostData = true;

        // Today's consumption
        var todayTokens = consumption.TodayTokens.TotalConsumed;
        var todayCost = consumption.TodayCostUsd;
        TodayTokensCount = todayTokens;
        TodayCostUsd = todayCost;

        var today = DateOnly.FromDateTime(DateTime.Now);
        var weekStart = today.AddDays(-6);
        var weekSlices = consumption.DailyBreakdown
            .Where(slice => slice.Period >= weekStart && slice.Period <= today)
            .ToList();
        var weekCost = weekSlices.Count > 0
            ? weekSlices.Sum(slice => slice.ComputedCostUsd)
            : todayCost;
        var weekTokens = weekSlices.Count > 0
            ? weekSlices.Aggregate(TokenLedger.Empty, (acc, slice) => acc.Combine(slice.Tokens)).TotalConsumed
            : todayTokens;
        WeekTokensCount = weekTokens;
        WeekCostUsd = weekCost;

        // Rolling window consumption
        var windowTokens = consumption.RollingWindowTokens.TotalConsumed;
        var windowCost = consumption.RollingWindowCostUsd;
        MonthTokensCount = windowTokens;
        MonthCostUsd = windowCost;
    }

    private static double CalculateUsedPercent(long? used, long? limit)
    {
        if (used is null)
        {
            return 0;
        }

        // If limit is 100, the "used" value IS the percentage directly
        // This happens when we get percentage data from CLI probe
        if (limit == 100)
        {
            return Math.Clamp(used.Value, 0, 100);
        }

        if (limit is null || limit <= 0)
        {
            return 0;
        }

        return Math.Clamp((double)used.Value / limit.Value * 100, 0, 100);
    }

    private static string FormatCompactUsage(string usageLabel)
    {
        if (string.IsNullOrWhiteSpace(usageLabel))
        {
            return "--";
        }

        const string usedSuffix = " used";
        if (usageLabel.EndsWith(usedSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return usageLabel[..^usedSuffix.Length];
        }

        const string tokensSuffix = " tokens";
        if (usageLabel.EndsWith(tokensSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return usageLabel[..^tokensSuffix.Length];
        }

        return usageLabel;
    }

    private static string FormatCompactReset(string resetText)
    {
        if (string.IsNullOrWhiteSpace(resetText))
        {
            return string.Empty;
        }

        const string resetsInPrefix = "Resets in ";
        if (resetText.StartsWith(resetsInPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return resetText[resetsInPrefix.Length..];
        }

        const string resetsPrefix = "Resets ";
        if (resetText.StartsWith(resetsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return resetText[resetsPrefix.Length..];
        }

        return resetText;
    }

    private static string FormatUsageLabel(double usedPercent, long? used, long? limit)
    {
        if (used is null || used == 0)
        {
            return "0% used";
        }

        // Log-based fallback: raw token counts with no known limit, so no percentage exists.
        if (limit is null)
        {
            return $"{UsageFormatter.FormatTokenCount(used.Value)} tokens";
        }

        return $"{(int)Math.Round(usedPercent)}% used";
    }

    private static string FormatStatusSummary(ProviderReading reading)
    {
        if (reading.StatusSummary is not null)
        {
            return reading.StatusSummary;
        }

        return reading.Source switch
        {
            ReadingSource.LocalLog => $"Updated {UsageFormatter.FormatRelativeTime(reading.CapturedAt)}",
            ReadingSource.Api => "API",
            ReadingSource.Cli => "CLI",
            _ => "No data"
        };
    }
}
