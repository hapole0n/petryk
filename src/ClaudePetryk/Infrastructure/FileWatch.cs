using System.ComponentModel;

namespace ClaudePetryk.Infrastructure;

/// <summary>Watches one file through its directory, so an atomic replace (temp file renamed over it) is seen too.</summary>
public static class FileWatch
{
    /// <summary>
    /// Calls <paramref name="changed"/> on a thread-pool thread for any create, write, rename, delete, and on a lost-events
    /// error. One write can raise several calls: debounce in the callback. Null when the folder is missing or cannot be watched.
    /// </summary>
    public static FileSystemWatcher? Start(string path, Action changed)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is null || !Directory.Exists(dir))
            return null;
        try
        {
            var watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            watcher.Changed += (_, _) => changed();
            watcher.Created += (_, _) => changed();
            watcher.Deleted += (_, _) => changed();
            watcher.Renamed += (_, _) => changed();
            watcher.Error += (_, _) => changed(); // buffer overflow: events were lost, so re-check anyway
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or Win32Exception)
        {
            Log.Warn($"Cannot watch {path}: {e.Message}");
            return null;
        }
    }
}
