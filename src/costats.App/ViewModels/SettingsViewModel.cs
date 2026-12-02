using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.App.Services;
using costats.App.Services.Updates;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using costats.Infrastructure.Providers.Cursor;

namespace costats.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IObserver<PulseState>, IDisposable
{
    private static readonly TimeSpan GuardDuration = TimeSpan.FromSeconds(2.4);

    private readonly ISettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly IPulseOrchestrator _pulseOrchestrator;
    private readonly PulseViewModel _pulseViewModel;
    private readonly ICredentialVault _credentialVault;
    private readonly ThemeService _themeService;
    private readonly StartupUpdateCoordinator? _updateCoordinator;
    private readonly IDisposable _pulseSubscription;
    private CancellationTokenSource? _updateCheckCts;

    // Set once a check has found and staged an update; the next button press installs it.
    private bool _hasStagedUpdate;

    public SettingsViewModel(
        ISettingsStore settingsStore,
        AppSettings settings,
        IPulseOrchestrator pulseOrchestrator,
        PulseViewModel pulseViewModel,
        ICredentialVault credentialVault,
        ThemeService themeService,
        CopilotUsageFetcher copilotFetcher,
        CursorUsageFetcher cursorFetcher,
        StartupUpdateCoordinator? updateCoordinator = null)
    {
        _settingsStore = settingsStore;
        _settings = settings;
        _pulseOrchestrator = pulseOrchestrator;
        _pulseViewModel = pulseViewModel;
        _credentialVault = credentialVault;
        _themeService = themeService;
        _updateCoordinator = updateCoordinator;

        appThemeMode = settings.AppThemeMode;
        widgetDisplayMode = settings.WidgetDisplayMode;
        refreshMinutes = settings.RefreshMinutes;
        startAtLogin = StartupRegistration.IsEnabled();

        ProviderSettingItemViewModel[] providers =
        [
            new(this, ProviderCatalog.Claude.ProviderId, "Claude Code",
                settings.ClaudeEnabled, value => _settings.ClaudeEnabled = value),
            new(this, ProviderCatalog.Codex.ProviderId, "Codex",
                settings.CodexEnabled, value => _settings.CodexEnabled = value),
            new(this, ProviderCatalog.Copilot.ProviderId, "GitHub Copilot",
                settings.CopilotEnabled, value => _settings.CopilotEnabled = value,
                ProviderConfigKind.RequiredToken,
                new ProviderTokenSpec(
                    CredentialKeys.CopilotToken,
                    "ghp_…",
                    token => string.IsNullOrWhiteSpace(token) ? null : token.Trim(),
                    async (token, ct) =>
                    {
                        var result = await copilotFetcher.FetchAsync(token, ct);
                        return result.Status == CopilotFetchStatus.Success ? null : result.StatusSummary;
                    })),
            new(this, ProviderCatalog.Cursor.ProviderId, "Cursor",
                settings.CursorEnabled, value => _settings.CursorEnabled = value,
                ProviderConfigKind.OptionalToken,
                new ProviderTokenSpec(
                    CredentialKeys.CursorToken,
                    "WorkosCursorSessionToken",
                    CursorCredentialReader.NormalizeManualToken,
                    async (token, ct) =>
                    {
                        var result = await cursorFetcher.FetchAsync(token, ct);
                        return result.Status == CursorFetchStatus.Success ? null : result.StatusSummary;
                    })),
            new(this, ProviderCatalog.Antigravity.ProviderId, "Antigravity",
                settings.AntigravityEnabled, value => _settings.AntigravityEnabled = value),
        ];

        var order = ProviderOrder.Apply(providers.Select(p => p.Id), settings.ProviderOrder);
        Providers = new ObservableCollection<ProviderSettingItemViewModel>(
            order.Select(id => providers.First(p => p.Id == id)));

        UpdateEnabledProviderCount();
        foreach (var provider in Providers)
        {
            provider.UpdateStatus();
        }

        _ = LoadTokensAsync();
        _pulseSubscription = pulseOrchestrator.PulseStream.Subscribe(this);
    }

    public ObservableCollection<ProviderSettingItemViewModel> Providers { get; }

    public int ProviderCount => Providers.Count;

    [ObservableProperty]
    private int enabledProviderCount;

