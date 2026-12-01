using costats.Application.Pulse;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Expense;
using costats.Infrastructure.Usage;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers;

public sealed class ClaudeLogSource : ISignalSource
{
    private static readonly TimeSpan SessionDuration = TimeSpan.FromHours(5);
    private static readonly TimeSpan WeekDuration = TimeSpan.FromDays(7);

    private readonly UsageLogScanner _scanner = new();
    private readonly ClaudeOAuthUsageFetcher _oauthFetcher;
    private readonly ClaudeDesktopUsageReader _desktopReader = new();
    private readonly ExpenseAnalyzer _expenseAnalyzer;
    private readonly AppSettings _settings;

    public ClaudeLogSource(ExpenseAnalyzer expenseAnalyzer, AppSettings settings, ILogger<ClaudeLogSource> logger)
    {
        _settings = settings;
        _expenseAnalyzer = expenseAnalyzer;
        _oauthFetcher = new ClaudeOAuthUsageFetcher(configDir: null, logger);
    }

    public ProviderProfile Profile => ProviderCatalog.Claude;

    public async Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        if (!_settings.ClaudeEnabled)
        {
            return new ProviderReading(
                Usage: null,
                Identity: null,
                StatusSummary: "Claude Code disabled in Settings",
                CapturedAt: now,
                Confidence: ReadingConfidence.Low,
                Source: ReadingSource.LocalLog);
        }

        // OAuth is a network call - run in parallel with file I/O
        var oauthTask = _oauthFetcher.FetchAsync(cancellationToken);

        // Log scan and expense analysis both read the same files - run sequentially to halve peak memory
        var logResult = await _scanner.ScanClaudeAsync(cancellationToken).ConfigureAwait(false);
        var consumption = await SafeAnalyzeExpenseAsync(cancellationToken).ConfigureAwait(false);

        // The desktop app records usage without needing the terminal CLI's login, so it
        // covers the common case where only the desktop app is in use.
        var desktopSample = await _desktopReader.ReadLatestAsync(cancellationToken).ConfigureAwait(false);

        var outcome = ClaudeDesktopUsageReader.Merge(
            await oauthTask.ConfigureAwait(false),
            desktopSample,
            _oauthFetcher.GetLastKnownResult(),
            logResult.LatestTimestamp,
            now);
        var oauthResult = outcome.Result;

        if (oauthResult is null && logResult.SessionTokens == 0 && logResult.WeekTokens == 0)
        {
            return ClaudeIdentity.BuildEmptyReading(
                outcome, Profile.ProviderId, Profile.DisplayName, "No Claude usage data available", now);
        }

        // Prefer OAuth data for percentages
        var sessionUsedPercent = oauthResult?.FiveHourUsedPercent;
        var weeklyUsedPercent = oauthResult?.SevenDayUsedPercent;

        var sessionResetsAt = oauthResult?.FiveHourResetsAt ?? CalculateSessionReset(logResult.SessionStart, now);
        var weeklyResetsAt = oauthResult?.SevenDayResetsAt ?? CalculateWeeklyReset(now);

        var sessionWindow = new QuotaWindow(SessionDuration, sessionResetsAt);
        var weekWindow = new QuotaWindow(WeekDuration, weeklyResetsAt);

        // Use percentage data directly when available
        long? sessionUsed;
        long? sessionLimit;
        long? weekUsed;
        long? weekLimit;

        if (sessionUsedPercent is not null)
        {
            // Store percentage directly: used=percentage, limit=100
            sessionUsed = (long)Math.Round(sessionUsedPercent.Value);
            sessionLimit = 100;
        }
        else
        {
            sessionUsed = logResult.SessionTokens > 0 ? logResult.SessionTokens : null;
            sessionLimit = null;
        }

        if (weeklyUsedPercent is not null)
        {
            weekUsed = (long)Math.Round(weeklyUsedPercent.Value);
            weekLimit = 100;
        }
        else
        {
            weekUsed = logResult.WeekTokens > 0 ? logResult.WeekTokens : null;
            weekLimit = null;
        }

        // Build overage spending bucket when available
        MonetaryBucket? spendingBucket = null;
        if (oauthResult is { OverageEnabled: true, OverageSpentUsd: not null, OverageCeilingUsd: not null })
        {
            spendingBucket = MonetaryBucket.ForOverageSpend(
                (decimal)oauthResult.OverageSpentUsd.Value,
                (decimal)oauthResult.OverageCeilingUsd.Value);
        }

        var usage = new UsagePulse(
            ProviderId: Profile.ProviderId,
            CapturedAt: oauthResult?.FetchedAt ?? logResult.LatestTimestamp ?? now,
            SessionUsed: sessionUsed,
            SessionLimit: sessionLimit,
            WeekUsed: weekUsed,
            WeekLimit: weekLimit,
            SpendingBucket: spendingBucket,
            Consumption: consumption,
            SessionWindow: sessionWindow,
            WeekWindow: weekWindow);

        var planText = ClaudeIdentity.FormatPlan(outcome.SubscriptionType);
        var source = oauthResult is not null ? ReadingSource.Api : ReadingSource.LocalLog;
        var (statusSummary, confidence, alert) =
            ClaudeIdentity.ResolveStatus(outcome, oauthResult, logResult.LatestTimestamp, now);

        return new ProviderReading(
            Usage: usage,
            Identity: new IdentityCard(Profile.ProviderId, Profile.DisplayName, null, null, planText, "OAuth"),
            StatusSummary: statusSummary,
            CapturedAt: usage.CapturedAt,
            Confidence: confidence,
            Source: source,
            Alert: alert);
    }

    private static DateTimeOffset? CalculateSessionReset(DateTimeOffset? sessionStart, DateTimeOffset now)
    {
        if (sessionStart is null)
        {
            return now + SessionDuration;
        }

        var elapsed = now - sessionStart.Value;
        if (elapsed >= SessionDuration)
        {
            return now + SessionDuration;
        }

        return sessionStart.Value + SessionDuration;
    }

    private static DateTimeOffset CalculateWeeklyReset(DateTimeOffset now)
    {
        var daysUntilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0 && now.TimeOfDay > TimeSpan.Zero)
        {
            daysUntilMonday = 7;
        }

        var nextMonday = now.Date.AddDays(daysUntilMonday);
        return new DateTimeOffset(nextMonday, TimeSpan.Zero);
    }

    private async Task<ConsumptionDigest?> SafeAnalyzeExpenseAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _expenseAnalyzer.AnalyzeClaudeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Cost analysis failure should not break usage display
            return null;
        }
    }
}
