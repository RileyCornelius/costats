using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace costats.App.Controls;

public sealed class AnchoredCardHost : Decorator
{
    public static readonly DependencyProperty IsTopAnchoredProperty =
        DependencyProperty.Register(
            nameof(IsTopAnchored),
            typeof(bool),
            typeof(AnchoredCardHost),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsArrange));

    public bool IsTopAnchored
    {
        get => (bool)GetValue(IsTopAnchoredProperty);
        set => SetValue(IsTopAnchoredProperty, value);
    }

    public Func<double, double>? HeadroomProvider { get; set; }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null)
        {
            return default;
        }

        Child.Measure(constraint);
        var cardSize = Child.DesiredSize;
        var headroom = HeadroomProvider?.Invoke(cardSize.Height) ?? 0.0;
        if (headroom <= 0.0)
        {
            return cardSize;
        }

        var dpiY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        var totalHeight = RoundToDevicePixel(cardSize.Height + headroom, dpiY);
        return new Size(cardSize.Width, totalHeight);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is not null)
        {
            var dpiY = VisualTreeHelper.GetDpi(this).DpiScaleY;
            var cardHeight = Math.Min(arrangeSize.Height, RoundToDevicePixel(Child.DesiredSize.Height, dpiY));
            var topOffset = IsTopAnchored
                ? 0.0
                : Math.Max(0.0, RoundToDevicePixel(arrangeSize.Height - cardHeight, dpiY));
            Child.Arrange(new Rect(0, topOffset, arrangeSize.Width, cardHeight));
        }

        return arrangeSize;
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
