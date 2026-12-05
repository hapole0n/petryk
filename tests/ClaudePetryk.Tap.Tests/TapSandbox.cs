using System.Diagnostics;
using System.Text.Json;

namespace ClaudePetryk.Tap.Tests;

public sealed record RunResult(byte[] Stdout, byte[] Stderr, int ExitCode);

/// <summary>
/// A scratch folder used as LOCALAPPDATA for the published tap, so tests never touch the real
/// %LOCALAPPDATA%\ClaudePetryk. It lives under artifacts\test-tmp in the repository (nothing is ever deleted
/// outside the project) and is deleted on dispose.
/// </summary>
public sealed class TapSandbox : IDisposable
{
    public const string GitBash = @"C:\Program Files\Git\bin\bash.exe";
    public const string WindowsPowerShell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";

    static readonly string RepoRoot = FindRepoRoot();
    public static readonly string TapExe = Path.Combine(RepoRoot, "artifacts", "tap", "claudepetryk-tap.exe");

    public string Root { get; } = Directory.CreateDirectory(Path.Combine(RepoRoot, "artifacts", "test-tmp", "tap-" + Guid.NewGuid().ToString("N"))).FullName;
    public string DataDir => Path.Combine(Root, "ClaudePetryk");
    public string CachePath => Path.Combine(DataDir, "statusline_rate_limits.json");
    public string WrapConfigPath => Path.Combine(DataDir, "statusline_tap.json");

    /// <summary>Environment overrides for every process started here; null removes the variable.</summary>
    public Dictionary<string, string?> Env { get; }

    public TapSandbox()
    {
        Assert.True(File.Exists(TapExe), $"Published tap not found: {TapExe}. Publish it first (see the test .csproj).");
        string srcDir = Path.Combine(RepoRoot, "src", "ClaudePetryk.Tap");
        DateTime newestSource = Directory.GetFiles(srcDir, "*.cs").Append(Path.Combine(srcDir, "ClaudePetryk.Tap.csproj"))
            .Max(File.GetLastWriteTimeUtc);
        Assert.True(File.GetLastWriteTimeUtc(TapExe) >= newestSource, $"Published tap is older than its sources; publish it again: {TapExe}");
        Env = new() { ["LOCALAPPDATA"] = Root, ["CLAUDEPETRYK_TAP_OUT"] = null };
    }

    public void WriteWrapConfig(string command, string shell = GitBash)
    {
        Directory.CreateDirectory(DataDir);
        using var file = File.Create(WrapConfigPath);
        using var w = new Utf8JsonWriter(file);
        w.WriteStartObject();
        w.WriteString("wrap", command);
        w.WriteString("shell", shell);
        w.WriteEndObject();
    }

    public RunResult RunTap(byte[] stdin) => Run(TapExe, [], stdin);

    public RunResult Run(string exe, IEnumerable<string> args, byte[] stdin)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        foreach (var (key, value) in Env)
        {
            if (value is null)
                psi.Environment.Remove(key);
            else
                psi.Environment[key] = value;
        }

        using var p = Process.Start(psi)!;
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        Task copyOut = p.StandardOutput.BaseStream.CopyToAsync(stdout);
        Task copyErr = p.StandardError.BaseStream.CopyToAsync(stderr);
        try
        {
            p.StandardInput.BaseStream.Write(stdin);
            p.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process exited without reading all of its input.
        }
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"{exe} did not exit within 60 s");
        }
        Assert.True(Task.WaitAll([copyOut, copyErr], 60_000), "stdout/stderr did not reach EOF");
        return new RunResult(stdout.ToArray(), stderr.ToArray(), p.ExitCode);
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "ClaudePetryk.Tap", "ClaudePetryk.Tap.csproj")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Repository root (with src/ClaudePetryk.Tap) not found above " + AppContext.BaseDirectory);
    }
}
