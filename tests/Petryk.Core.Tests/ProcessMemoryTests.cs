using Petryk.Infrastructure;

namespace Petryk.Tests;

public class ProcessMemoryTests
{
    [Fact]
    public void The_private_memory_of_this_process_is_plausible()
    {
        if (OperatingSystem.IsMacOS())
            Assert.Equal(0, ProcessMemory.PrivateWorkingSetMb()); // not reported there
        else
            Assert.InRange(ProcessMemory.PrivateWorkingSetMb(), 10, 100_000); // the test host holds tens of MB: the right field is read
    }

    [WindowsFact]
    public void Trim_empties_the_private_working_set()
    {
        var before = ProcessMemory.PrivateWorkingSetMb();
        ProcessMemory.Trim();
        var after = ProcessMemory.PrivateWorkingSetMb();

        Assert.True(after < before / 2, $"{before:0} MB before, {after:0} MB after");
    }
}
