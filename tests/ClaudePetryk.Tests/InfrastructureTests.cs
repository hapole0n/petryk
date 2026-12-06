using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Tests;

public class ProgramArgsTests
{
    [Theory]
    [InlineData("", AppMode.Normal)]
    [InlineData("--demo", AppMode.Demo)]
    [InlineData("--print-usage", AppMode.PrintUsage)]
    [InlineData("--print-usage --force", AppMode.PrintUsage)]
    [InlineData("--diagnostics", AppMode.Diagnostics)]
    public void Known_flags(string args, AppMode expected) => Assert.Equal(expected, Program.ParseArgs(Split(args)));

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--demo --print-usage")]
    [InlineData("--DEMO")]
    [InlineData("demo")]
    [InlineData("--force")]
    [InlineData("--force --print-usage")]
    [InlineData("--demo --force")]
    public void Unknown_or_combined_flags_are_rejected(string args) => Assert.Null(Program.ParseArgs(Split(args)));

    private static string[] Split(string args) => args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

public class LogTests
{
    [Theory]
    [InlineData("Authorization: Bearer sk-ant-oat01-AbCdEf_123-xyz", "AbCdEf")]
    [InlineData("authorization: bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl", "eyJhbGci")]
    [InlineData("token sk-ant-ort01-Secret_Value-99 leaked", "Secret_Value")]
    [InlineData("{\"accessToken\": \"opaqueSecret123\", \"expiresAt\": 1}", "opaqueSecret123")]
    [InlineData("{\"refresh_token\":\"abc.def/ghi+jkl==\"}", "abc.def")]
    public void Scrub_redacts_tokens(string input, string secret)
    {
        var scrubbed = Log.Scrub(input);
        Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("***", scrubbed);
    }

    [Fact]
    public void Scrub_leaves_ordinary_text_alone()
    {
        const string text = "GET https://api.anthropic.com/api/oauth/usage -> 429, Retry-After 120; device {0.0.1.00000000}.{d4ec74d7}";
        Assert.Equal(text, Log.Scrub(text));
    }

    [Fact]
    public void Written_lines_are_scrubbed()
    {
        using var dir = new TempDir();
        var log = new FileLog(dir.Path);
        log.Write("INFO", "request with Bearer sk-ant-oat01-TopSecret");
        var text = File.ReadAllText(log.FilePath);
        Assert.DoesNotContain("TopSecret", text);
        Assert.Contains("INFO request with Bearer ***", text);
    }

