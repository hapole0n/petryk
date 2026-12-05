// claudepetryk-tap: the statusLine command Claude Code runs.
// 1. Reads the statusline JSON from stdin.
// 2. If %LOCALAPPDATA%\ClaudePetryk\statusline_tap.json names an original command, runs it through the
//    shell saved at install time (if that shell is gone: the one Claude Code would pick now), with the same
//    stdin bytes, and exits with its exit code. The command inherits our stdout and stderr handles, so its
//    output reaches Claude Code byte for byte.
// 3. Fail-open: copies "rate_limits" into statusline_rate_limits.json with an atomic replace. Errors
//    there are swallowed and never change the output or the exit code.
// Never touches the network and writes no other files.
using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

const int MaxInput = 4 << 20;

Stream stdin = Console.OpenStandardInput();
var input = new MemoryStream();
var chunk = new byte[64 * 1024];
for (int n; input.Length <= MaxInput && (n = stdin.Read(chunk)) > 0;)
    input.Write(chunk, 0, n);
bool overCap = input.Length > MaxInput; // still passed to the wrapped command, just not parsed

string localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } env
    ? env
    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
string dataDir = Path.Combine(localAppData, "ClaudePetryk");

int exitCode = 0;
Process? child = null;
try
{
    // Started before the cache work so the shell boots while we parse.
    child = StartWrapped(Path.Combine(dataDir, "statusline_tap.json"));
}
catch (Exception e)
{
    Console.Error.WriteLine($"claudepetryk-tap: cannot run the wrapped statusline command: {e.Message}");
    exitCode = 1;
}

if (!overCap)
    TryCache(input.GetBuffer().AsMemory(0, (int)input.Length), dataDir);

if (child is not null)
{
    try
    {
        using Stream childIn = child.StandardInput.BaseStream;
        childIn.Write(input.GetBuffer(), 0, (int)input.Length);
        if (overCap)
            stdin.CopyTo(childIn);
    }
    catch (IOException)
    {
        // The command exited without reading all of its input; that is its business.
    }
    child.WaitForExit();
    exitCode = child.ExitCode;
}
return exitCode;

// Returns null when no wrap config exists; throws when it exists but no command can be run from it.
static Process? StartWrapped(string configPath)
{
    if (!File.Exists(configPath))
        return null;
    using var config = JsonDocument.Parse(File.ReadAllText(configPath));
    string? Get(string name) =>
        config.RootElement.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    string command = Get("wrap") ?? throw new InvalidDataException("\"wrap\" is missing");
    try
    {
        return Start(Get("shell") ?? throw new InvalidDataException("\"shell\" is missing"), command);
    }
    catch (Exception)
    {
        // Fail-open: Git was moved, removed or reinstalled since the install. Claude Code would pick another shell too.
        return Start(FindShell(), command);
    }
}

// Claude Code's choice on Windows: Git Bash (CLAUDE_CODE_GIT_BASH_PATH, or bin\bash.exe near a git.exe on PATH, or
// the default install), otherwise Windows PowerShell. Same order as Find-StatuslineShell in scripts\statusline-common.ps1.
static string FindShell()
{
    if (Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH") is { Length: > 0 } configured && File.Exists(configured))
        return configured;
    var candidates = new List<string>();
    foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        if (!File.Exists(Path.Combine(dir, "git.exe")))
            continue;
        string? up = dir.TrimEnd('\\', '/');
        for (int i = 0; i < 3 && (up = Path.GetDirectoryName(up)) is not null; i++) // git.exe sits in cmd, bin or mingw64\bin
            candidates.Add(Path.Combine(up, "bin", "bash.exe"));
    }
    candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"));
    return candidates.FirstOrDefault(File.Exists) ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
}

static Process Start(string shell, string command)
{
    // Same argv Claude Code uses: Git Bash gets -c, PowerShell gets -NoProfile -Command.
    var psi = new ProcessStartInfo(shell) { RedirectStandardInput = true };
    string name = Path.GetFileNameWithoutExtension(shell);
    if (name.Equals("powershell", StringComparison.OrdinalIgnoreCase) || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
    {
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
    }
    else
    {
        psi.ArgumentList.Add("-c");
    }
    psi.ArgumentList.Add(command);
    return Process.Start(psi)!;
}

static void TryCache(ReadOnlyMemory<byte> json, string dataDir)
{
    try
    {
        if (json.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            json = json[3..]; // Windows tools (e.g. .NET Framework's Process) may prepend a UTF-8 BOM
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("rate_limits", out JsonElement rateLimits)
            || rateLimits.ValueKind != JsonValueKind.Object)
            return; // keep the last good snapshot

        var snapshot = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(snapshot))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", 1);
            w.WriteString("writer", "tap");
            w.WriteString("written_at", DateTime.UtcNow);
            w.WritePropertyName("rate_limits");
            w.WriteRawValue(JsonMarshal.GetRawUtf8Value(rateLimits), skipInputValidation: true); // verbatim input bytes
            w.WriteEndObject();
        }

        string? overridePath = Environment.GetEnvironmentVariable("CLAUDEPETRYK_TAP_OUT");
        string path = Path.GetFullPath(string.IsNullOrEmpty(overridePath)
            ? Path.Combine(dataDir, "statusline_rate_limits.json")
            : overridePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = $"{path}.{Environment.ProcessId}.tmp"; // unique among concurrently running taps
        try
        {
            File.WriteAllBytes(tmp, snapshot.WrittenSpan);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    break;
                }
                catch (Exception e) when (attempt < 3 && e is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(10); // a reader may hold the file open for a moment
                }
            }
        }
        finally
        {
            File.Delete(tmp); // no-op after a successful move
        }
    }
    catch
    {
        // Fail-open: the cache is best effort.
    }
}
