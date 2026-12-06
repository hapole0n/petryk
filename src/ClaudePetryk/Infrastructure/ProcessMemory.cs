using System.Runtime.InteropServices;

namespace ClaudePetryk.Infrastructure;

/// <summary>The private working set of this process: Task Manager's "Memory" column and the RAM budget.</summary>
internal static partial class ProcessMemory
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters // PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint Cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    /// <summary>Private working set in MB, or 0 when Windows does not report it.</summary>
    public static double PrivateWorkingSetMb()
    {
        var c = new MemoryCounters { Cb = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(-1, ref c, c.Cb) ? c.PrivateWorkingSetSize / 1048576.0 : 0;
    }

    /// <summary>
    /// Removes as many pages as possible from the working set; pages still in use come back on their next touch. Called once
    /// the speech models are loaded: about 100 MB of load-time and never-used pages then stay out (measured 2026-12-06).
    /// </summary>
    public static void Trim() => SetProcessWorkingSetSize(-1, -1, -1);

    [LibraryImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint cb);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);
}