    [ObservableProperty]
    private AppThemeMode appThemeMode;

    [ObservableProperty]
    private WidgetDisplayMode widgetDisplayMode;

    [ObservableProperty]
    private int refreshMinutes;

    [ObservableProperty]
    private bool startAtLogin;

    [ObservableProperty]
    private bool isCheckingForUpdates;

    [ObservableProperty]
    private string updateStatusText = string.Empty;

    [ObservableProperty]
    private string updateButtonText = "Check for updates";

    public string Version { get; } =
        (Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "unknown")
        .Split('+')[0];

    public static IReadOnlyList<RefreshOption> RefreshOptions { get; } = new[]
    {
        new RefreshOption(1, "1 minute"),
        new RefreshOption(2, "2 minutes"),
        new RefreshOption(3, "3 minutes"),
        new RefreshOption(5, "5 minutes"),
        new RefreshOption(10, "10 minutes"),
        new RefreshOption(15, "15 minutes"),
    };

    public static IReadOnlyList<ThemeOption> ThemeOptions { get; } = new[]
    {
        new ThemeOption(AppThemeMode.System, "System"),
        new ThemeOption(AppThemeMode.Light, "Light"),
        new ThemeOption(AppThemeMode.Dark, "Dark"),
    };

    public static IReadOnlyList<DisplayModeOption> DisplayModeOptions { get; } = new[]
    {
        new DisplayModeOption(WidgetDisplayMode.Tabbed, "Tabbed"),
        new DisplayModeOption(WidgetDisplayMode.Overview, "All providers"),
    };

    public ThemeOption SelectedThemeOption
    {
        get => ThemeOptions.FirstOrDefault(option => option.Mode == AppThemeMode) ?? ThemeOptions[0];
        set
        {
            if (value is not null && AppThemeMode != value.Mode)
            {
                AppThemeMode = value.Mode;
                OnPropertyChanged();
            }
        }
    }

    public DisplayModeOption SelectedDisplayModeOption
    {
        get => DisplayModeOptions.FirstOrDefault(option => option.Mode == WidgetDisplayMode) ?? DisplayModeOptions[0];
        set
        {
            if (value is not null && WidgetDisplayMode != value.Mode)
            {
                WidgetDisplayMode = value.Mode;
                OnPropertyChanged();
            }
        }
    }

    public RefreshOption SelectedRefreshOption
    {
        get => RefreshOptions.FirstOrDefault(o => o.Minutes == RefreshMinutes) ?? RefreshOptions[3];
        set
        {
            if (value is not null && RefreshMinutes != value.Minutes)
            {
                RefreshMinutes = value.Minutes;
                OnPropertyChanged();
            }
        }
    }

    partial void OnAppThemeModeChanged(AppThemeMode value)
    {
        _settings.AppThemeMode = value;
        _themeService.ApplyTheme(value);
        _ = SaveSettingsAsync();
        OnPropertyChanged(nameof(SelectedThemeOption));
    }

    partial void OnWidgetDisplayModeChanged(WidgetDisplayMode value)
    {
        _settings.WidgetDisplayMode = value;
        _pulseViewModel.DisplayMode = value;
        _ = SaveSettingsAsync();
        OnPropertyChanged(nameof(SelectedDisplayModeOption));
    }

    partial void OnRefreshMinutesChanged(int value)
    {
        _settings.RefreshMinutes = value;
        _pulseOrchestrator.UpdateRefreshInterval(TimeSpan.FromMinutes(value));
        _ = SaveSettingsAsync();
        OnPropertyChanged(nameof(SelectedRefreshOption));
    }

    partial void OnStartAtLoginChanged(bool value)
    {
        _settings.StartAtLogin = value;
        StartupRegistration.SetEnabled(value);
        _ = SaveSettingsAsync();
    }

    /// <summary>
    /// Moves <paramref name="provider"/> to <paramref name="index"/> during a drag. Call
    /// <see cref="CommitProviderOrder"/> once the drag ends to save the result.
    /// </summary>
    public void MoveProvider(ProviderSettingItemViewModel provider, int index)
    {
        var current = Providers.IndexOf(provider);
        if (current >= 0 && index >= 0 && index < Providers.Count && current != index)
        {
            Providers.Move(current, index);
        }
    }

