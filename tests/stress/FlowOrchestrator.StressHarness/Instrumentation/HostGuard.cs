using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Keeps the machine from idling into sleep / Modern Standby while the harness runs, and detects
/// host stalls (suspend, VM pause, debugger break) so a number measured across one is flagged as
/// invalid instead of being reported as a latency. A laptop that drops into Modern Standby mid-run
/// turns every in-flight SQL command into a timeout — that is an environment failure, not a finding.
/// </summary>
internal static partial class HostGuard
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    private static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(5);
    private static long _stalls;
    private static long _longestStallMs;

    /// <summary>Stalls longer than 5 s seen so far.</summary>
    public static long Stalls => Interlocked.Read(ref _stalls);

    /// <summary>Longest stall seen so far, in ms.</summary>
    public static long LongestStallMs => Interlocked.Read(ref _longestStallMs);

    /// <summary>Starts the keep-awake request (Windows) and the stall detector, both on one background thread.</summary>
    public static void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "harness-host-guard" };
        thread.Start();
    }

    private static void Run()
    {
        if (OperatingSystem.IsWindows())
        {
            // ES_CONTINUOUS keeps the request in force for the lifetime of this thread.
            _ = SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        }

        // Environment.TickCount64 keeps counting across suspend; a 1 s sleep that took > 5 s of it is a stall.
        var last = Environment.TickCount64;
        while (true)
        {
            Thread.Sleep(1000);
            var now = Environment.TickCount64;
            var gap = now - last - 1000;
            if (gap > StallThreshold.TotalMilliseconds)
            {
                Interlocked.Increment(ref _stalls);
                long seen;
                do
                {
                    seen = Interlocked.Read(ref _longestStallMs);
                }
                while (gap > seen && Interlocked.CompareExchange(ref _longestStallMs, gap, seen) != seen);
                Console.Error.WriteLine($"[host stall] {gap / 1000.0:0.0} s — numbers spanning this are invalid");
            }

            last = now;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
