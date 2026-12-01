using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using costats.App.ViewModels;

namespace costats.App.Views;

/// <summary>
/// Password entry with Save and Clear for a provider's manual token. Binds to a <see cref="ProviderSettingItemViewModel"/>.
/// </summary>
public partial class TokenEditor : UserControl
{
    private ProviderSettingItemViewModel? _provider;

    public TokenEditor()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => FocusIfRequested();
        IsVisibleChanged += (_, _) => FocusIfRequested();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_provider is not null)
        {
            _provider.PropertyChanged -= OnProviderPropertyChanged;
        }

        _provider = DataContext as ProviderSettingItemViewModel;
        if (_provider is not null)
        {
            _provider.PropertyChanged += OnProviderPropertyChanged;
        }
    }

    private void OnProviderPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProviderSettingItemViewModel.IsTokenFocusRequested))
        {
            FocusIfRequested();
        }
    }

    private void FocusIfRequested()
    {
        if (_provider is not { IsTokenFocusRequested: true } || !IsVisible)
        {
            return;
        }

        _provider.IsTokenFocusRequested = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => TokenBox.Focus());
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        Hint.Visibility = TokenBox.SecurePassword.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnTokenBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SaveAsync();
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e) => await SaveAsync();

    private async void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (_provider is null || _provider.IsTokenBusy)
        {
            return;
        }

        TokenBox.Clear();
        await _provider.ClearTokenAsync();
    }

    private async Task SaveAsync()
    {
        if (_provider is null || _provider.IsTokenBusy)
        {
            return;
        }

        if (await _provider.SaveTokenAsync(TokenBox.Password))
        {
            TokenBox.Clear();
        }
    }
}
