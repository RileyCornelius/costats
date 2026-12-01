using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using costats.App.ViewModels;

namespace costats.App
{
    public partial class SettingsWindow : Window
    {
        public SettingsWindow(SettingsViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }

        public void CenterOnWorkArea()
        {
            var workArea = SystemParameters.WorkArea;
            Left = (workArea.Width - Width) / 2 + workArea.Left;
            Top = (workArea.Height - Height) / 2 + workArea.Top;
        }

        private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void OnProviderHeadMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (IsInsideButton(e.OriginalSource as DependencyObject, (DependencyObject)sender))
            {
                return;
            }

            if (sender is FrameworkElement { DataContext: ProviderSettingItemViewModel provider })
            {
                provider.ToggleExpandedCommand.Execute(null);
            }
        }

        private static bool IsInsideButton(DependencyObject? source, DependencyObject container)
        {
            for (var node = source; node is not null && node != container; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ButtonBase)
                {
                    return true;
                }
            }

            return false;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Hide();
        }

        private void OnHyperlinkRequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }
    }
}
