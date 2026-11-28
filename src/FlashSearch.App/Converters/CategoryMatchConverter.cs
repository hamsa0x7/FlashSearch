using System;
using System.Globalization;
using System.Windows.Data;
using FlashSearch.Core.Models;

namespace FlashSearch.App.Converters;

public class CategoryMatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is FileCategory current && parameter is string targetStr)
        {
            if (Enum.TryParse<FileCategory>(targetStr, out var target))
            {
                return current == target;
            }
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is true && parameter is string targetStr)
        {
            if (Enum.TryParse<FileCategory>(targetStr, out var target))
            {
                return target;
            }
        }
        return Binding.DoNothing;
    }
}