    public void CommitProviderOrder()
    {
        var order = Providers.Select(p => p.Id).ToList();
        if (_settings.ProviderOrder is not null && _settings.ProviderOrder.SequenceEqual(order))
        {
            return;
        }

        _settings.ProviderOrder = order;
        _pulseViewModel.SyncSettings();
        _ = SaveSettingsAsync();
    }

    internal void RequestToggle(ProviderSettingItemViewModel provider, bool enable)
    {
        if (provider.IsEnabled == enable)
        {
            return;
        }

        if (!enable && EnabledProviderCount <= 1)
        {
            // The switch has already flipped itself; re-read the unchanged value once the binding update finishes.
            System.Windows.Application.Current.Dispatcher.BeginInvoke(provider.RefreshEnabledBinding);
            _ = ShowGuardAsync(provider);
            return;
        }

        provider.SetEnabled(enable);
        provider.PersistEnabled(enable);
        _pulseViewModel.SyncSettings();
        _ = SaveSettingsAsync();
        UpdateEnabledProviderCount();

        if (!enable)
        {
            provider.IsExpanded = false;
        }
        else if (provider.ConfigKind == ProviderConfigKind.RequiredToken && !provider.HasToken)
        {
            provider.IsExpanded = true;
            provider.RequestTokenFocus();
        }

        _ = RefreshProviderAsync(provider);
    }

    internal async Task<bool> SaveTokenAsync(ProviderSettingItemViewModel provider, string rawToken)
    {
        var spec = provider.Token!;
        var token = spec.Normalize(rawToken);
        if (token is null)
        {
            provider.SetTokenMessage("Paste a token first.", TokenMessageKind.Warn);
            return false;
        }

        provider.IsTokenBusy = true;
        try
        {
            // Only a working token is stored, so a typo stays in the box to fix and never replaces a good token.
            var failure = await spec.Validate(token, CancellationToken.None);
            if (failure is not null)
            {
                provider.SetTokenMessage($"Not saved: {failure}", TokenMessageKind.Warn);
                return false;
            }

            await _credentialVault.SaveAsync(spec.CredentialKey, token, CancellationToken.None);
            provider.HasToken = true;
            provider.SetTokenMessage("Token saved and verified.", TokenMessageKind.Ok);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{provider.Id} token save failed: {ex.Message}");
            provider.SetTokenMessage("Could not save the token.", TokenMessageKind.Warn);
            return false;
        }
        finally
        {
            provider.IsTokenBusy = false;
        }

        OnTokenChanged(provider);
        return true;
    }

    internal async Task ClearTokenAsync(ProviderSettingItemViewModel provider)
    {
        provider.IsTokenBusy = true;
        try
        {
            await _credentialVault.SaveAsync(provider.Token!.CredentialKey, string.Empty, CancellationToken.None);
            provider.HasToken = false;
            provider.SetTokenMessage("Token cleared.", TokenMessageKind.Neutral);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{provider.Id} token clear failed: {ex.Message}");
            provider.SetTokenMessage("Could not clear the token.", TokenMessageKind.Warn);
            return;
        }
        finally
        {
            provider.IsTokenBusy = false;
        }

        OnTokenChanged(provider);
    }

    private void OnTokenChanged(ProviderSettingItemViewModel provider)
    {
        if (provider.IsEnabled)
        {
            _ = RefreshProviderAsync(provider);
        }
        else
        {
            provider.UpdateStatus();
        }
    }

