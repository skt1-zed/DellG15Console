using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DellG15Console.Views;

/// <summary>布尔取反后映射到 Visibility：true→Collapsed，false→Visible。</summary>
public sealed class OppositeBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasValue = value switch
        {
            null => false,
            bool b => b,
            _ => true
        };
        return hasValue ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}
