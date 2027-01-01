using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Petryk.UI;

/// <summary>The percent left (or, with <see cref="Rest"/>, the percent used) as the star width of a column: the popup's bar.</summary>
public sealed class StarWidth : IValueConverter
{
    public bool Rest { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        new GridLength(value is int left ? Math.Clamp(Rest ? 100 - left : left, 0, 100) : 0, GridUnitType.Star);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
