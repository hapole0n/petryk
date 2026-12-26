using System.Diagnostics;
using System.Text.Json;

namespace Petryk.Tap.Tests;

public sealed record RunResult(byte[] Stdout, byte[] Stderr, int ExitCode);

/// <summary>
/// A scratch folder used as LOCALAPPDATA for the tap, so the tests never touch the real data folder. It lies next to the
/// test assembly and is deleted on dispose. The tap runs as its own process, the way the status line runs it.
/// </summary>
public sealed class TapSandbox : IDisposable
{
    public static readonly string Bash = OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash";
    private static readonly string Tap = Path.Combine(AppContext.BaseDirectory, "petryk-tap.dll");

    public string Root { get; } = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-tmp", "tap-" + Guid.NewGuid().ToString("N"))).FullName;
    public string DataDir => Path.Combine(Root, "Petryk");
    public string CachePath => Path.Combine(DataDir, "statusline_rate_limits.json");
    public string WrapConfigPath => Path.Combine(DataDir, "statusline_tap.json");

    /// <summary>Environment overrides for every process started here; null removes the variable.</summary>
    public Dictionary<string, string?> Env { get; }

    public TapSandbox() => Env = new() { ["LOCALAPPDATA"] = Root, ["PETRYK_TAP_OUT"] = null };

    public void WriteCache(string text)
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(CachePath, text);
    }

    public void WriteWrapConfig(string command, string? shell = null)
    {
        Directory.CreateDirectory(DataDir);
        using var file = File.Create(WrapConfigPath);
        using var w = new Utf8JsonWriter(file);
        w.WriteStartObject();
        w.WriteString("wrap", command);
        w.WriteString("shell", shell ?? Bash);
        w.WriteEndObject();
    }

    public RunResult RunTap(byte[] stdin) => Run("dotnet", [Tap], stdin);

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
}
