using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

/// <summary>
/// Hover text above the widget, normally <see cref="Usage.UsageFormatter.Tooltip"/>. A tiny topmost window
/// that never activates and lets the mouse through (layered + WS_EX_TRANSPARENT). UI thread only.
/// </summary>
public sealed class WidgetTooltip
{
    private readonly TextBlock _text = new() { Foreground = Brushes.White, FontSize = 12, LineHeight = 17 };
    private readonly Window _window;
    private Rectangle _anchor;

    public WidgetTooltip()
    {
        _window = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true, Focusable = false,
            SizeToContent = SizeToContent.WidthAndHeight, UseLayoutRounding = true, Title = "Claude usage",
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x24, 0x33)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x47, 0x5C)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(9, 5, 9, 7),
                Child = _text,
            },
        };
        _window.SourceInitialized += (_, _) => UiNative.AddExStyle(new WindowInteropHelper(_window).Handle,
            UiNative.WS_EX_NOACTIVATE | UiNative.WS_EX_TOOLWINDOW | UiNative.WS_EX_TRANSPARENT);
        _window.SizeChanged += (_, _) => Placement.MoveAbove(_window, _anchor);
    }

    internal nint Handle => new WindowInteropHelper(_window).Handle;

    public bool IsVisible => _window.IsVisible;

    /// <summary>Shows (or updates) <paramref name="text"/> above <paramref name="anchorPx"/> (physical px) without taking focus.</summary>
    public void ShowAt(Rectangle anchorPx, string text)
    {
        _anchor = anchorPx;
        _text.Text = text;
        new WindowInteropHelper(_window).EnsureHandle();
        _window.UpdateLayout();
        Placement.MoveAbove(_window, _anchor);
        if (!_window.IsVisible)
            _window.Show();
    }

    public void Hide() => _window.Hide();
}
