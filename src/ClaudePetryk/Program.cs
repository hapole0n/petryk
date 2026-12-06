using System.Runtime.InteropServices;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Taskbar;

namespace ClaudePetryk;

public enum AppMode { Normal, Demo, PrintUsage, Diagnostics, DevHostTest }

public static partial class Program
{
    public const string MutexName = @"Local\ClaudePetryk.SingleInstance";

    /// <summary>Appended by the menu's Restart: the new instance waits for the old one to release the mutex instead of exiting.</summary>
    public const string RestartedFlag = "--restarted";

    /// <summary>Before <see cref="RestartedFlag"/>: the watchdog restarted a hung child surface; use the top-level window.</summary>
    public const string TopLevelFlag = "--top-level";

    /// <summary>Developer check: normal mode with a looping 16 kHz mono WAV file in place of the microphone.</summary>
    public const string MicFileFlag = "--mic-file";

    [STAThread]
    public static int Main(string[] args)
    {
        Log.Init(AppPaths.LogsDir);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

        // Developer tools: popup screenshots (UI/DevUi.cs) and PNG sheets of every widget state (Rendering/DevRender.cs).
        if (args is ["--dev-ui", ..])
            return UI.DevUi.Run(args[1..]);
        if (args is ["--dev-render", var renderDir])
        {
            AttachParentConsole();
            return Rendering.DevRender.Run(renderDir, Console.Out);
        }
        if (args is ["--dev-mic", ..])
        {
            AttachParentConsole();
            return Audio.DevMic.Run(args[1..], Console.Out);
        }
        if (args is ["--kws-file", ..])
        {
            AttachParentConsole();
            return Speech.DevKwsFile.Run(args[1..], Console.Out);
        }

        var restarted = args is [.., RestartedFlag];
        if (restarted)
            args = args[..^1];
        var topLevel = restarted && args is [.., TopLevelFlag];
        if (topLevel)
            args = args[..^1];
        string? micFile = null;
        if (args is [MicFileFlag, var wav])
            (micFile, args) = (Path.GetFullPath(wav), []);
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

        // Normal and --demo share one mutex: two widgets would cover each other on the taskbar.
        using var mutex = new Mutex(initiallyOwned: false, MutexName);
        if (!TryAcquire(mutex, restarted ? TimeSpan.FromSeconds(30) : TimeSpan.Zero))
        {
            Log.Info("Another instance is already running; exiting.");
            return 0;
        }
        try
        {
            var app = new App { Mode = mode.Value, ForceTopLevel = topLevel, MicFile = micFile };
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static bool TryAcquire(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true; // the previous instance died holding it; it is ours now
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
