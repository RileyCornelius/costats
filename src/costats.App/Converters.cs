using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace costats.App;

/// <summary>
/// Converts progress bar value, maximum, and actual width to the indicator width.
/// </summary>
public sealed class ProgressWidthConverter : IMultiValueConverter
{
    public static ProgressWidthConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3 ||
            values[0] is not double value ||
            values[1] is not double maximum ||
            values[2] is not double actualWidth)
        {
            return 0.0;
        }

        if (maximum <= 0 || actualWidth <= 0)
        {
            return 0.0;
        }

        var ratio = Math.Clamp(value / maximum, 0, 1);
        return ratio * actualWidth;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// Converts progress bar value, maximum, and actual width to the indicator width,
/// keeping small non-zero values visible as a rounded pill.
/// </summary>
public sealed class OverviewProgressWidthConverter : IMultiValueConverter
{
    private const double DefaultMinimumVisibleWidth = 6.0;

    public static OverviewProgressWidthConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3 ||
            values[0] is not double value ||
            values[1] is not double maximum ||
            values[2] is not double actualWidth)
        {
            return 0.0;
        }

        if (maximum <= 0 || actualWidth <= 0 || value <= 0)
        {
            return 0.0;
        }

        var minWidth = values.Length >= 4 && values[3] is double actualHeight && actualHeight > 0
            ? actualHeight
            : DefaultMinimumVisibleWidth;

        var ratio = Math.Clamp(value / maximum, 0, 1);
        var width = ratio * actualWidth;
        return Math.Min(actualWidth, Math.Max(minWidth, width));
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// Converts a string to Visibility (Collapsed if null or empty).
/// </summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public static StringToVisibilityConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// Converts a boolean to Visibility.
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public static BoolToVisibilityConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var invert = parameter as string == "Invert";
        var isVisible = value is true;
        if (invert) isVisible = !isVisible;
        return isVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// Negates a boolean value.
/// </summary>
public sealed class BoolNegationConverter : IValueConverter
{
    public static BoolNegationConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is true ? false : true;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// Converts an integer index to boolean for RadioButton binding.
/// Returns true if the value equals the ConverterParameter.
/// </summary>
public sealed class IndexToBoolConverter : IValueConverter
{
    public static IndexToBoolConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int index || parameter is not string paramStr)
            return false;

        return int.TryParse(paramStr, out var targetIndex) && index == targetIndex;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is string paramStr && int.TryParse(paramStr, out var index))
            return index;

        return Binding.DoNothing;
    }
}
