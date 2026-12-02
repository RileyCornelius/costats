using costats.Core.Pulse;

namespace costats.App.ViewModels;

public enum ProviderStatusKind
{
    Off,
    Busy,
    Ok,
    Warn
}

/// <summary>
/// Maps a provider row's settings state and latest reading to the status line shown in Settings.
/// </summary>
internal static class ProviderStatus
{
    internal const string GuardMessage = "Keep at least one provider on";

    internal static (ProviderStatusKind Kind, string Text) Evaluate(
        bool isShowingGuard,
        bool isEnabled,
        bool requiresToken,
        bool hasToken,
        bool isRefreshing,
        ProviderReading? reading)
    {
        if (isShowingGuard)
        {
            return (ProviderStatusKind.Warn, GuardMessage);
        }

        if (!isEnabled)
        {
            return (ProviderStatusKind.Off, "Off");
        }

        if (requiresToken && !hasToken)
        {
            return (ProviderStatusKind.Warn, "Token required");
        }

        if (isRefreshing || reading is null)
        {
            return (ProviderStatusKind.Busy, "Checking…");
        }

        return reading switch
        {
            { Alert: ReadingAlert.CheckInProgress } => (ProviderStatusKind.Busy, "Checking…"),
            { Alert: ReadingAlert.SignInRequired } => (ProviderStatusKind.Warn, reading.StatusSummary ?? "Sign-in expired"),
            { Alert: ReadingAlert.QuotaUnavailable } => (ProviderStatusKind.Warn, reading.StatusSummary ?? "Usage unavailable"),
            { Usage: null } => (ProviderStatusKind.Warn, reading.StatusSummary ?? "No usage data yet"),
            { Identity.Plan: { } plan } when !string.IsNullOrWhiteSpace(plan) => (ProviderStatusKind.Ok, $"Connected · {plan}"),
            _ => (ProviderStatusKind.Ok, "Connected"),
        };
    }
}
