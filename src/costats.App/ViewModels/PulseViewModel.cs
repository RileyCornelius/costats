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
    private static readonly string[] TabProviderIds = [
        ProviderCatalog.Claude.ProviderId,
        ProviderCatalog.Codex.ProviderId,
        ProviderCatalog.Copilot.ProviderId,
        ProviderCatalog.Cursor.ProviderId,
        ProviderCatalog.Antigravity.ProviderId,
    ];

    private readonly IPulseOrchestrator _orchestrator;
    private readonly AppSettings _settings;
    private readonly IDisposable _subscription;
    private readonly Dictionary<string, string> _displayNames;
    private readonly HashSet<string> _expandedProviderIds = new(StringComparer.OrdinalIgnoreCase);

    public PulseViewModel(IPulseOrchestrator orchestrator, AppSettings settings, IEnumerable<ISignalSource> sources)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        displayMode = settings.WidgetDisplayMode;
        _displayNames = sources
            .Select(source => source.Profile)
            .GroupBy(profile => profile.ProviderId)
            .ToDictionary(group => group.Key, group => group.First().DisplayName, StringComparer.OrdinalIgnoreCase);

        claude = ProviderPulseViewModel.CreatePlaceholder(ProviderCatalog.Claude.ProviderId, GetDisplayName(ProviderCatalog.Claude.ProviderId, ProviderCatalog.Claude.DisplayName));
        codex = ProviderPulseViewModel.CreatePlaceholder(ProviderCatalog.Codex.ProviderId, GetDisplayName(ProviderCatalog.Codex.ProviderId, ProviderCatalog.Codex.DisplayName));
        copilot = ProviderPulseViewModel.CreatePlaceholder(ProviderCatalog.Copilot.ProviderId, GetDisplayName(ProviderCatalog.Copilot.ProviderId, ProviderCatalog.Copilot.DisplayName));
        cursor = ProviderPulseViewModel.CreatePlaceholder(ProviderCatalog.Cursor.ProviderId, GetDisplayName(ProviderCatalog.Cursor.ProviderId, ProviderCatalog.Cursor.DisplayName));
        antigravity = ProviderPulseViewModel.CreatePlaceholder(ProviderCatalog.Antigravity.ProviderId, GetDisplayName(ProviderCatalog.Antigravity.ProviderId, ProviderCatalog.Antigravity.DisplayName));

        Providers = new ObservableCollection<ProviderPulseViewModel>();
        SyncEnabledProviders();
        SyncProviderOrder();
        selectedTabIndex = FirstAvailableTabIndex;
        RebuildEnabledProviders();
        _subscription = orchestrator.PulseStream.Subscribe(this);
    }

    public ObservableCollection<ProviderPulseViewModel> Providers { get; }

    [ObservableProperty]
    private WidgetDisplayMode displayMode;

    public bool IsTabbedMode => DisplayMode == WidgetDisplayMode.Tabbed;

    public bool IsOverviewMode => DisplayMode == WidgetDisplayMode.Overview;

    public double WidgetWidth => 360.0;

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
    private string lastUpdated = "Never";

    /// <summary>
    /// Provider ids in the order the tabs appear, as arranged in Settings.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<string> tabOrder = TabProviderIds;

    [ObservableProperty]
    private ProviderPulseViewModel claude;

    [ObservableProperty]
    private ProviderPulseViewModel codex;

    [ObservableProperty]
    private ProviderPulseViewModel copilot;

    [ObservableProperty]
    private ProviderPulseViewModel cursor;

    [ObservableProperty]
    private ProviderPulseViewModel antigravity;

    [ObservableProperty]
    private string updatedLabel = "Updated never";

    [ObservableProperty]
    private int selectedTabIndex;

    [ObservableProperty]
    private bool isRefreshing = true; // Start true to show spinner on initial load

    /// <summary>
    /// False until the first reading for an enabled provider arrives; the widget shows a full loading state until then.
    /// </summary>
    [ObservableProperty]
    private bool hasLoaded;

    [ObservableProperty]
    private bool isClaudeEnabled;

    [ObservableProperty]
    private bool isCodexEnabled;

    [ObservableProperty]
    private bool isCopilotEnabled;

    [ObservableProperty]
    private bool isCursorEnabled;

    [ObservableProperty]
    private bool isAntigravityEnabled;

    /// <summary>
    /// Returns the currently selected provider based on tab index.
    /// </summary>
    public ProviderPulseViewModel SelectedProvider => GetProviderForTabIndex(AvailableTabIndex);

    private ProviderPulseViewModel GetProviderForTabIndex(int index) => index switch
    {
        1 => Codex,
        2 => Copilot,
        3 => Cursor,
        4 => Antigravity,
        _ => Claude
    };

    private int AvailableTabIndex => IsTabAvailable(SelectedTabIndex) ? SelectedTabIndex : FirstAvailableTabIndex;

    private int FirstAvailableTabIndex =>
        TabOrder.Select(id => Array.IndexOf(TabProviderIds, id)).FirstOrDefault(IsTabAvailable);

    private bool IsTabAvailable(int index) => index switch
    {
        0 => IsClaudeEnabled,
        1 => IsCodexEnabled,
        2 => IsCopilotEnabled,
        3 => IsCursorEnabled,
        4 => IsAntigravityEnabled,
        _ => false
    };

    /// <summary>
    /// Returns the provider ID for the currently selected tab.
    /// </summary>
    public string SelectedProviderId => TabProviderIds[AvailableTabIndex];

    public void SelectFirstAvailableTab() => SelectedTabIndex = FirstAvailableTabIndex;

    public void ToggleProviderExpanded(ProviderPulseViewModel? provider)
    {
        if (provider is null || !provider.ShowsCost)
        {
            return;
        }

        if (!_expandedProviderIds.Remove(provider.ProviderId))
        {
            _expandedProviderIds.Add(provider.ProviderId);
        }

        SyncExpandedState();
    }

    private void SyncExpandedState()
    {
        Claude.IsExpanded = Claude.ShowsCost && _expandedProviderIds.Contains(Claude.ProviderId);
        Codex.IsExpanded = Codex.ShowsCost && _expandedProviderIds.Contains(Codex.ProviderId);
        Copilot.IsExpanded = Copilot.ShowsCost && _expandedProviderIds.Contains(Copilot.ProviderId);
        Cursor.IsExpanded = Cursor.ShowsCost && _expandedProviderIds.Contains(Cursor.ProviderId);
        Antigravity.IsExpanded = Antigravity.ShowsCost && _expandedProviderIds.Contains(Antigravity.ProviderId);
    }

    public void SyncSettings()
    {
        SyncEnabledProviders();
        SyncProviderOrder();
        if (!IsTabAvailable(SelectedTabIndex))
        {
            SelectFirstAvailableTab();
        }

        RebuildEnabledProviders();
        OnPropertyChanged(nameof(SelectedProvider));
    }

    private string GetDisplayName(string providerId, string fallback) =>
        _displayNames.TryGetValue(providerId, out var name) ? name : fallback;

    private void SyncProviderOrder()
    {
        var order = ProviderOrder.Apply(TabProviderIds, _settings.ProviderOrder);
        if (!order.SequenceEqual(TabOrder))
        {
            TabOrder = order;
        }
    }

    private void SyncEnabledProviders()
    {
        IsClaudeEnabled = _settings.ClaudeEnabled;
        IsCodexEnabled = _settings.CodexEnabled;
        IsCopilotEnabled = _settings.CopilotEnabled;
        IsCursorEnabled = _settings.CursorEnabled;
        IsAntigravityEnabled = _settings.AntigravityEnabled;
    }

    private void RebuildEnabledProviders()
    {
        var enabled = TabOrder
            .Select(id => Array.IndexOf(TabProviderIds, id))
            .Where(IsTabAvailable)
            .Select(GetProviderForTabIndex)
            .ToList();

        if (_expandedProviderIds.Count > 0)
        {
            var expandableIds = enabled
                .Where(p => p.ShowsCost)
                .Select(p => p.ProviderId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _expandedProviderIds.IntersectWith(expandableIds);
        }

        SyncExpandedState();

        if (Providers.Count == enabled.Count)
        {
            for (var i = 0; i < enabled.Count; i++)
            {
                if (!ReferenceEquals(Providers[i], enabled[i]))
                {
                    Providers[i] = enabled[i];
                }
            }
        }
        else
        {
            Providers.Clear();
            foreach (var provider in enabled)
            {
                Providers.Add(provider);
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

    partial void OnDisplayModeChanged(WidgetDisplayMode value)
    {
        OnPropertyChanged(nameof(IsTabbedMode));
        OnPropertyChanged(nameof(IsOverviewMode));
        OnPropertyChanged(nameof(WidgetWidth));
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedProvider));
        OnPropertyChanged(nameof(SelectedProviderId));
    }

    /// <summary>
    /// Silently refresh the currently visible provider(s) when the widget opens.
    /// </summary>
    public async Task RefreshForOpenSilentlyAsync()
    {
        if (!IsOverviewMode)
        {
            await RefreshSelectedProviderSilentlyAsync();
            return;
        }

        var enabledIds = Enumerable.Range(0, TabProviderIds.Length)
            .Where(IsTabAvailable)
            .Select(index => TabProviderIds[index])
            .ToList();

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

    /// <summary>
    /// Silently refresh the currently selected provider (no loading indicator).
    /// </summary>
    public async Task RefreshSelectedProviderSilentlyAsync()
    {
        try
        {
            await _orchestrator.RefreshProviderAsync(SelectedProviderId, CancellationToken.None);
        }
        catch
        {
            // Silent refresh failures are non-blocking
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
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            SyncEnabledProviders();
            SyncProviderOrder();
            if (!IsTabAvailable(SelectedTabIndex))
            {
                SelectFirstAvailableTab();
            }

            IsRefreshing = value.IsRefreshing;

            // Only update provider data if we have providers (keep last state during refresh)
            if (value.Providers.Count > 0)
            {
                ProviderPulseViewModel? newCodex = null;
                ProviderPulseViewModel? newClaude = null;
                ProviderPulseViewModel? newCopilot = null;
                ProviderPulseViewModel? newCursor = null;
                ProviderPulseViewModel? newAntigravity = null;

                foreach (var (providerId, reading) in value.Providers)
                {
                    var tabIndex = Array.FindIndex(TabProviderIds, id => id.Equals(providerId, StringComparison.OrdinalIgnoreCase));
                    if (tabIndex >= 0 && !IsTabAvailable(tabIndex))
                    {
                        continue;
                    }

                    var displayName = GetDisplayName(providerId, providerId);
                    var vm = ProviderPulseViewModel.FromReading(reading, displayName);

                    switch (tabIndex)
                    {
                        case 0: newClaude = vm; break;
                        case 1: newCodex = vm; break;
                        case 2: newCopilot = vm; break;
                        case 3: newCursor = vm; break;
                        case 4: newAntigravity = vm; break;
                    }
                }

                if (newCodex is not null) Codex = newCodex;
                if (newClaude is not null) Claude = newClaude;
                if (newCopilot is not null) Copilot = newCopilot;
                if (newCursor is not null) Cursor = newCursor;
                if (newAntigravity is not null) Antigravity = newAntigravity;
                if (newClaude is not null || newCodex is not null || newCopilot is not null ||
                    newCursor is not null || newAntigravity is not null)
                {
                    HasLoaded = true;
                }
            }

            RebuildEnabledProviders();

            // Only notify SelectedProvider if the reference actually changed
            OnPropertyChanged(nameof(SelectedProvider));

            var localRefresh = value.LastRefresh.ToLocalTime();
            LastUpdated = localRefresh.ToString("g");
            UpdatedLabel = $"Updated {localRefresh:t}";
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
