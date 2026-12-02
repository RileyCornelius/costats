using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.Core.Pulse;

namespace costats.App.ViewModels;

public enum ProviderConfigKind
{
    None,
    RequiredToken,
    OptionalToken
}

public enum TokenMessageKind
{
    Neutral,
    Ok,
    Warn
}

/// <summary>
/// Where a provider's manual token lives and how to check it. <see cref="Validate"/> returns
/// null when the token works, otherwise a message explaining why it doesn't.
/// </summary>
public sealed record ProviderTokenSpec(
    string CredentialKey,
    string Placeholder,
    Func<string, string?> Normalize,
    Func<string, CancellationToken, Task<string?>> Validate);

public sealed partial class ProviderSettingItemViewModel : ObservableObject
{
    private readonly SettingsViewModel _owner;
    private bool _isEnabled;

    internal ProviderSettingItemViewModel(
        SettingsViewModel owner,
        string id,
        string displayName,
        string usageLinkText,
        string usageLinkUrl,
        bool isEnabled,
        Action<bool> persistEnabled,
        ProviderConfigKind configKind = ProviderConfigKind.None,
        ProviderTokenSpec? token = null)
    {
        _owner = owner;
        _isEnabled = isEnabled;
        Id = id;
        DisplayName = displayName;
        UsageLinkText = usageLinkText;
        UsageLinkUri = new Uri(usageLinkUrl);
        PersistEnabled = persistEnabled;
        ConfigKind = configKind;
        Token = token;
        isTokenEditorOpen = configKind == ProviderConfigKind.RequiredToken;
    }

    public string Id { get; }

    public string DisplayName { get; }

    public string UsageLinkText { get; }

    public Uri UsageLinkUri { get; }

    public ProviderConfigKind ConfigKind { get; }

    public bool HasTokenConfig => ConfigKind != ProviderConfigKind.None;

    public string TokenPlaceholder => Token?.Placeholder ?? string.Empty;

    internal ProviderTokenSpec? Token { get; }

    internal Action<bool> PersistEnabled { get; }

    internal ProviderReading? LastReading { get; set; }

    internal int PendingRefreshes { get; set; }

    internal int GuardVersion { get; set; }

    internal bool IsShowingGuard { get; set; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _owner.RequestToggle(this, value);
    }

    [ObservableProperty]
    private ProviderStatusKind statusKind = ProviderStatusKind.Busy;

    [ObservableProperty]
    private string statusText = "Checking…";

    [ObservableProperty]
    private bool isExpanded;

    [ObservableProperty]
    private bool isTokenEditorOpen;

    [ObservableProperty]
    private bool hasToken;

    [ObservableProperty]
    private bool isTokenBusy;

    [ObservableProperty]
    private string tokenMessage = string.Empty;

    [ObservableProperty]
    private TokenMessageKind tokenMessageKind;

    [ObservableProperty]
    private bool isTokenFocusRequested;

    [ObservableProperty]
    private bool isDragging;

    internal void SetEnabled(bool value) => SetProperty(ref _isEnabled, value, nameof(IsEnabled));

    internal void RefreshEnabledBinding() => OnPropertyChanged(nameof(IsEnabled));

    internal void UpdateStatus()
    {
        (StatusKind, StatusText) = ProviderStatus.Evaluate(
            IsShowingGuard,
            IsEnabled,
            ConfigKind == ProviderConfigKind.RequiredToken,
            HasToken,
            PendingRefreshes > 0,
            LastReading);
    }

    internal void SetTokenMessage(string message, TokenMessageKind kind)
    {
        TokenMessage = message;
        TokenMessageKind = kind;
    }

    internal void RequestTokenFocus()
    {
        IsTokenEditorOpen = true;
        IsTokenFocusRequested = true;
    }

    public Task<bool> SaveTokenAsync(string token) => _owner.SaveTokenAsync(this, token);

    public Task ClearTokenAsync() => _owner.ClearTokenAsync(this);

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleTokenEditor() => IsTokenEditorOpen = !IsTokenEditorOpen;
}
