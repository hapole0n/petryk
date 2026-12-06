using Microsoft.Win32;

namespace ClaudePetryk.Taskbar;

/// <summary>Taskbar colour mode. Re-read on <see cref="TaskbarHost.ThemeChanged"/> (WM_SETTINGCHANGE "ImmersiveColorSet").</summary>
public static class ThemeReader
{
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>HKCU ...\Themes\Personalize\SystemUsesLightTheme = 1; anything else (missing, unreadable) means dark.</summary>
    public static bool IsTaskbarLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Personalize);
            return key?.GetValue("SystemUsesLightTheme") is int value && value == 1;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
