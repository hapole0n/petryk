#pragma warning disable WPF0001 // ThemeMode (Fluent) is still marked experimental; it gives the native Windows 11 controls.
using System.Windows;
using System.Windows.Controls;

namespace ClaudePetryk.UI;

/// <summary>Placeholder for the microphone test and calibration window, which arrives in phase 4.</summary>
public sealed class MicTestWindow : Window
{
    public MicTestWindow()
    {
        ThemeMode = ThemeMode.System;
        Title = "ClaudePetryk microphone test";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        FontSize = 14;
        var close = new Button
        {
            Content = "Close", IsDefault = true, IsCancel = true, MinWidth = 80,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0),
        };
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24, 20, 24, 20),
            Children =
            {
                new TextBlock { Text = "Microphone test", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = "The microphone test arrives in phase 4: live signal level, voice activity, keyword candidates with "
                        + "their confidence, and the sensitivity setting.",
                },
                close,
            },
        };
    }
}
