using System.Text;
using System.Text.Json;

namespace Petryk.Tap.Tests;

public class TapTests
{
    private const string Limits = """{ "five_hour": {"used_percentage":58.0,"resets_at":1738425600}, "seven_day": null }""";
    private static readonly byte[] Input = Encoding.UTF8.GetBytes($$"""{"model":{"id":"x"},"rate_limits":{{Limits}},"cwd":"/ż"}""");

    [Fact]
    public void Saves_the_limits_byte_for_byte_and_stays_silent()
    {
        using var box = new TapSandbox();
        var run = box.RunTap(Input);

        Assert.Equal((0, "", ""), (run.ExitCode, Text(run.Stdout), Text(run.Stderr)));
        var saved = File.ReadAllText(box.CachePath);
        Assert.Contains(Limits, saved);
        using var json = JsonDocument.Parse(saved);
        Assert.Equal(1, json.RootElement.GetProperty("schema").GetInt32());
        Assert.InRange(json.RootElement.GetProperty("written_at").GetDateTime(), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        Assert.Equal([box.CachePath], Directory.GetFiles(box.DataDir)); // no temporary file is left
        Assert.DoesNotContain("cwd", saved); // nothing else of the input is kept
    }

    [Fact]
    public void A_byte_order_mark_is_no_reason_to_lose_the_numbers()
    {
        using var box = new TapSandbox();
        box.RunTap([0xEF, 0xBB, 0xBF, .. Input]);
        Assert.Contains(Limits, File.ReadAllText(box.CachePath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ broken")]
    [InlineData("[1, 2]")]
    [InlineData("""{"model":{"id":"x"}}""")]
    [InlineData("""{"rate_limits":null}""")]
    public void Without_limits_the_last_good_numbers_stay(string input)
    {
        using var box = new TapSandbox();
        box.WriteCache("old");
        var run = box.RunTap(Encoding.UTF8.GetBytes(input));
        Assert.Equal((0, "old"), (run.ExitCode, File.ReadAllText(box.CachePath)));
    }

    [Fact]
    public void A_wrapped_command_gets_the_input_and_keeps_its_output_and_exit_code()
    {
        using var box = new TapSandbox();
        box.WriteWrapConfig("cat; echo problem >&2; exit 3");
        var run = box.RunTap(Input);
        Assert.Equal(Input, run.Stdout);
        Assert.Equal((3, "problem"), (run.ExitCode, Text(run.Stderr).Trim()));
        Assert.Contains(Limits, File.ReadAllText(box.CachePath));
    }

    [Fact]
    public void A_wrap_file_without_a_command_is_an_error_but_the_limits_are_saved()
    {
        using var box = new TapSandbox();
        Directory.CreateDirectory(box.DataDir);
        File.WriteAllText(box.WrapConfigPath, "{}");
        var run = box.RunTap(Input);
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("wrap", Text(run.Stderr));
        Assert.Contains(Limits, File.ReadAllText(box.CachePath));
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
