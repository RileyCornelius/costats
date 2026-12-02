using System.Windows;
using System.Windows.Controls;
using costats.App.Controls;
using costats.App.ViewModels;

namespace costats.App.Views;

public partial class OverviewUsagePanel : UserControl
{
    private readonly List<SmoothExpandDrawer> _drawers = [];

    public OverviewUsagePanel()
    {
        InitializeComponent();
    }

    public event RoutedEventHandler? SettingsRequested;

    internal void RegisterDrawer(SmoothExpandDrawer drawer)
    {
        if (!_drawers.Contains(drawer))
        {
            _drawers.Add(drawer);
        }
    }

    internal void UnregisterDrawer(SmoothExpandDrawer drawer)
    {
        _drawers.Remove(drawer);
    }

    public double GetRemainingExpansionHeadroom(double maxAdditionalHeight)
    {
        if (Visibility != Visibility.Visible || maxAdditionalHeight <= 0.0)
        {
            return 0.0;
        }

        var totalRemaining = 0.0;
        for (var i = _drawers.Count - 1; i >= 0; i--)
        {
            var drawer = _drawers[i];
            if (!IsAncestorOf(drawer))
            {
                _drawers.RemoveAt(i);
                continue;
            }

            if (drawer.Visibility == Visibility.Visible)
            {
                totalRemaining += drawer.RemainingHeight;
            }
        }

        if (totalRemaining <= 0.0)
        {
            return 0.0;
        }

        var scrollRemaining = Math.Max(0.0, OverviewScrollViewer.MaxHeight - OverviewItemsControl.DesiredSize.Height);
        return Math.Min(totalRemaining, Math.Min(scrollRemaining, maxAdditionalHeight));
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke(this, e);
    }

    private void OnProviderRowClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PulseViewModel pulse &&
            sender is FrameworkElement { DataContext: ProviderPulseViewModel provider })
        {
            pulse.ToggleProviderExpanded(provider);
        }
    }
}
