using System.Diagnostics;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>Process-wide CPU time, allocated bytes and GC counts between two points.</summary>
/// <remarks>
/// Process-wide on purpose: allocations made by the runtime adapter, Kestrel or a thread-pool
/// continuation belong to the cost of a step just as much as the engine's own. The harness's
/// instruments allocate too (a box per step, a dictionary entry per ledger key) — small next to the
/// engine, and the same for every commit, so before/after comparisons stay valid.
/// </remarks>
internal sealed class ProcessSampler
{
    private readonly long _allocated;
    private readonly TimeSpan _cpu;
    private readonly int _gen0;
    private readonly int _gen1;
    private readonly int _gen2;
    private readonly long _start;

    private ProcessSampler()
    {
        _allocated = GC.GetTotalAllocatedBytes(precise: true);
        _cpu = Process.GetCurrentProcess().TotalProcessorTime;
        _gen0 = GC.CollectionCount(0);
        _gen1 = GC.CollectionCount(1);
        _gen2 = GC.CollectionCount(2);
        _start = Stopwatch.GetTimestamp();
    }

    /// <summary>Starts sampling.</summary>
    /// <returns>The baseline.</returns>
    public static ProcessSampler Start() => new();

    /// <summary>Delta since <see cref="Start"/>.</summary>
    /// <returns>The delta.</returns>
    public ProcessDelta Stop() => new(
        Stopwatch.GetElapsedTime(_start).TotalSeconds,
        (Process.GetCurrentProcess().TotalProcessorTime - _cpu).TotalSeconds,
        GC.GetTotalAllocatedBytes(precise: true) - _allocated,
        GC.CollectionCount(0) - _gen0,
        GC.CollectionCount(1) - _gen1,
        GC.CollectionCount(2) - _gen2);
}

/// <summary>Resource use over an interval.</summary>
/// <param name="WallSeconds">Elapsed wall time.</param>
/// <param name="CpuSeconds">Process CPU time (all threads).</param>
/// <param name="AllocatedBytes">Bytes allocated by the process.</param>
/// <param name="Gen0">Gen-0 collections.</param>
/// <param name="Gen1">Gen-1 collections.</param>
/// <param name="Gen2">Gen-2 collections.</param>
internal sealed record ProcessDelta(double WallSeconds, double CpuSeconds, long AllocatedBytes, int Gen0, int Gen1, int Gen2);

/// <summary>Counts exceptions nobody observed: <see cref="TaskScheduler.UnobservedTaskException"/> and <see cref="AppDomain.UnhandledException"/>.</summary>
internal static class UnobservedFaults
{
    private static long _unobservedTasks;
    private static long _unhandled;

    /// <summary>Unobserved task exceptions so far.</summary>
    public static long UnobservedTasks => Interlocked.Read(ref _unobservedTasks);

    /// <summary>AppDomain unhandled exceptions so far (non-zero only if the process survived one).</summary>
    public static long Unhandled => Interlocked.Read(ref _unhandled);

    /// <summary>Hooks both events once for the process.</summary>
    public static void Install()
    {
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Interlocked.Increment(ref _unobservedTasks);
            Console.Error.WriteLine($"[unobserved task exception] {e.Exception.GetBaseException().GetType().Name}: {e.Exception.GetBaseException().Message}");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Interlocked.Increment(ref _unhandled);
            Console.Error.WriteLine($"[unhandled exception] {e.ExceptionObject}");
        };
    }

    /// <summary>Forces finalisation so pending unobserved-task exceptions are raised before they are read.</summary>
    public static void Flush()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