    private async Task LoadTokensAsync()
    {
        foreach (var provider in Providers.Where(p => p.Token is not null))
        {
            try
            {
                var token = await _credentialVault.LoadAsync(provider.Token!.CredentialKey, CancellationToken.None);
                provider.HasToken = !string.IsNullOrWhiteSpace(token);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"{provider.Id} token load failed: {ex.Message}");
                provider.SetTokenMessage("Could not load the saved token.", TokenMessageKind.Warn);
            }

            if (provider.HasToken)
            {
                provider.IsTokenEditorOpen = true;
            }
            else if (provider.IsEnabled && provider.ConfigKind == ProviderConfigKind.RequiredToken)
            {
                provider.IsExpanded = true;
            }

            provider.UpdateStatus();
        }
    }

    private async Task RefreshProviderAsync(ProviderSettingItemViewModel provider)
    {
        provider.PendingRefreshes++;
        provider.UpdateStatus();
        try
        {
            await _pulseOrchestrator.RefreshProviderAsync(provider.Id, CancellationToken.None, waitIfBusy: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{provider.Id} refresh failed: {ex.Message}");
        }
        finally
        {
            provider.PendingRefreshes--;
            provider.UpdateStatus();
        }
    }

    private async Task ShowGuardAsync(ProviderSettingItemViewModel provider)
    {
        var version = ++provider.GuardVersion;
        provider.IsShowingGuard = true;
        provider.UpdateStatus();
        await Task.Delay(GuardDuration);
        if (provider.GuardVersion == version)
        {
            provider.IsShowingGuard = false;
            provider.UpdateStatus();
        }
    }

    private void UpdateEnabledProviderCount() => EnabledProviderCount = Providers.Count(p => p.IsEnabled);

    public void OnNext(PulseState value)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var provider in Providers)
            {
                if (value.Providers.TryGetValue(provider.Id, out var reading))
                {
                    provider.LastReading = reading;
                    provider.UpdateStatus();
                }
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
        _pulseSubscription.Dispose();
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateCoordinator is null)
        {
            UpdateStatusText = "Updates are not available.";
            return;
        }

        // Cancel any previous in-flight check before starting a new one
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = _updateCheckCts.Token;

        // Second press: an update was already found — install it now.
        if (_hasStagedUpdate)
        {
            await InstallStagedUpdateAsync(ct);
            return;
        }

        IsCheckingForUpdates = true;
        UpdateStatusText = "Checking for updates...";

        try
        {
            var result = await Task.Run(() => _updateCoordinator.CheckAndStageUpdateAsync(ct, forceCheck: true), ct);

            switch (result)
            {
                case UpdateCheckResult.UpdateStaged:
                case UpdateCheckResult.UpdateAlreadyStaged:
                    var pendingVersion = await _updateCoordinator.GetPendingUpdateVersionAsync(ct);
                    _hasStagedUpdate = true;
                    UpdateButtonText = "Install update";
                    UpdateStatusText = pendingVersion is not null
                        ? $"Update v{pendingVersion} is available."
                        : "An update is available.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.UpToDate:
                case UpdateCheckResult.Skipped:
                    UpdateStatusText = "You're up to date.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.Disabled:
                    UpdateStatusText = "Updates are not available.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.AlreadyRunning:
                    UpdateStatusText = "Update check already in progress.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.CheckFailed:
                default:
                    UpdateStatusText = "Could not check for updates.";
                    IsCheckingForUpdates = false;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update check timed out. Try again.";
            IsCheckingForUpdates = false;
        }
        catch
        {
            UpdateStatusText = "Could not check for updates.";
            IsCheckingForUpdates = false;
        }
    }

    private async Task InstallStagedUpdateAsync(CancellationToken ct)
    {
        IsCheckingForUpdates = true;
        UpdateStatusText = "Installing update. Restarting...";

        try
        {
            if (await Task.Run(() => _updateCoordinator!.TryApplyPendingUpdateAsync(ct, manualTrigger: true), ct))
            {
                // Use BeginInvoke to avoid any potential deadlock with synchronous Invoke
                _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    System.Windows.Application.Current.Shutdown(0));
                return;
            }

            // The staged update could not be launched (e.g. files were cleaned up).
            // Fall back to check mode so the next press re-checks.
            _hasStagedUpdate = false;
            UpdateButtonText = "Check for updates";
            UpdateStatusText = "Could not install the update. Try checking again.";
            IsCheckingForUpdates = false;
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update install timed out. Try again.";
            IsCheckingForUpdates = false;
        }
        catch
        {
            _hasStagedUpdate = false;
            UpdateButtonText = "Check for updates";
            UpdateStatusText = "Could not install the update. Try checking again.";
            IsCheckingForUpdates = false;
        }
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _settingsStore.SaveAsync(_settings, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Settings save failed");
        }
    }
}

public sealed record RefreshOption(int Minutes, string Label)
{
    public override string ToString() => Label;
}

public sealed record ThemeOption(AppThemeMode Mode, string Label)
{
    public override string ToString() => Label;
}

public sealed record DisplayModeOption(WidgetDisplayMode Mode, string Label)
{
    public override string ToString() => Label;
}
