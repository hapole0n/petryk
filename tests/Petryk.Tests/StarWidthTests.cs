using System.Globalization;
using System.Windows;
using Petryk.UI;

namespace Petryk.Tests;

public class StarWidthTests
{
    [Theory]
    [InlineData(42, 42, 58)]
    [InlineData(0, 0, 100)]
    [InlineData(130, 100, 0)] // out of range: the bar is full, nothing throws
    public void The_bar_and_the_rest_share_the_width(int left, double fill, double rest)
    {
        Assert.Equal(new GridLength(fill, GridUnitType.Star), Width(left, new StarWidth()));
        Assert.Equal(new GridLength(rest, GridUnitType.Star), Width(left, new StarWidth { Rest = true }));
    }

    private static object Width(int left, StarWidth converter) => converter.Convert(left, typeof(GridLength), "", CultureInfo.InvariantCulture);
}
