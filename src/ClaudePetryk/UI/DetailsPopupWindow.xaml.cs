using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ClaudePetryk.UI;

/// <summary>The details flyout itself; <see cref="DetailsPopup"/> drives it.</summary>
internal partial class DetailsPopupWindow : Window
{
    public DetailsPopupWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            UiNative.AddExStyle(hwnd, UiNative.WS_EX_TOOLWINDOW); // never in Alt+Tab
            UiNative.StyleFlyout(hwnd, UiNative.DWMWCP_ROUND);
            if (UiNative.TrySetBackdrop(hwnd, UiNative.DWMSBT_TRANSIENTWINDOW))
            {
                // Acrylic shows through: clear WPF's own background and tint the material with the hare's navy.
                HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
                Background = new SolidColorBrush(Color.FromArgb(0x99, 0x10, 0x1A, 0x2C));
            }
        };
    }
}
