using CommunityToolkit.Mvvm.ComponentModel;
using costats.Core.Pulse;

namespace costats.App.ViewModels;

public sealed partial class ProviderPulseViewModel : ObservableObject
{
    [ObservableProperty]
    private string providerId = string.Empty;

    [ObservableProperty]
    private string displayName = string.Empty;

    [ObservableProperty]
    private string statusSummary = "No data";

    [ObservableProperty]
    private string planText = string.Empty;

    // True when the provider's login is expired/missing — drives the prominent warning treatment.
    [ObservableProperty]
    private bool needsSignIn;

    [ObservableProperty]
    private bool isExpanded;

    // Session metrics
    [ObservableProperty]
    private double sessionProgress;

    [ObservableProperty]
    private string sessionUsageLabel = "--";

    [ObservableProperty]
    private string sessionResetText = string.Empty;

    [ObservableProperty]
    private string sessionPaceText = string.Empty;

    [ObservableProperty]
    private double sessionPaceProgress;

    [ObservableProperty]
    private bool sessionPaceOnTop;

    // Weekly metrics
    [ObservableProperty]
    private double weekProgress;

    [ObservableProperty]
    private string weekUsageLabel = "--";

    [ObservableProperty]
    private string weekResetText = string.Empty;

    [ObservableProperty]
    private string weekPaceText = string.Empty;

    [ObservableProperty]
    private double weekPaceProgress;

    [ObservableProperty]
    private bool weekPaceOnTop;

    // Extra usage / Credits
    [ObservableProperty]
    private string extraUsageLabel = "--";

    [ObservableProperty]
    private double extraUsageProgress;

    [ObservableProperty]
    private bool hasExtraUsage;

    // Cost tracking
    [ObservableProperty]
    private string todayCostText = "--";

    [ObservableProperty]
    private string weekCostText = "--";

    [ObservableProperty]
    private string monthCostText = "--";

    [ObservableProperty]
    private bool hasCostData;

    // Token tracking
    [ObservableProperty]
    private string todayTokensText = "--";

    [ObservableProperty]
    private string weekTokensText = "--";

    [ObservableProperty]
    private string monthTokensText = "--";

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

