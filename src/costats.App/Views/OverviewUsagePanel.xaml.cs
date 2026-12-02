using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using costats.App.Controls;
using costats.App.ViewModels;

namespace costats.App.Views;

public partial class OverviewUsagePanel : UserControl
{
    private const double StartupFadeOutMs = 80.0;
    private const double StartupLiftDip = -4.0;
    private const double RevealLeadDelayMs = 25.0;
    private const double TotalRevealMs = 220.0;
    private const double MaxRowStaggerMs = 25.0;
    private const double MaxStaggerSpanMs = 55.0;
    private const double SlideOffsetDip = 7.0;
    private const double RefreshButtonRestOpacity = 0.72;

    private readonly List<SmoothExpandDrawer> _drawers = [];
    private PulseViewModel? _viewModel;
    private bool _hasAnimatedReveal;
    private int _revealGeneration;

    public OverviewUsagePanel()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += OnIsVisibleChanged;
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
        if (UsageArea.Visibility == Visibility.Collapsed || maxAdditionalHeight <= 0.0)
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

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = e.NewValue as PulseViewModel;
        _hasAnimatedReveal = _viewModel?.HasLoaded == true;
        ClearRevealAnimations();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_hasAnimatedReveal ||
            _viewModel is null ||
            !_viewModel.HasLoaded ||
            (e.PropertyName != nameof(PulseViewModel.HasLoaded) && !string.IsNullOrEmpty(e.PropertyName)))
        {
            return;
        }

        _hasAnimatedReveal = true;
        if (!IsVisible)
        {
            SyncStartupPanelVisibility();
            return;
        }

        AnimateProvidersIn();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            ClearRevealAnimations();
        }
    }

    private void AnimateProvidersIn()
    {
        var generation = ++_revealGeneration;
        OverviewItemsControl.UpdateLayout();

        var startupEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var startupDuration = TimeSpan.FromMilliseconds(StartupFadeOutMs);
        var startupTranslate = new TranslateTransform(0.0, 0.0);
        StartupPanel.IsHitTestVisible = false;
        StartupPanel.RenderTransform = startupTranslate;

        var startupOpacityAnim = new DoubleAnimation(StartupPanel.Opacity, 0.0, startupDuration)
        {
            EasingFunction = startupEase,
        };
        startupOpacityAnim.Completed += (_, _) =>
        {
            if (generation == _revealGeneration)
            {
                SyncStartupPanelVisibility();
            }
        };

        var startupLiftAnim = new DoubleAnimation(0.0, StartupLiftDip, startupDuration)
        {
            EasingFunction = startupEase,
        };

        StartupPanel.BeginAnimation(OpacityProperty, startupOpacityAnim);
        startupTranslate.BeginAnimation(TranslateTransform.YProperty, startupLiftAnim);

        var containers = new List<FrameworkElement>();
        for (var i = 0; i < OverviewItemsControl.Items.Count; i++)
        {
            if (OverviewItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container)
            {
                containers.Add(container);
            }
        }

        var opacityEase = new SineEase { EasingMode = EasingMode.EaseOut };
        var slideEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (containers.Count > 0)
        {
            var staggerMs = containers.Count > 1
                ? Math.Min(MaxRowStaggerMs, MaxStaggerSpanMs / (containers.Count - 1))
                : 0.0;
            var totalStaggerMs = staggerMs * (containers.Count - 1);
            var itemDuration = TimeSpan.FromMilliseconds(Math.Max(110.0, TotalRevealMs - RevealLeadDelayMs - totalStaggerMs));

            for (var i = 0; i < containers.Count; i++)
            {
                var container = containers[i];
                var delay = TimeSpan.FromMilliseconds(RevealLeadDelayMs + staggerMs * i);

                var translate = new TranslateTransform(0.0, SlideOffsetDip);
                container.RenderTransform = translate;
                container.Opacity = 0.0;

                var opacityAnim = new DoubleAnimation(0.0, 1.0, itemDuration)
                {
                    BeginTime = delay,
                    EasingFunction = opacityEase,
                };
                opacityAnim.Completed += (_, _) =>
                {
                    if (generation == _revealGeneration)
                    {
                        container.Opacity = 1.0;
                        container.BeginAnimation(OpacityProperty, null);
                    }
                };

                var slideAnim = new DoubleAnimation(SlideOffsetDip, 0.0, itemDuration)
                {
                    BeginTime = delay,
                    EasingFunction = slideEase,
                };
                slideAnim.Completed += (_, _) =>
                {
                    if (generation == _revealGeneration)
                    {
                        translate.Y = 0.0;
                        translate.BeginAnimation(TranslateTransform.YProperty, null);
                    }
                };

                container.BeginAnimation(OpacityProperty, opacityAnim);
                translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            }
        }

        var footerDelay = TimeSpan.FromMilliseconds(RevealLeadDelayMs);
        var footerDuration = TimeSpan.FromMilliseconds(TotalRevealMs - RevealLeadDelayMs);

        if (_viewModel?.HasTotalCostData == true)
        {
            FooterTotalsGrid.Opacity = 0.0;
            var footerFade = new DoubleAnimation(0.0, 1.0, footerDuration)
            {
                BeginTime = footerDelay,
                EasingFunction = opacityEase,
            };
            footerFade.Completed += (_, _) =>
            {
                if (generation == _revealGeneration)
                {
                    FooterTotalsGrid.Opacity = 1.0;
                    FooterTotalsGrid.BeginAnimation(OpacityProperty, null);
                }
            };
            FooterTotalsGrid.BeginAnimation(OpacityProperty, footerFade);
        }

        RefreshButton.Opacity = 0.0;
        var refreshFade = new DoubleAnimation(0.0, RefreshButtonRestOpacity, footerDuration)
        {
            BeginTime = footerDelay,
            EasingFunction = opacityEase,
        };
        refreshFade.Completed += (_, _) =>
        {
            if (generation == _revealGeneration)
            {
                RefreshButton.BeginAnimation(OpacityProperty, null);
                RefreshButton.ClearValue(OpacityProperty);
            }
        };
        RefreshButton.BeginAnimation(OpacityProperty, refreshFade);
    }

    private void ClearRevealAnimations()
    {
        _revealGeneration++;

        for (var i = 0; i < OverviewItemsControl.Items.Count; i++)
        {
            if (OverviewItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container)
            {
                container.BeginAnimation(OpacityProperty, null);
                container.Opacity = 1.0;
                if (container.RenderTransform is TranslateTransform translate)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0.0;
                }
            }
        }

        FooterTotalsGrid.BeginAnimation(OpacityProperty, null);
        FooterTotalsGrid.Opacity = 1.0;

        RefreshButton.BeginAnimation(OpacityProperty, null);
        RefreshButton.ClearValue(OpacityProperty);

        SyncStartupPanelVisibility();
    }

    private void SyncStartupPanelVisibility()
    {
        StartupPanel.BeginAnimation(OpacityProperty, null);
        if (StartupPanel.RenderTransform is TranslateTransform startupTranslate)
        {
            startupTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        }

        StartupPanel.RenderTransform = null;
        StartupPanel.Opacity = 1.0;

        var loaded = _viewModel?.HasLoaded == true;
        StartupPanel.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        StartupPanel.IsHitTestVisible = !loaded;
    }
}
