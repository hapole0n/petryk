namespace Petryk.Infrastructure;

/// <summary>Well-known file locations. Settings roam (%APPDATA%); cache, logs, state and models stay local.</summary>
public static class AppPaths
{
    public static string SettingsDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Petryk");

    public static string SettingsFile { get; } = Path.Combine(SettingsDir, "settings.json");

    /// <summary>%LOCALAPPDATA%\Petryk</summary>
    public static string LocalDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Petryk");

    public static string CacheDir { get; } = Path.Combine(LocalDir, "cache");
    public static string LogsDir { get; } = Path.Combine(LocalDir, "logs");
    public static string StateDir { get; } = Path.Combine(LocalDir, "state");
    /// <summary>Speech models; the environment variable PETRYK_MODELS names another folder (tests, petryk-listen).</summary>
    public static string ModelsDir { get; } =
        Environment.GetEnvironmentVariable("PETRYK_MODELS") is { Length: > 0 } dir ? Path.GetFullPath(dir) : Path.Combine(LocalDir, "models");

    /// <summary>Written by the status line tap (source A); this app only reads it.</summary>
    public static string StatusLineCacheFile { get; } = Path.Combine(LocalDir, "statusline_rate_limits.json");

    /// <summary>Source B poll state (backoff, Retry-After, last status), shared by restarts and --print-usage.</summary>
    public static string UsagePollStateFile { get; } = Path.Combine(StateDir, "usage_poll_state.json");

    /// <summary>Last good source B snapshot (usage values only).</summary>
    public static string OAuthUsageCacheFile { get; } = Path.Combine(CacheDir, "oauth_usage_last.json");

    /// <summary>Claude Code's OAuth credentials. Read-only for this app.</summary>
    public static string CredentialsFile { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
}