    [Fact]
    public void Rotation_keeps_at_most_max_files_and_bytes()
    {
        using var dir = new TempDir();
        var log = new FileLog(dir.Path, maxBytes: 1000, maxFiles: 4);
        for (var i = 0; i < 300; i++)
            log.Write("INFO", $"line {i:D4} padding padding");

        var files = Directory.GetFiles(dir.Path);
        Assert.Equal(4, files.Length);
        Assert.All(files, f => Assert.InRange(new FileInfo(f).Length, 1, 1000));
        Assert.Contains("line 0299", File.ReadAllText(log.FilePath));
        Assert.Contains("ClaudePetryk.3.log", files.Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public void Concurrent_writes_lose_no_lines()
    {
        using var dir = new TempDir();
        var log = new FileLog(dir.Path);
        Parallel.For(0, 8, t =>
        {
            for (var i = 0; i < 200; i++)
                log.Write("INFO", $"thread {t} line {i}");
        });
        var lines = File.ReadAllLines(log.FilePath);
        Assert.Equal(1600, lines.Length);
        Assert.All(lines, l => Assert.Matches(@" INFO thread \d line \d+$", l));
    }
}

public class AppSettingsTests
{
    [Fact]
    public void Missing_file_gives_defaults()
    {
        using var dir = new TempDir();
        var s = AppSettings.Load(dir.File("settings.json"));
        Assert.Null(s.MicrophoneDeviceId);
        Assert.Equal(5, s.KwsSensitivity);
        Assert.Equal("vosk-model-small-uk-v3-nano-beam10", s.VoskModel);
        Assert.Equal(3, s.FingerHoldSeconds);
        Assert.Equal(60, s.FingerMaxSeconds);
        Assert.Equal(1, s.FingerCooldownSeconds);
        Assert.False(s.DebugSaveLastTrigger);
        Assert.Equal(150, s.UsagePollSeconds);
        Assert.Equal(180, s.StatuslineFreshSeconds);
        Assert.Equal(15, s.StaleAfterMinutes);
        Assert.True(s.ShowLeftWord);
    }

    [Fact]
    public void Partial_file_with_unknown_keys_comments_and_trailing_commas()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """
            {
              // user edit
              "kwsSensitivity": 0.7,
              "microphoneDeviceId": "{0.0.1.00000000}.{abc}",
              "futureKey": { "nested": [1, 2] },
            }
            """);
        var s = AppSettings.Load(path);
        Assert.Equal(7, s.KwsSensitivity); // phase 2 fraction 0.7 -> round(1 + 9 x 0.7)
        Assert.Equal("{0.0.1.00000000}.{abc}", s.MicrophoneDeviceId);
        Assert.Equal(150, s.UsagePollSeconds);
        Assert.True(s.ShowLeftWord);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"kwsSensitivity\": \"high\"}")]
    [InlineData("[1,2,3]")]
    public void Corrupt_file_gives_defaults_and_is_backed_up(string content)
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, content);
        var s = AppSettings.Load(path);
        Assert.Equal(5, s.KwsSensitivity);
        Assert.Equal(content, File.ReadAllText(path + ".corrupt"));
    }

    [Theory]
    [InlineData("0", 1)]      // phase 2 fractions 0..1: round(1 + 9 v)
    [InlineData("0.05", 1)]
    [InlineData("0.5", 6)]
    [InlineData("0.95", 10)]
    [InlineData("1", 1)]      // a whole number is the 1..10 scale, so a saved 1 stays 1
    [InlineData("5", 5)]
    [InlineData("6.4", 6)]
    [InlineData("10", 10)]
    [InlineData("12", 10)]    // clamped
    [InlineData("-3", 1)]
    [InlineData("\"4\"", 4)] // numeric strings, like the other numbers (web defaults)
    public void Sensitivity_reads_the_old_fraction_and_clamps(string value, int expected)
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, $$"""{ "kwsSensitivity": {{value}} }""");
        Assert.Equal(expected, AppSettings.Load(path).KwsSensitivity);
        Assert.False(File.Exists(path + ".corrupt"));
        Assert.Equal((1, 10), (new AppSettings { KwsSensitivity = 0 }.KwsSensitivity, new AppSettings { KwsSensitivity = 11 }.KwsSensitivity));
    }

    [Fact]
    public void Json_null_gives_defaults()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, "null");
        Assert.Equal(150, AppSettings.Load(path).UsagePollSeconds);
    }

    [Fact]
    public void Save_round_trips_atomically_with_camel_case_keys()
    {
        using var dir = new TempDir();
        var path = dir.File(Path.Combine("sub", "settings.json"));
        new AppSettings { KwsSensitivity = 2 }.Save(path);
        new AppSettings { KwsSensitivity = 9, ShowLeftWord = false, MicrophoneDeviceId = "mic", VoskModel = "vosk-model-small-ru-0.22" }.Save(path);

        var loaded = AppSettings.Load(path);
        Assert.Equal(9, loaded.KwsSensitivity);
        Assert.Equal("vosk-model-small-ru-0.22", loaded.VoskModel);
        Assert.False(loaded.ShowLeftWord);
        Assert.Equal("mic", loaded.MicrophoneDeviceId);
        var json = File.ReadAllText(path);
        Assert.Contains("\"kwsSensitivity\": 9", json);
        Assert.Contains("\"usagePollSeconds\": 150", json);
        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(Path.GetDirectoryName(path)!).Select(f => Path.GetFileName(f)));
    }
}
