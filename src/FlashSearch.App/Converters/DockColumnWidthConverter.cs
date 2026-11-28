using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FlashSearch.App.Converters;

public sealed class DockColumnWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? new GridLength(30.5, GridUnitType.Star) : new GridLength(0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
