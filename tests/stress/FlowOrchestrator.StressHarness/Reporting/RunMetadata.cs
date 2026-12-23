using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using FlowOrchestrator.StressHarness.Cli;

namespace FlowOrchestrator.StressHarness.Reporting;

/// <summary>
/// Where and how a report was produced. A number without this is not reproducible, and a number
/// that is not reproducible is not a finding.
/// </summary>
internal sealed record RunMetadata
{
    /// <summary>UTC time the harness started.</summary>
    public required DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>Commit the harness was built from, with <c>-dirty</c> when the tree had local changes.</summary>
    public required string GitSha { get; init; }

    /// <summary>Branch name, when resolvable.</summary>
    public required string GitBranch { get; init; }

    /// <summary>Storage backend.</summary>
    public required string Backend { get; init; }

    /// <summary>Step-dispatch runtime.</summary>
    public required string Runtime { get; init; }

    /// <summary>Replica count.</summary>
    public required int Replicas { get; init; }

    /// <summary>OS description.</summary>
    public required string Os { get; init; }

    /// <summary>CPU model string.</summary>
    public required string Cpu { get; init; }

    /// <summary>Logical processors visible to the process.</summary>
    public required int LogicalCores { get; init; }

    /// <summary>Memory available to the GC, in GiB.</summary>
    public required double MemoryGiB { get; init; }

    /// <summary>.NET runtime description.</summary>
    public required string DotnetRuntime { get; init; }

    /// <summary>Server GC on/off.</summary>
    public required bool ServerGc { get; init; }

    /// <summary>Build configuration of the harness binary.</summary>
    public required string Configuration { get; init; }

    /// <summary>Command line, verbatim.</summary>
    public required string CommandLine { get; init; }

    /// <summary>Collects the metadata for this process.</summary>
    /// <param name="options">Parsed command line.</param>
    /// <returns>The metadata.</returns>
    public static RunMetadata Collect(HarnessOptions options) => new()
    {
        StartedAtUtc = DateTimeOffset.UtcNow,
        GitSha = Git("rev-parse HEAD") is { Length: > 0 } sha
            ? sha + (string.IsNullOrWhiteSpace(Git("status --porcelain --untracked-files=no")) ? string.Empty : "-dirty")
            : "unknown",
        GitBranch = Git("rev-parse --abbrev-ref HEAD") is { Length: > 0 } b ? b : "unknown",
        Backend = options.Backend.ToString().ToLowerInvariant(),
        Runtime = options.Runtime.ToString().ToLowerInvariant(),
        Replicas = options.Replicas,
        Os = RuntimeInformation.OSDescription,
        Cpu = CpuModel(),
        LogicalCores = Environment.ProcessorCount,
        MemoryGiB = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024d * 1024 * 1024), 1),
        DotnetRuntime = RuntimeInformation.FrameworkDescription,
        ServerGc = GCSettings.IsServerGC,
#if DEBUG
        Configuration = "Debug (numbers are NOT representative — use -c Release)",
#else
        Configuration = "Release",
#endif
        CommandLine = string.Join(' ', options.RawArgs),
    };

    private static string CpuModel()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if (key?.GetValue("ProcessorNameString") is string name)
                {
                    return name.Trim();
                }
            }
            else if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("model name", StringComparison.Ordinal))
                    {
                        return line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Best effort — the report says "unknown" rather than failing the run.
        }

        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static string Git(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = Environment.CurrentDirectory,
            });
            if (process is null)
            {
                return string.Empty;
            }

            var output = process.StandardOutput.ReadToEnd();
            return process.WaitForExit(5000) && process.ExitCode == 0 ? output.Trim() : string.Empty;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }
}
