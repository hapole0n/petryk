namespace Petryk.Tests;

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
