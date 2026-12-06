using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Tests;

public class ProcessMemoryTests
{
    [Fact]
    public void Trim_empties_the_private_working_set()
    {
        var before = ProcessMemory.PrivateWorkingSetMb();
        ProcessMemory.Trim();
        var after = ProcessMemory.PrivateWorkingSetMb();

        Assert.InRange(before, 10, 100_000); // the test host holds tens of MB: the counters struct reads the right field
        Assert.True(after < before / 2, $"{before:0} MB before, {after:0} MB after");
    }
}
