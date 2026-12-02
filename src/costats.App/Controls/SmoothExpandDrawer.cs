using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using costats.App.Views;

namespace costats.App.Controls;

public sealed class SmoothExpandDrawer : Decorator
{
    public static readonly DependencyProperty IsExpandedProperty =
        DependencyProperty.Register(
            nameof(IsExpanded),
            typeof(bool),
            typeof(SmoothExpandDrawer),
            new PropertyMetadata(false, OnIsExpandedChanged));

    public static readonly DependencyProperty RevealProgressProperty =
        DependencyProperty.Register(
            nameof(RevealProgress),
            typeof(double),
            typeof(SmoothExpandDrawer),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.AffectsMeasure,
                OnRevealProgressChanged));

    private static readonly TimeSpan ExpandDuration = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan CollapseDuration = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan MinimumDuration = TimeSpan.FromMilliseconds(60);

    private OverviewUsagePanel? _hostPanel;
    private int _animationGeneration;
    private bool _isAnimating;

    public SmoothExpandDrawer()
    {
        ClipToBounds = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double RevealProgress
    {
        get => (double)GetValue(RevealProgressProperty);
        set => SetValue(RevealProgressProperty, value);
    }

    public double NaturalHeight { get; private set; }

    public double RemainingHeight { get; private set; }

    protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
        ApplyRevealToChild(RevealProgress);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        EnsureRegistered();

        if (Child is null)
        {
            NaturalHeight = 0;
            RemainingHeight = 0;
            return default;
        }

        Child.Measure(new Size(constraint.Width, double.PositiveInfinity));

        var dpiY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        var naturalHeight = CeilingToDevicePixel(Child.DesiredSize.Height, dpiY);
        var currentHeight = Math.Min(
            naturalHeight,
            RoundToDevicePixel(naturalHeight * Math.Clamp(RevealProgress, 0.0, 1.0), dpiY));

        NaturalHeight = naturalHeight;
        RemainingHeight = Math.Max(0.0, naturalHeight - currentHeight);

        return new Size(Child.DesiredSize.Width, currentHeight);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is not null)
        {
            var naturalHeight = NaturalHeight > 0 ? NaturalHeight : Child.DesiredSize.Height;
            var y = arrangeSize.Height - naturalHeight;
            Child.Arrange(new Rect(0, y, arrangeSize.Width, naturalHeight));
        }

        return arrangeSize;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureRegistered();

        if (!_isAnimating)
        {
            SnapToState(IsExpanded);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _animationGeneration++;
        _isAnimating = false;
        BeginAnimation(RevealProgressProperty, null);

        if (_hostPanel is not null)
        {
            _hostPanel.UnregisterDrawer(this);
            _hostPanel = null;
        }
    }

    private void EnsureRegistered()
    {
        if (_hostPanel is not null)
        {
            return;
        }

        DependencyObject? current = this;
        while (current is not null)
        {
            current = VisualTreeHelper.GetParent(current);
            if (current is OverviewUsagePanel panel)
            {
                _hostPanel = panel;
                panel.RegisterDrawer(this);
                return;
            }
        }
    }

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SmoothExpandDrawer drawer)
        {
            drawer.TransitionTo((bool)e.NewValue);
        }
    }

    private static void OnRevealProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SmoothExpandDrawer drawer)
        {
            drawer.ApplyRevealToChild((double)e.NewValue);
        }
    }

    private void TransitionTo(bool expanded)
    {
        if (!IsLoaded || !IsVisible)
        {
            SnapToState(expanded);
            return;
        }

        var current = Math.Clamp(RevealProgress, 0.0, 1.0);
        var target = expanded ? 1.0 : 0.0;
        var distance = Math.Abs(target - current);

        if (distance < 0.001)
        {
            SnapToState(expanded);
            return;
        }

        var baseDuration = expanded ? ExpandDuration : CollapseDuration;
        var scaledMs = Math.Max(MinimumDuration.TotalMilliseconds, baseDuration.TotalMilliseconds * distance);
        var generation = ++_animationGeneration;
        _isAnimating = true;

        var animation = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(scaledMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };

        animation.Completed += (_, _) =>
        {
            if (_animationGeneration == generation)
            {
                _isAnimating = false;
                RevealProgress = target;
                BeginAnimation(RevealProgressProperty, null);
                ApplyRevealToChild(target);
            }
        };

        BeginAnimation(RevealProgressProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void SnapToState(bool expanded)
    {
        _animationGeneration++;
        _isAnimating = false;
        var target = expanded ? 1.0 : 0.0;
        BeginAnimation(RevealProgressProperty, null);
        RevealProgress = target;
        ApplyRevealToChild(target);
    }

    private void ApplyRevealToChild(double progress)
    {
        if (Child is null)
        {
            return;
        }

        var clamped = Math.Clamp(progress, 0.0, 1.0);
        if (clamped <= 0.001)
        {
            Child.Visibility = Visibility.Hidden;
            Child.Opacity = 0.0;
            Child.IsHitTestVisible = false;
        }
        else
        {
            Child.Visibility = Visibility.Visible;
            Child.Opacity = clamped;
            Child.IsHitTestVisible = clamped >= 0.95;
        }
    }

    private static double CeilingToDevicePixel(double value, double dpiScale)
    {
        if (dpiScale <= 0 || double.IsNaN(value) || double.IsInfinity(value))
        {
            return Math.Max(0.0, value);
        }

        return Math.Ceiling((value * dpiScale) - 1e-6) / dpiScale;
    }

    private static double RoundToDevicePixel(double value, double dpiScale)
    {
        if (dpiScale <= 0 || double.IsNaN(value) || double.IsInfinity(value))
        {
            return Math.Max(0.0, value);
        }

        return Math.Round(value * dpiScale, MidpointRounding.AwayFromZero) / dpiScale;
    }
}
