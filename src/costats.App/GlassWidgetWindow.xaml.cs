using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Navigation;
using costats.App.ViewModels;
using costats.Application.Shell;

namespace costats.App
{
    public partial class GlassWidgetWindow : Window
    {
        private readonly IGlassBackdropService _backdropService;
        private readonly SettingsWindow _settingsWindow;

        public GlassWidgetWindow(PulseViewModel viewModel, SettingsWindow settingsWindow, IGlassBackdropService backdropService)
        {
            InitializeComponent();
            DataContext = viewModel;
            ApplyTabOrder(viewModel.TabOrder);
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PulseViewModel.TabOrder))
                {
                    ApplyTabOrder(viewModel.TabOrder);
                }
            };
            _backdropService = backdropService;
            _settingsWindow = settingsWindow;
            SourceInitialized += OnSourceInitialized;
            MouseLeftButtonDown += OnMouseLeftButtonDown;
            Deactivated += OnDeactivated;
        }

        private void ApplyTabOrder(IReadOnlyList<string> order)
        {
            var tabs = ProviderTabBar.Children.OfType<FrameworkElement>()
                .OrderBy(tab => IndexOf(order, tab.Tag as string))
                .ToList();

            ProviderTabBar.Children.Clear();
            foreach (var tab in tabs)
            {
                ProviderTabBar.Children.Add(tab);
            }
        }

        private static int IndexOf(IReadOnlyList<string> order, string? id)
        {
            for (var i = 0; i < order.Count; i++)
            {
                if (string.Equals(order[i], id, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return int.MaxValue;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            // Skip backdrop - we use AllowsTransparency with custom Border for rounded corners
            // Applying DWM backdrop creates a conflicting layer with different corner radius
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Allow dragging the window, but only if clicking on the background (not on buttons/controls)
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is System.Windows.Controls.Border or System.Windows.Controls.Grid or Window)
            {
                try
                {
                    DragMove();
                }
                catch (InvalidOperationException)
                {
                    // DragMove can throw if called at wrong time
                }
            }
        }

        private void OnDeactivated(object? sender, EventArgs e)
        {
            // Hide window when it loses focus (like a popup)
            Hide();
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            _settingsWindow.CenterOnWorkArea();

            if (!_settingsWindow.IsVisible)
            {
                _settingsWindow.Show();
            }

            _settingsWindow.Activate();
        }

        private void OnUsageLinkNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
            e.Handled = true;
        }
    }
}
