using System.Text;
using System.Text.RegularExpressions;

namespace ClaudePetryk.Infrastructure;

/// <summary>App-wide log facade. Does nothing until <see cref="Init"/> is called; every message is scrubbed of secrets.</summary>
public static partial class Log
{
    private static FileLog? s_log;

    public static void Init(string directory) => s_log = new FileLog(directory);

    public static void Info(string message) => s_log?.Write("INFO", message);
    public static void Warn(string message) => s_log?.Write("WARN", message);
    public static void Error(string message, Exception? ex = null) => s_log?.Write("ERROR", ex is null ? message : $"{message}: {ex}");

    /// <summary>Throttle for hot paths: true for the 1st to 3rd and then every 100th call with the same <paramref name="counter"/>.</summary>
    public static bool Sample(ref int counter) => ++counter <= 3 || counter % 100 == 0;

    /// <summary>Redacts anything that looks like an OAuth/API token.</summary>
    public static string Scrub(string text) =>
        TokenField().Replace(AnthropicKey().Replace(Bearer().Replace(text, "$1***"), "sk-ant-***"), "$1***");

    [GeneratedRegex(@"(?i)(bearer\s+)[A-Za-z0-9._~+/\-]+=*")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]+")]
    private static partial Regex AnthropicKey();

    // JSON fields such as "accessToken": "..." or "refresh_token": "..."
    [GeneratedRegex(@"(?i)(""(?:access|refresh|id)_?token""\s*:\s*"")[^""]*")]
    private static partial Regex TokenField();
}

/// <summary>Thread-safe size-rotated log: ClaudePetryk.log plus numbered older files (default 4 x 2 MB).</summary>
public sealed class FileLog
{
    private readonly Lock _gate = new();
    private readonly string _dir;
    private readonly long _maxBytes;
    private readonly int _maxFiles;

    public FileLog(string directory, long maxBytes = 2 * 1024 * 1024, int maxFiles = 4)
    {
        _dir = directory;
        _maxBytes = maxBytes;
        _maxFiles = Math.Max(1, maxFiles);
        FilePath = Path.Combine(directory, "ClaudePetryk.log");
    }

    public string FilePath { get; }

    public void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {Log.Scrub(message)}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_dir);
                var current = new FileInfo(FilePath);
                if (current.Exists && current.Length + Encoding.UTF8.GetByteCount(line) > _maxBytes)
                    Rotate();
                File.AppendAllText(FilePath, line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the app down.
            }
        }
    }

    private void Rotate()
    {
        // ClaudePetryk.log -> .1.log -> ... -> .(maxFiles-1).log; the oldest is overwritten.
        for (var i = _maxFiles - 1; i >= 1; i--)
        {
            var source = i == 1 ? FilePath : Numbered(i - 1);
            if (File.Exists(source))
                File.Move(source, Numbered(i), overwrite: true);
        }
        if (_maxFiles == 1)
            File.Delete(FilePath);
    }

    private string Numbered(int i) => Path.Combine(_dir, $"ClaudePetryk.{i}.log");
}
