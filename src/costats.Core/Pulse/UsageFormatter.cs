using System.Globalization;

namespace costats.Core.Pulse;

/// <summary>
/// Formatting utilities for usage display.
/// </summary>
public static class UsageFormatter
{
    /// <summary>
    /// Format a countdown description like "in 3h 53m" or "in 2d 5h".
    /// </summary>
    public static string ResetCountdown(DateTimeOffset resetsAt, DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var seconds = Math.Max(0, (resetsAt - currentTime).TotalSeconds);
        if (seconds < 1) return "now";

        var totalMinutes = Math.Max(1, (int)Math.Ceiling(seconds / 60.0));
        var days = totalMinutes / (24 * 60);
        var hours = (totalMinutes / 60) % 24;
        var minutes = totalMinutes % 60;

        if (days > 0)
        {
            if (hours > 0) return $"in {days}d {hours}h";
            return $"in {days}d";
        }
        if (hours > 0)
        {
            if (minutes > 0) return $"in {hours}h {minutes}m";
            return $"in {hours}h";
        }
        return $"in {totalMinutes}m";
    }

    /// <summary>
    /// Format pace information like "42% in reserve · Lasts until reset".
    /// </summary>
    public static string? FormatPace(UsagePace? pace, DateTimeOffset? now = null)
    {
        if (pace is null) return null;

        var left = FormatPaceLeft(pace);
        var right = FormatPaceRight(pace, now);

        if (right is not null)
        {
            return $"Pace: {left} · {right}";
        }
        return $"Pace: {left}";
    }

    private static string FormatPaceLeft(UsagePace pace)
    {
        var deltaValue = (int)Math.Round(Math.Abs(pace.DeltaPercent));
        return pace.Stage switch
        {
            PaceStage.OnTrack => "On pace",
            PaceStage.SlightlyAhead or PaceStage.Ahead or PaceStage.FarAhead => $"{deltaValue}% in deficit",
            PaceStage.SlightlyBehind or PaceStage.Behind or PaceStage.FarBehind => $"{deltaValue}% in reserve",
            _ => "Unknown"
        };
    }

    private static string? FormatPaceRight(UsagePace pace, DateTimeOffset? now)
    {
        if (pace.WillLastToReset) return "Lasts until reset";
        if (pace.EtaUntilExhausted is null) return null;

        var eta = pace.EtaUntilExhausted.Value;
        var etaText = FormatDuration(eta);
        if (etaText == "now") return "Runs out now";
        return $"Runs out in {etaText}";
    }

    /// <summary>
    /// Format a duration like "2h 30m" or "1d 5h".
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        var totalMinutes = (int)Math.Ceiling(duration.TotalMinutes);
        if (totalMinutes < 1) return "now";

        var days = totalMinutes / (24 * 60);
        var hours = (totalMinutes / 60) % 24;
        var minutes = totalMinutes % 60;

