using System.ComponentModel;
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
        private Point? _dragStart;
        private bool _justDragged;

        public SettingsWindow(SettingsViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }

        public void ShowCentered()
        {
            var workArea = SystemParameters.WorkArea;
            MaxHeight = workArea.Height;
            if (!IsVisible)
            {
                SizeToContent = SizeToContent.Height;
                Show();
            }

            UpdateLayout();
            Left = (workArea.Width - ActualWidth) / 2 + workArea.Left;
            Top = (workArea.Height - ActualHeight) / 2 + workArea.Top;
            Activate();
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!IsVisible || SizeToContent != SizeToContent.Height || e.NewSize.Height <= e.PreviousSize.Height)
            {
                return;
            }

            var workArea = SystemParameters.WorkArea;
            var maxTop = Math.Max(workArea.Top, workArea.Bottom - e.NewSize.Height);
            if (Left >= workArea.Left && Left < workArea.Right && Top > maxTop && Top < workArea.Bottom)
            {
                Top = maxTop;
            }
        }

        private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void OnProviderHeadPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _justDragged = false;
            _dragStart = IsInsideButton(e.OriginalSource as DependencyObject, (DependencyObject)sender)
                ? null
                : e.GetPosition(this);
        }

        private void OnProviderHeadPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            {
                _dragStart = null;
                return;
            }

            var offset = e.GetPosition(this) - start;
            if (Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance &&
                Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance)
            {
                return;
            }

            _dragStart = null;
            if (sender is not FrameworkElement { DataContext: ProviderSettingItemViewModel provider })
            {
                return;
            }

            provider.IsDragging = true;
            try
            {
                DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(ProviderSettingItemViewModel), provider), DragDropEffects.Move);
            }
            finally
            {
                provider.IsDragging = false;
                _justDragged = true;
                ((SettingsViewModel)DataContext).CommitProviderOrder();
            }
        }

        private void OnProviderListDragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (e.Data.GetData(typeof(ProviderSettingItemViewModel)) is not ProviderSettingItemViewModel dragged)
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            e.Effects = DragDropEffects.Move;
            if (ContainerUnder(e.OriginalSource as DependencyObject) is not { DataContext: ProviderSettingItemViewModel target } container ||
                target == dragged)
            {
                return;
            }

            var viewModel = (SettingsViewModel)DataContext;
            var from = viewModel.Providers.IndexOf(dragged);
            var to = viewModel.Providers.IndexOf(target);

            // Swap only once the pointer passes the target's midpoint, so rows of different heights don't flip back and forth.
            var y = e.GetPosition(container).Y;
            var half = container.ActualHeight / 2;
            if ((to > from && y >= half) || (to < from && y <= half))
            {
                viewModel.MoveProvider(dragged, to);
            }
        }

        private void OnProviderListDrop(object sender, DragEventArgs e)
        {
            e.Handled = true;
        }

        private FrameworkElement? ContainerUnder(DependencyObject? source)
        {
            for (var node = source; node is not null && node != ProviderList; node = VisualTreeHelper.GetParent(node))
            {
                if (node is FrameworkElement element && ProviderList.ItemContainerGenerator.ItemFromContainer(element) != DependencyProperty.UnsetValue)
                {
                    return element;
                }
            }

            return null;
        }

        private void OnProviderHeadMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_justDragged)
            {
                _justDragged = false;
                return;
            }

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
            e.Handled = true;
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Win32Exception ex)
            {
                Serilog.Log.Warning(ex, "Could not open the provider page");
            }
        }
    }
}
