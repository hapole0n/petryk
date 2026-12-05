using System.Windows;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk;

/// <summary>WPF application for the UI modes (normal, --demo). Closing a window never ends it; only Shutdown() does.</summary>
public partial class App : Application
{
    public AppMode Mode { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log.Info($"ClaudePetryk {ConsoleCommands.Version} started ({Mode})");
        // Phase 2 creates the taskbar widget here; --demo will drive it with UsageSource.Demo data.
        // Until then there is nothing to show, so exit instead of idling invisibly.
        Shutdown(0);
    }
}
