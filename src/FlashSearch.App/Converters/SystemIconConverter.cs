using System;
using System.Globalization;
using System.Windows.Data;

namespace FlashSearch.App.Converters;

public sealed class SystemIconConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not string fullPath || string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        bool isDirectory = values[1] is bool dir && dir;
        return SystemIconCache.GetIconForItem(fullPath, isDirectory);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
