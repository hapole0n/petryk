using System.ComponentModel;
using System.Diagnostics;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.UI;

/// <summary>Opens URLs, files and folders with their default handlers. Never throws; failures are logged.</summary>
public static class Shell
{
    public static bool Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.Warn($"Could not open {target}: {e.Message}");
            return false;
        }
    }

    /// <summary>Opens a folder in Explorer, creating it first.</summary>
    public static void OpenFolder(string path)
    {
        try { Directory.CreateDirectory(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn($"Could not create {path}: {e.Message}"); }
        Open(path);
    }

    /// <summary>Opens a text file in its default editor, or Notepad when .json has no handler.</summary>
    public static void OpenTextFile(string path)
    {
        if (!Open(path))
            Open("notepad.exe", path);
    }

    private static void Open(string exe, string argument)
    {
        try { Process.Start(new ProcessStartInfo(exe) { ArgumentList = { argument }, UseShellExecute = false })?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { Log.Warn($"Could not start {exe}: {e.Message}"); }
    }
}
