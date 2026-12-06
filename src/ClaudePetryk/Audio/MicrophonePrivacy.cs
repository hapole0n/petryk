using Microsoft.Win32;

namespace ClaudePetryk.Audio;

/// <summary>Read-only look at the Windows microphone privacy store. This app never changes it.</summary>
internal static class MicrophonePrivacy
{
    internal const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string Where = "Windows Settings > Privacy & security > Microphone";

    /// <summary>Why Windows refused the microphone (E_ACCESSDENIED), for the tooltip and the popup.</summary>
    public static string DeniedDetail() =>
        Value(Registry.LocalMachine, ConsentStore) == "Deny" ? $"microphone access is off for this device ({Where})"
        : Value(Registry.CurrentUser, ConsentStore) == "Deny" ? $"microphone access is off for apps ({Where})"
        : Value(Registry.CurrentUser, ConsentStore + @"\NonPackaged") == "Deny" ? $"\"Let desktop apps access your microphone\" is off ({Where})"
        : $"Windows denied access to the microphone ({Where}, or a policy)";

    /// <summary>
    /// LastUsedTimeStart / LastUsedTimeStop (FILETIME UTC; 0 = missing) that older Windows builds keep for a desktop exe.
    /// Build 26100 here writes none (no entry for this exe while it captures), so --dev-mic only prints them.
    /// </summary>
    public static (long Start, long Stop) LastUsed(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{ConsentStore}\NonPackaged\{exePath.Replace('\\', '#')}");
            return (key?.GetValue("LastUsedTimeStart") as long? ?? 0, key?.GetValue("LastUsedTimeStop") as long? ?? 0);
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    private static string? Value(RegistryKey hive, string path)
    {
        try
        {
            using var key = hive.OpenSubKey(path);
            return key?.GetValue("Value") as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
