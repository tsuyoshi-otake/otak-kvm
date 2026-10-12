using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace OtakKvm.App;

/// <summary>
/// Inverse of the framework's <c>BooleanToVisibilityConverter</c>:
/// <c>true → Collapsed</c>, <c>false → Visible</c>. Used by UI elements
/// that should appear precisely when the bound flag is <c>false</c>
/// (loading indicators, etc.).
/// </summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        return flag ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
