using System.Runtime.InteropServices;
using Petryk.Infrastructure;
using Petryk.Taskbar;
using Petryk.Usage;

namespace Petryk;

/// <summary>Console flags. Output is ASCII-only so every console code page and Windows PowerShell pipe shows it intact.</summary>
public static class ConsoleCommands
{
    public static int Usage(TextWriter output)
    {
        UsageReport.Write(output, """
            Usage: Petryk [--demo | --print-usage [--force] | --diagnostics]
            Developer checks: --dev-host-test [seconds] [--topmost] | --dev-render <folder> | --dev-ui [folder] [menu-test]
              | --dev-mic [seconds] [--release-test] | --mic-file <16 kHz mono wav> (the widget with the file looping in place of the microphone)
            """);
        return 2;
    }

    /// <summary>Version, paths and the taskbar search.</summary>
    public static int Diagnostics(TextWriter output)
    {
        UsageReport.Write(output, $"""
            Petryk {AppInfo.Version} diagnostics
            OS: {RuntimeInformation.OSDescription}, .NET {Environment.Version}
            Settings: {AppPaths.SettingsFile} ({(File.Exists(AppPaths.SettingsFile) ? "exists" : "missing, defaults in use")})
            Data folder: {AppPaths.LocalDir}
            Status line cache: {AppPaths.StatusLineCacheFile} ({(File.Exists(AppPaths.StatusLineCacheFile) ? "exists" : "missing")})
            {TaskbarDiagnostics.Describe()}
            """);
        return 0;
    }
}
