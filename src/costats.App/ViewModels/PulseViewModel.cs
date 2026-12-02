using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.Application.Pulse;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;

namespace costats.App.ViewModels;

public sealed partial class PulseViewModel : ObservableObject, IObserver<PulseState>, IDisposable
{
    private static readonly ProviderProfile[] ProviderProfiles = [
        ProviderCatalog.Claude,
        ProviderCatalog.Codex,
        ProviderCatalog.Copilot,
        ProviderCatalog.Cursor,
        ProviderCatalog.Antigravity,
    ];
    private static readonly string[] DefaultProviderIds = ProviderProfiles.Select(profile => profile.ProviderId).ToArray();

    private readonly IPulseOrchestrator _orchestrator;
    private readonly AppSettings _settings;
    private readonly IDisposable _subscription;
    private readonly Dictionary<string, ProviderPulseViewModel> _providersById;

    public PulseViewModel(IPulseOrchestrator orchestrator, AppSettings settings, IEnumerable<ISignalSource> sources)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        var displayNames = sources
            .Select(source => source.Profile)
            .GroupBy(profile => profile.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().DisplayName, StringComparer.OrdinalIgnoreCase);

        _providersById = ProviderProfiles.ToDictionary(
            profile => profile.ProviderId,
            profile => new ProviderPulseViewModel(
                profile.ProviderId, displayNames.GetValueOrDefault(profile.ProviderId, profile.DisplayName)),
            StringComparer.OrdinalIgnoreCase);

        Providers = new ObservableCollection<ProviderPulseViewModel>();
        SyncSettings();
        _subscription = orchestrator.PulseStream.Subscribe(this);
    }

    public ObservableCollection<ProviderPulseViewModel> Providers { get; }

    [ObservableProperty]
    private bool hasTotalCostData;

    [ObservableProperty]
    private string compactTotalTodayCostText = "--";

    [ObservableProperty]
    private string compactTotalTodayTokensText = string.Empty;

    [ObservableProperty]
    private string compactTotalMonthCostText = "--";

    [ObservableProperty]
    private string compactTotalMonthTokensText = string.Empty;

    [ObservableProperty]
    private string totalCostTooltip = string.Empty;

    [ObservableProperty]
    private bool isRefreshing = true; // Start true to show spinner on initial load

    [ObservableProperty]
    private bool hasLoaded;

    public void SyncSettings()
    {
        var enabled = ProviderOrder.Apply(DefaultProviderIds, _settings.ProviderOrder)
            .Where(_settings.IsProviderEnabled)
            .Select(id => _providersById[id])
            .ToList();

        for (var index = Providers.Count - 1; index >= 0; index--)
        {
            var provider = Providers[index];
            if (!enabled.Contains(provider))
            {
                provider.IsExpanded = false;
                Providers.RemoveAt(index);
            }
        }

        for (var index = 0; index < enabled.Count; index++)
        {
            var currentIndex = Providers.IndexOf(enabled[index]);
            if (currentIndex < 0)
            {
                Providers.Insert(index, enabled[index]);
            }
            else if (currentIndex != index)
            {
                Providers.Move(currentIndex, index);
            }
        }

        var costProviders = enabled.Where(p => p.ShowsCost).ToList();
        HasTotalCostData = costProviders.Count > 0;
        if (HasTotalCostData)
        {
            var todayCost = costProviders.Sum(p => p.TodayCostUsd);
            var todayTokens = costProviders.Sum(p => p.TodayTokensCount);
            var weekCost = costProviders.Sum(p => p.WeekCostUsd);
            var weekTokens = costProviders.Sum(p => p.WeekTokensCount);
            var monthCost = costProviders.Sum(p => p.MonthCostUsd);
            var monthTokens = costProviders.Sum(p => p.MonthTokensCount);

            var todayCostText = UsageFormatter.FormatCurrency(todayCost);
            var todayTokensText = UsageFormatter.FormatTokenCount(todayTokens);
            var monthCostText = UsageFormatter.FormatCurrency(monthCost);
            var monthTokensText = UsageFormatter.FormatTokenCount(monthTokens);
            CompactTotalTodayCostText = UsageFormatter.FormatCompactCurrency(todayCost);
            CompactTotalTodayTokensText = UsageFormatter.FormatCompactTokenCount(todayTokens);
            CompactTotalMonthCostText = UsageFormatter.FormatCompactCurrency(monthCost);
            CompactTotalMonthTokensText = UsageFormatter.FormatCompactTokenCount(monthTokens);
            TotalCostTooltip =
                $"Today: {todayCostText} ({todayTokensText} tokens){Environment.NewLine}" +
                $"Last 7 days: {UsageFormatter.FormatCurrency(weekCost)} ({UsageFormatter.FormatTokenCount(weekTokens)} tokens){Environment.NewLine}" +
                $"Last 30 days: {monthCostText} ({monthTokensText} tokens)";
        }
        else
        {
            CompactTotalTodayCostText = "--";
            CompactTotalTodayTokensText = string.Empty;
            CompactTotalMonthCostText = "--";
            CompactTotalMonthTokensText = string.Empty;
            TotalCostTooltip = string.Empty;
        }
    }

    public async Task RefreshForOpenSilentlyAsync()
    {
        if (!HasLoaded)
        {
            return;
        }

        var enabledIds = Providers.Select(provider => provider.ProviderId).ToArray();

        foreach (var providerId in enabledIds)
        {
            try
            {
                await _orchestrator.RefreshProviderAsync(providerId, CancellationToken.None);
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        // Show loading indicator immediately for responsive UX
        IsRefreshing = true;
        try
        {
            await _orchestrator.RefreshOnceAsync(RefreshTrigger.Manual, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Log but don't crash - refresh failures should not take down the app
            System.Diagnostics.Debug.WriteLine($"Refresh failed: {ex.Message}");
        }
        finally
        {
            // Ensure loading indicator is hidden even if orchestrator doesn't publish
            IsRefreshing = false;
        }
    }

    public void OnNext(PulseState value)
    {
        // Use BeginInvoke (async) instead of Invoke to avoid blocking the UI thread
        // This allows window deactivation to work even during data updates
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var (providerId, reading) in value.Providers)
            {
                if (_providersById.TryGetValue(providerId, out var provider))
                {
                    provider.ApplyReading(reading);
                }
            }

            SyncSettings();
            if (!HasLoaded)
            {
                HasLoaded = Providers.Any(provider => value.Providers.ContainsKey(provider.ProviderId));
            }

            if (HasLoaded || value.Trigger != RefreshTrigger.Silent)
            {
                IsRefreshing = value.IsRefreshing;
            }
        });
    }

    public void OnError(Exception error)
    {
    }

    public void OnCompleted()
    {
    }

    public void Dispose()
    {
        _subscription.Dispose();
    }
}