    public string OverviewTooltip
    {
        get
        {
            var lines = new List<string>();
            var title = string.IsNullOrWhiteSpace(PlanText) ? DisplayName : $"{DisplayName} ({PlanText})";
            if (!string.IsNullOrWhiteSpace(title))
            {
                lines.Add(title);
            }

            if (!string.IsNullOrWhiteSpace(StatusSummary))
            {
                lines.Add(StatusSummary);
            }

            AddWindowTooltipLine(lines, SessionBarLabel, SessionUsageLabel, SessionResetText);
            AddWindowTooltipLine(lines, WeekBarLabel, WeekUsageLabel, WeekResetText);

            if (!string.IsNullOrWhiteSpace(WeekPaceText))
            {
                lines.Add(WeekPaceText);
            }

            if (ShowsCost)
            {
                lines.Add($"Today: {TodayCostText} ({TodayTokensText} tokens)");
                lines.Add($"Last 7 days: {WeekCostText} ({WeekTokensText} tokens)");
                lines.Add($"Last 30 days: {MonthCostText} ({MonthTokensText} tokens)");
            }

            return string.Join(Environment.NewLine, lines);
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

    // Legacy properties for compatibility
    [ObservableProperty]
    private string sessionText = "--";

    [ObservableProperty]
    private string weekText = "--";

    [ObservableProperty]
    private string creditsText = "--";

    public static ProviderPulseViewModel CreatePlaceholder(string providerId, string displayName)
    {
        return new ProviderPulseViewModel
        {
            ProviderId = providerId,
            DisplayName = displayName
        };
    }

    public static ProviderPulseViewModel FromReading(ProviderReading reading, string displayNameFallback)
    {
        var vm = new ProviderPulseViewModel
        {
            ProviderId = reading.Usage?.ProviderId ?? reading.Identity?.ProviderId ?? displayNameFallback,
            DisplayName = displayNameFallback,
            StatusSummary = FormatStatusSummary(reading),
            PlanText = reading.Identity?.Plan ?? string.Empty,
            NeedsSignIn = reading.Alert == ReadingAlert.SignInRequired
        };

        PopulateSessionMetrics(vm, reading);
        PopulateWeekMetrics(vm, reading);
        PopulateExtraUsage(vm, reading);
        PopulateCostData(vm, reading);

        // Legacy fields
        vm.SessionText = FormatUsageRatio(reading.Usage?.SessionUsed, reading.Usage?.SessionLimit);
        vm.WeekText = FormatUsageRatio(reading.Usage?.WeekUsed, reading.Usage?.WeekLimit);
        vm.CreditsText = reading.Usage?.SpendingBucket?.Available.ToString("0.##") ?? "--";

        return vm;
    }

    private static void PopulateSessionMetrics(ProviderPulseViewModel vm, ProviderReading reading)
    {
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
            vm.SessionUsageLabel = "No limit";
            return;
        }

        if (usage.SessionUsed is null && usage.SessionLimit is null && usage.SessionWindow is null)
        {
            return;
        }

        var usedPercent = CalculateUsedPercent(usage.SessionUsed, usage.SessionLimit);
        vm.SessionProgress = usedPercent / 100.0;
        vm.SessionUsageLabel = FormatUsageLabel(usedPercent, usage.SessionUsed, usage.SessionLimit);

        // Reset text
        if (usage.SessionWindow?.ResetsAt is { } sessionResets)
        {
            vm.SessionResetText = $"Resets {UsageFormatter.ResetCountdown(sessionResets)}";

            // Pace needs a real percentage; raw log token counts have no known limit.
            var pace = usage.SessionLimit is null
                ? null
                : UsagePace.Calculate(
                    usedPercent,
                    sessionResets,
                    usage.SessionWindow.Duration);

            if (pace is not null)
            {
                vm.SessionPaceText = UsageFormatter.FormatPace(pace) ?? string.Empty;
                vm.SessionPaceProgress = pace.ExpectedUsedPercent / 100.0;
                vm.SessionPaceOnTop = pace.DeltaPercent < 0; // Behind = pace marker above actual
            }
        }
    }

    private static void PopulateWeekMetrics(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var usage = reading.Usage;
        if (usage is null || (usage.WeekUsed is null && usage.WeekLimit is null && usage.WeekWindow is null))
        {
            return;
        }

        var usedPercent = CalculateUsedPercent(usage.WeekUsed, usage.WeekLimit);
        vm.WeekProgress = usedPercent / 100.0;
        vm.WeekUsageLabel = FormatUsageLabel(usedPercent, usage.WeekUsed, usage.WeekLimit);

        // Reset text
        if (usage.WeekWindow?.ResetsAt is { } weekResets)
        {
            vm.WeekResetText = $"Resets {UsageFormatter.ResetCountdown(weekResets)}";

            // Pace needs a real percentage; raw log token counts have no known limit.
            var pace = usage.WeekLimit is null
                ? null
                : UsagePace.Calculate(
                    usedPercent,
                    weekResets,
                    usage.WeekWindow.Duration);

            if (pace is not null)
            {
                vm.WeekPaceText = UsageFormatter.FormatPace(pace) ?? string.Empty;
                vm.WeekPaceProgress = pace.ExpectedUsedPercent / 100.0;
                vm.WeekPaceOnTop = pace.DeltaPercent < 0;
            }
        }
    }

    private static void PopulateExtraUsage(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var bucket = reading.Usage?.SpendingBucket;
        if (bucket is null)
        {
            vm.HasExtraUsage = false;
            vm.ExtraUsageLabel = "--";
            return;
        }

        vm.HasExtraUsage = true;

        switch (bucket.Kind)
        {
            case BucketKind.OverageSpend:
                // Claude-style: show spent / ceiling
                vm.ExtraUsageLabel = $"Overage: {bucket.CurrencySymbol}{bucket.Consumed:F2} / {bucket.CurrencySymbol}{bucket.Ceiling:F2}";
                vm.ExtraUsageProgress = bucket.FillRatio;
                break;

            case BucketKind.PrepaidBalance:
                // Codex-style: show remaining balance
                vm.ExtraUsageLabel = $"Balance: {bucket.CurrencySymbol}{bucket.Available:F2} remaining";
                vm.ExtraUsageProgress = 0; // No progress bar for prepaid
                break;
        }
    }

    private static void PopulateCostData(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var consumption = reading.Usage?.Consumption;
        if (consumption is null || (consumption.TodayTokens.TotalConsumed == 0 && consumption.RollingWindowTokens.TotalConsumed == 0))
        {
            vm.HasCostData = false;
            return;
        }

        vm.HasCostData = true;

        // Today's consumption
        var todayTokens = consumption.TodayTokens.TotalConsumed;
        var todayCost = consumption.TodayCostUsd;
        vm.TodayTokensCount = todayTokens;
        vm.TodayCostUsd = todayCost;
        vm.TodayCostText = UsageFormatter.FormatCurrency(todayCost);
        vm.TodayTokensText = UsageFormatter.FormatTokenCount(todayTokens);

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
        vm.WeekTokensCount = weekTokens;
        vm.WeekCostUsd = weekCost;
        vm.WeekCostText = UsageFormatter.FormatCurrency(weekCost);
        vm.WeekTokensText = UsageFormatter.FormatTokenCount(weekTokens);

        // Rolling window consumption
        var windowTokens = consumption.RollingWindowTokens.TotalConsumed;
        var windowCost = consumption.RollingWindowCostUsd;
        vm.MonthTokensCount = windowTokens;
        vm.MonthCostUsd = windowCost;
        vm.MonthCostText = UsageFormatter.FormatCurrency(windowCost);
        vm.MonthTokensText = UsageFormatter.FormatTokenCount(windowTokens);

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

    private static string FormatUsageRatio(long? used, long? limit)
    {
        if (used is null && limit is null)
        {
            return "--";
        }

        if (limit is null)
        {
            return used?.ToString() ?? "--";
        }

        return $"{used ?? 0}/{limit.Value}";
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
