using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Taskbar;
using ClaudePetryk.Usage;

namespace ClaudePetryk;

/// <summary>Console flags. Output is ASCII-only so every console code page and Windows PowerShell pipe shows it intact.</summary>
public static class ConsoleCommands
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Version { get; } =
        typeof(ConsoleCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    public static int Usage(TextWriter output)
    {
        Write(output, """
            Usage: ClaudePetryk [--demo | --print-usage [--force] | --diagnostics]
            Developer checks: --dev-host-test [seconds] [--topmost] | --dev-render <folder> | --dev-ui [folder] [menu-test]
              | --dev-mic [seconds] [--release-test] | --kws-file <wav-or-folder>... [--sensitivity 1-10] [--json] [--realtime]
              | --mic-file <16 kHz mono wav> (the widget with the file looping in place of the microphone)
            """);
        return 2;
    }

    /// <summary>
    /// Prints both sources, the credentials facts, the poll state and the exact widget, tooltip and panel strings. Makes at most
    /// one live request, and only when the persisted poll state allows it now; force = manual refresh rules (base interval and
    /// status line rule skipped, the 60 s floor and the server's Retry-After still apply). Never reads the token itself, never
    /// prints it. Exit code 0 = some usage data, 2 = none.
    /// </summary>
    public static int PrintUsage(TextWriter output, bool force = false)
    {
        using var usage = UsageService.Create(AppSettings.Load(AppPaths.SettingsFile)); // not started: no timers, no watchers
        return PrintUsage(output, usage, force, TimeZoneInfo.Local);
    }

    /// <summary><see cref="PrintUsage(TextWriter, bool)"/> with the service given (tests pass temp files and a fake handler).</summary>
    public static int PrintUsage(TextWriter output, UsageService usage, bool force, TimeZoneInfo tz)
    {
        var (a, b) = (usage.StatusLine, usage.OAuth);
        a.Reload();
        var now = DateTimeOffset.UtcNow;
        var text = new StringBuilder();
        void Line(string line = "") => text.AppendLine(line);
        string When(DateTimeOffset t) => $"{TimeZoneInfo.ConvertTime(t, tz).ToString("ddd d MMM HH:mm:ss", Inv)} "
            + $"({(t > now ? UsageFormatter.Countdown(t - now) : UsageFormatter.Ago(now - t))})";
        string Due(DateTimeOffset? t) => t is not { } v ? "after Claude Code writes new credentials" : v <= now ? "now" : When(v);
        void Windows(UsageSnapshot s)
        {
            var rows = new[] { ("5h", s.FiveHour), ("7d", s.SevenDay) }.Where(r => r.Item2 is not null)
                .Concat(s.Extra.Select(e => ($"{e.DisplayName} [{e.Key}]", (UsageWindow?)e.Window))).ToList();
            foreach (var (name, w) in rows)
                Line($"    {name}: used {w!.UsedPct.ToString("0.#", Inv)}%, resets {(w.ResetsAtUtc is { } r ? When(r) : "unknown")}");
            if (rows.Count == 0)
                Line("    no windows");
        }
        void PollState()
        {
            var s = b.State;
            var http = s.LastHttpStatus is { } h ? $" (HTTP {h}{(s.LastRetryAfter is { } ra ? $", Retry-After {ra}" : "")})" : "";
            Line($"  poll state: last status {s.LastStatus}{http}, last request {(s.Policy.LastRequestUtc is { } r ? When(r) : "never")}, "
                + $"failures in a row {s.Policy.ConsecutiveRateLimits + s.Policy.ConsecutiveErrors}");
            Line($"    next automatic poll {Due(s.NextPollAtUtc)}; earliest manual refresh {Due(s.ManualRefreshAtUtc)}");
        }

        Line($"ClaudePetryk {Version}: usage data (the OAuth token is never printed)");
        Line();
        Line($"Source A, status line cache: {a.FilePath}");
        Line($"  status {a.StatusAt(now)}" + (a.Snapshot is { } sa ? $", written {When(sa.FetchedAtUtc)}" : File.Exists(a.FilePath) ? "" : ", file missing"));
        if (a.Snapshot is { } snapshotA)
            Windows(snapshotA);

        var credentials = b.Credentials.ReadStatus();
        Line($"Claude Code credentials: {b.Credentials.FilePath}");
        Line(!credentials.Present ? "  no access token found"
            : $"  access token present (not shown), subscription {credentials.SubscriptionType ?? "unknown"}, "
              + (credentials.ExpiresAtUtc is not { } exp ? "expiry unknown"
                  : exp > now ? $"expires in {(int)(exp - now).TotalMinutes} min ({When(exp)})"
                  : $"EXPIRED {(int)(now - exp).TotalMinutes} min ago"));

        Line($"Source B, OAuth usage endpoint: {OAuthUsageSource.UsageUri}");
        Line($"  state file: {b.StateFile}");
        PollState();
        var result = (force ? b.RefreshNowAsync() : b.PollAsync()).GetAwaiter().GetResult();
        now = DateTimeOffset.UtcNow;
        if (result.Requested)
            Line($"  live request{(force ? " (--force)" : "")}: {result.Note}");
        else
        {
            var state = b.State;
            Line($"  no live request: {result.Note}; allowed {Due(force ? state.ManualRefreshAtUtc : state.NextPollAtUtc)}");
            if (!force)
                Line("    --force skips the base interval and the status line rule; the 60 s floor and Retry-After still apply");
        }
        PollState();
        if (b.Snapshot is { } snapshotB)
        {
            Line($"  {(result.Requested && result.Status == SourceStatus.Ok ? "received" : "cached")} snapshot, fetched {When(snapshotB.FetchedAtUtc)}:");
            Windows(snapshotB);
        }
        else
            Line("  no OAuth usage data yet");

        var view = usage.Compose();
        Line();
        Line($"Merged view: source {UsageFormatter.SourceName(view.Source)}, stale {view.IsStale}" + (view.IsStale ? $" ({view.StaleReason})" : ""));
        Line($"  widget, narrow: {UsageFormatter.Compact(view)}");
        foreach (var w in new[] { view.FiveHour, view.SevenDay }.OfType<WindowView>())
            Line($"  widget row: {w.Label} | {UsageFormatter.Percent(w)} left | {UsageFormatter.ResetShort(w, view.TimeZone)} | {w.Severity}");
        Line("  tooltip:");
        foreach (var line in UsageFormatter.Tooltip(view).Split('\n'))
            Line("    " + line);
        Line("  panel:");
        foreach (var line in UsageFormatter.Panel(view).Split('\n'))
            Line("    " + line);

        Write(output, text.ToString().TrimEnd());
        return view.HasData ? 0 : 2;
    }

    /// <summary>Version, paths and the taskbar search; microphone checks come with phase 4.</summary>
    public static int Diagnostics(TextWriter output)
    {
        Write(output, $"""
            ClaudePetryk {Version} diagnostics
            OS: {RuntimeInformation.OSDescription}, .NET {Environment.Version}
            Settings: {AppPaths.SettingsFile} ({(File.Exists(AppPaths.SettingsFile) ? "exists" : "missing, defaults in use")})
            Data folder: {AppPaths.LocalDir}
            Status line cache: {AppPaths.StatusLineCacheFile} ({(File.Exists(AppPaths.StatusLineCacheFile) ? "exists" : "missing")})
            {TaskbarDiagnostics.Describe()}
            Microphone checks: not implemented yet.
            """);
        return 0;
    }

    private static void Write(TextWriter output, string text)
    {
        output.WriteLine(text.Replace('≈', '~').Replace('·', '-'));
        output.Flush();
    }
}