        if (days > 0)
        {
            if (hours > 0) return $"{days}d {hours}h";
            return $"{days}d";
        }
        if (hours > 0)
        {
            if (minutes > 0) return $"{hours}h {minutes}m";
            return $"{hours}h";
        }
        return $"{totalMinutes}m";
    }

    /// <summary>
    /// Format a currency amount like "$ 0.04" or "$ 254.24".
    /// </summary>
    public static string FormatCurrency(decimal amount, string currencyCode = "USD")
    {
        return amount.ToString("C2", new CultureInfo("en-US"));
    }

    /// <summary>
    /// Format a currency amount compactly to keep width steady, e.g. "$5.92", "$11.60", "$283.1", "$1.43k".
    /// </summary>
    public static string FormatCompactCurrency(decimal amount)
    {
        var culture = CultureInfo.InvariantCulture;
        var negative = amount < 0;
        var value = Math.Abs(amount);
        var sign = negative ? "-" : string.Empty;

        if (value >= 1_000_000_000m)
        {
            return $"{sign}${FormatThreeDigit((double)(value / 1_000_000_000m), trimTrailingZeros: false, culture)}B";
        }

        if (value >= 1_000_000m)
        {
            var scaled = (double)(value / 1_000_000m);
            if (Math.Round(scaled, 0, MidpointRounding.AwayFromZero) >= 1000)
            {
                return $"{sign}$1.00B";
            }

            return $"{sign}${FormatThreeDigit(scaled, trimTrailingZeros: false, culture)}M";
        }

        if (value >= 1_000m)
        {
            var scaled = (double)(value / 1_000m);
            if (Math.Round(scaled, 0, MidpointRounding.AwayFromZero) >= 1000)
            {
                return $"{sign}$1.00M";
            }

            return $"{sign}${FormatThreeDigit(scaled, trimTrailingZeros: false, culture)}k";
        }

        if (value >= 100m)
        {
            var rounded = Math.Round((double)value, 1, MidpointRounding.AwayFromZero);
            if (rounded >= 1000)
            {
                return $"{sign}$1.00k";
            }

            return $"{sign}${rounded.ToString("0.0", culture)}";
        }

        var smallRounded = Math.Round((double)value, 2, MidpointRounding.AwayFromZero);
        if (smallRounded == 0)
        {
            return "$0.00";
        }

        if (smallRounded >= 100)
        {
            return $"{sign}${smallRounded.ToString("0.0", culture)}";
        }

        return $"{sign}${smallRounded.ToString("0.00", culture)}";
    }

    /// <summary>
    /// Format a token count compactly to at most 3 significant digits, e.g. "920k", "8.4M", "442M", "1.43k", "1.5B".
    /// </summary>
    public static string FormatCompactTokenCount(long tokens)
    {
        var culture = CultureInfo.InvariantCulture;
        var value = Math.Abs(tokens);

        if (value >= 1_000_000_000_000)
        {
            return $"{FormatThreeDigit(value / 1_000_000_000_000.0, trimTrailingZeros: true, culture)}T";
        }

        if (value >= 1_000_000_000)
        {
            var scaled = value / 1_000_000_000.0;
            if (Math.Round(scaled, 0, MidpointRounding.AwayFromZero) >= 1000)
            {
                return "1T";
            }

            return $"{FormatThreeDigit(scaled, trimTrailingZeros: true, culture)}B";
        }

        if (value >= 1_000_000)
        {
            var scaled = value / 1_000_000.0;
            if (Math.Round(scaled, 0, MidpointRounding.AwayFromZero) >= 1000)
            {
                return "1B";
            }

            return $"{FormatThreeDigit(scaled, trimTrailingZeros: true, culture)}M";
        }

        if (value >= 1_000)
        {
            var scaled = value / 1_000.0;
            if (Math.Round(scaled, 0, MidpointRounding.AwayFromZero) >= 1000)
            {
                return "1M";
            }

            return $"{FormatThreeDigit(scaled, trimTrailingZeros: true, culture)}k";
        }

        return value.ToString(culture);
    }

    private static string FormatThreeDigit(double scaled, bool trimTrailingZeros, CultureInfo culture)
    {
        var oneDecimal = trimTrailingZeros ? "0.#" : "0.0";
        var twoDecimals = trimTrailingZeros ? "0.##" : "0.00";

        if (scaled >= 100)
        {
            return Math.Round(scaled, 0, MidpointRounding.AwayFromZero).ToString("0", culture);
        }

        if (scaled >= 10)
        {
            var rounded = Math.Round(scaled, 1, MidpointRounding.AwayFromZero);
            return rounded >= 100 ? rounded.ToString("0", culture) : rounded.ToString(oneDecimal, culture);
        }

        var small = Math.Round(scaled, 2, MidpointRounding.AwayFromZero);
        return small >= 10 ? small.ToString(oneDecimal, culture) : small.ToString(twoDecimals, culture);
    }

    /// <summary>
    /// Format a token count like "15K" or "218M".
    /// </summary>
    public static string FormatTokenCount(long tokens)
    {
        return tokens switch
        {
            >= 1_000_000_000 => $"{tokens / 1_000_000_000.0:0.#}B",
            >= 1_000_000 => $"{tokens / 1_000_000.0:0.#}M",
            >= 1_000 => $"{tokens / 1_000.0:0.#}K",
            _ => tokens.ToString()
        };
    }

    /// <summary>
    /// Format usage percentage like "42% used".
    /// </summary>
    public static string FormatUsagePercent(double usedPercent)
    {
        return $"{(int)Math.Round(usedPercent)}% used";
    }

    /// <summary>
    /// Format a relative time like "Updated just now" or "Updated 5m ago".
    /// </summary>
    public static string FormatRelativeTime(DateTimeOffset timestamp, DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var elapsed = currentTime - timestamp;

        if (elapsed.TotalSeconds < 30) return "just now";
        if (elapsed.TotalMinutes < 1) return "less than a minute ago";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours}h ago";
        return $"{(int)elapsed.TotalDays}d ago";
    }
}
