using costats.App.ViewModels;
using costats.Core.Pulse;
using Xunit;

namespace costats.Tests.Settings;

public sealed class ProviderStatusTests
{
    private static readonly UsagePulse CostOnlyUsage = new(
        "copilot", DateTimeOffset.UtcNow, null, null, null, null, null, null, null, null);

    [Fact]
    public void QuotaUnavailable_WithCostOnlyUsage_WarnsWithSummary()
    {
        var (kind, text) = Evaluate(Reading(CostOnlyUsage, "Copilot API returned 500", ReadingAlert.QuotaUnavailable));

        Assert.Equal(ProviderStatusKind.Warn, kind);
        Assert.Equal("Copilot API returned 500", text);
    }

    [Fact]
    public void QuotaUnavailable_WithoutSummary_FallsBackToGenericWarning()
    {
        var (kind, text) = Evaluate(Reading(CostOnlyUsage, null, ReadingAlert.QuotaUnavailable));

        Assert.Equal(ProviderStatusKind.Warn, kind);
        Assert.Equal("Usage unavailable", text);
    }

    [Fact]
    public void HealthyReading_IsConnectedWithPlan()
    {
        var (kind, text) = Evaluate(Reading(CostOnlyUsage, "Updated just now", ReadingAlert.None, plan: "Pro"));

        Assert.Equal(ProviderStatusKind.Ok, kind);
        Assert.Equal("Connected · Pro", text);
    }

    [Fact]
    public void HealthyReading_WithoutPlan_IsConnected()
    {
        var (kind, text) = Evaluate(Reading(CostOnlyUsage, null, ReadingAlert.None));

        Assert.Equal(ProviderStatusKind.Ok, kind);
        Assert.Equal("Connected", text);
    }

    [Fact]
    public void SignInRequired_Warns()
    {
        var (kind, text) = Evaluate(Reading(null, "Sign in again", ReadingAlert.SignInRequired));

        Assert.Equal(ProviderStatusKind.Warn, kind);
        Assert.Equal("Sign in again", text);
    }

    [Fact]
    public void MissingUsage_Warns()
    {
        var (kind, text) = Evaluate(Reading(null, "No data", ReadingAlert.None));

        Assert.Equal(ProviderStatusKind.Warn, kind);
        Assert.Equal("No data", text);
    }

    [Fact]
    public void Guard_TakesPrecedence()
    {
        var (kind, text) = ProviderStatus.Evaluate(true, false, false, false, false, null);

        Assert.Equal(ProviderStatusKind.Warn, kind);
        Assert.Equal(ProviderStatus.GuardMessage, text);
    }

    [Fact]
    public void Disabled_ShowsOff()
    {
        var (kind, text) = ProviderStatus.Evaluate(false, false, true, false, false, null);

        Assert.Equal(ProviderStatusKind.Off, kind);
        Assert.Equal("Off", text);
    }

    [Fact]
    public void RequiredTokenMissing_Warns()
    {
        var (kind, text) = ProviderStatus.Evaluate(false, true, true, false, false, null);

        Assert.Equal(ProviderStatusKind.Warn, kind);
        Assert.Equal("Token required", text);
    }

    [Fact]
    public void RefreshingOrNoReading_IsBusy()
    {
        var reading = Reading(CostOnlyUsage, null, ReadingAlert.None);

        Assert.Equal(ProviderStatusKind.Busy, ProviderStatus.Evaluate(false, true, false, false, true, reading).Kind);
        Assert.Equal(ProviderStatusKind.Busy, ProviderStatus.Evaluate(false, true, false, false, false, null).Kind);
    }

    private static (ProviderStatusKind Kind, string Text) Evaluate(ProviderReading reading) =>
        ProviderStatus.Evaluate(false, true, false, false, false, reading);

    private static ProviderReading Reading(UsagePulse? usage, string? summary, ReadingAlert alert, string? plan = null) => new(
        usage,
        new IdentityCard("copilot", "Copilot", null, null, plan, "Token"),
        summary,
        DateTimeOffset.UtcNow,
        ReadingConfidence.Medium,
        ReadingSource.Api,
        alert);
}
