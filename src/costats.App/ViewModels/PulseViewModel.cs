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

    public PulseViewModel(IPulseOrchestrator orchestrator, AppSettings settings, IEnumerable<ISignalSource> sources)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        SyncEnabledProviders();
        SyncProviderOrder();
        selectedTabIndex = FirstAvailableTabIndex;
        _displayNames = sources
            .Select(source => source.Profile)
            .GroupBy(profile => profile.ProviderId)
            .ToDictionary(group => group.Key, group => group.First().DisplayName, StringComparer.OrdinalIgnoreCase);

        Providers = new ObservableCollection<ProviderPulseViewModel>();
        _subscription = orchestrator.PulseStream.Subscribe(this);
    }

    public ObservableCollection<ProviderPulseViewModel> Providers { get; }

    [ObservableProperty]
    private string lastUpdated = "Never";

    /// <summary>
    /// Provider ids in the order the tabs appear, as arranged in Settings.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<string> tabOrder = TabProviderIds;

    [ObservableProperty]
    private ProviderPulseViewModel claude = new();

    [ObservableProperty]
    private ProviderPulseViewModel codex = new();

    [ObservableProperty]
    private ProviderPulseViewModel copilot = new();

    [ObservableProperty]
    private ProviderPulseViewModel cursor = new();

    [ObservableProperty]
    private ProviderPulseViewModel antigravity = new();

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
    public ProviderPulseViewModel SelectedProvider => AvailableTabIndex switch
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

    public void SyncProviderOrder()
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

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedProvider));
        OnPropertyChanged(nameof(SelectedProviderId));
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
                var newProviders = new List<ProviderPulseViewModel>();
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

                    var displayName = _displayNames.TryGetValue(providerId, out var name) ? name : providerId;
                    var vm = ProviderPulseViewModel.FromReading(reading, displayName);
                    newProviders.Add(vm);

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

                Providers.Clear();
                foreach (var p in newProviders) Providers.Add(p);

                if (newProviders.Count > 0)
                {
                    HasLoaded = true;
                }
            }

            // Only notify SelectedProvider if the reference actually changed
            OnPropertyChanged(nameof(SelectedProvider));

            LastUpdated = value.LastRefresh.ToLocalTime().ToString("g");
            UpdatedLabel = $"Updated {value.LastRefresh.ToLocalTime():t}";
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
