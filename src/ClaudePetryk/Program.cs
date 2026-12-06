using System.Runtime.InteropServices;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Taskbar;

namespace ClaudePetryk;

public enum AppMode { Normal, Demo, PrintUsage, Diagnostics, DevHostTest }

public static partial class Program
{
    public const string MutexName = @"Local\ClaudePetryk.SingleInstance";

    [STAThread]
    public static int Main(string[] args)
    {
        Log.Init(AppPaths.LogsDir);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
        if (args is ["--dev-ui", ..])
            return UI.DevUi.Run(args[1..]); // developer screenshots of the popups (see UI/DevUi.cs)

        if (args is ["--dev-render", var renderDir]) // developer tool: PNG sheets of every widget state
        {
            AttachParentConsole();
            return Rendering.DevRender.Run(renderDir, Console.Out);
        }

        var mode = ParseArgs(args);
        if (mode == AppMode.DevHostTest && DevHostTest.TryParseArgs(args, out var seconds, out var topmost))
        {
            AttachParentConsole();
            return DevHostTest.Run(seconds, topmost);
        }
        if (mode is null or AppMode.PrintUsage or AppMode.Diagnostics)
        {
            AttachParentConsole();
            return mode switch
            {
                AppMode.PrintUsage => ConsoleCommands.PrintUsage(Console.Out, force: args is [_, "--force"]),
                AppMode.Diagnostics => ConsoleCommands.Diagnostics(Console.Out),
                _ => ConsoleCommands.Usage(Console.Error),
            };
        }

        // Only the normal UI is single-instance; --demo may run next to it.
        Mutex? mutex = null;
        if (mode == AppMode.Normal)
        {
            mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            if (!createdNew)
            {
                Log.Info("Another instance is already running; exiting.");
                mutex.Dispose();
                return 0;
            }
        }
        try
        {
            var app = new App { Mode = mode.Value };
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    /// <summary>No arguments = normal UI; otherwise exactly one known flag (--print-usage may add --force), else null (usage error).</summary>
    public static AppMode? ParseArgs(string[] args) => args switch
    {
        [] => AppMode.Normal,
        ["--demo"] => AppMode.Demo,
        ["--print-usage"] or ["--print-usage", "--force"] => AppMode.PrintUsage,
        ["--diagnostics"] => AppMode.Diagnostics,
        ["--dev-host-test", ..] when DevHostTest.TryParseArgs(args, out _, out _) => AppMode.DevHostTest,
        _ => null,
    };

    // A WinExe starts without a console: write to a redirected stdout (file or pipe) as is, else borrow the parent's console.
    private static void AttachParentConsole()
    {
        const int StdOutputHandle = -11, AttachParentProcess = -1;
        const uint FileTypeDisk = 1, FileTypePipe = 3;
        if (GetFileType(GetStdHandle(StdOutputHandle)) is not (FileTypeDisk or FileTypePipe))
            AttachConsole(AttachParentProcess);
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int stdHandle);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(nint file);
}
