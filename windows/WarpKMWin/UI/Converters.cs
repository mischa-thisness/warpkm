using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace WarpKMWin.UI;

public static class CornerProps
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius",
        typeof(CornerRadius),
        typeof(CornerProps),
        new FrameworkPropertyMetadata(new CornerRadius(6)));

    public static void SetRadius(DependencyObject element, CornerRadius value) => element.SetValue(RadiusProperty, value);
    public static CornerRadius GetRadius(DependencyObject element) => (CornerRadius)element.GetValue(RadiusProperty);
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool b = value is bool bv && bv;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToBrushConverter : IValueConverter
{
    public System.Windows.Media.Brush TrueBrush { get; set; } = System.Windows.Media.Brushes.Transparent;
    public System.Windows.Media.Brush FalseBrush { get; set; } = System.Windows.Media.Brushes.Transparent;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => (value is bool b && b) ? TrueBrush : FalseBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class IntEqualsToBrushConverter : IValueConverter
{
    public System.Windows.Media.Brush MatchBrush { get; set; } = System.Windows.Media.Brushes.Transparent;
    public System.Windows.Media.Brush NormalBrush { get; set; } = System.Windows.Media.Brushes.Transparent;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value != null && parameter != null && int.TryParse(parameter.ToString(), out int target))
        {
            if (value is int iv && iv == target) return MatchBrush;
            if (value is Enum ev && System.Convert.ToInt32(ev) == target) return MatchBrush;
        }
        return NormalBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class IntEqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int iv && parameter != null && int.TryParse(parameter.ToString(), out int target))
            return iv == target ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class EventKindToBrushConverter : IValueConverter
{
    public System.Windows.Media.Brush KeyBrush { get; set; } = System.Windows.Media.Brushes.Transparent;
    public System.Windows.Media.Brush ModBrush { get; set; } = System.Windows.Media.Brushes.Transparent;
    public System.Windows.Media.Brush MouseBrush { get; set; } = System.Windows.Media.Brushes.Transparent;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value as string)?.ToUpperInvariant() switch
        {
            "MOUSE" => MouseBrush,
            "MOD" => ModBrush,
            _ => KeyBrush
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
