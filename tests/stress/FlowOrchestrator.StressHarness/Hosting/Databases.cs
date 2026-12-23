using System.Globalization;
using FlowOrchestrator.StressHarness.Cli;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace FlowOrchestrator.StressHarness.Hosting;

/// <summary>
/// Creates a fresh, empty database per measurement on the server <c>--connection-string</c>
/// points at, so no measurement inherits rows (or plan-cache / statistics state) from an earlier one.
/// The library's own migrator then creates the schema when the host starts, exactly as in production.
/// </summary>
internal static class Databases
{
    private static int _sequence;

    /// <summary>Creates a new database and returns a connection string for it.</summary>
    /// <param name="options">Command line (backend + server connection string).</param>
    /// <param name="label">Short label embedded in the database name (scenario / level).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The connection string, or <see langword="null"/> for the InMemory backend.</returns>
    public static async Task<string?> CreateFreshAsync(HarnessOptions options, string label, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory)
        {
            return null;
        }

        var safeLabel = new string(label.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        var name = string.Create(CultureInfo.InvariantCulture,
            $"fostress_{safeLabel}_{DateTime.UtcNow:MMddHHmmss}_{Interlocked.Increment(ref _sequence)}");

        if (options.Backend == Backend.SqlServer)
        {
            var server = new SqlConnectionStringBuilder(options.ConnectionString) { InitialCatalog = "master" };
            await using (var conn = new SqlConnection(server.ConnectionString))
            {
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                // Name is generated above from [a-z0-9_] only. ALLOW_SNAPSHOT_ISOLATION / RCSI are left
                // at the server defaults: the harness measures the library on a stock database.
                cmd.CommandText = $"CREATE DATABASE [{name}]";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return new SqlConnectionStringBuilder(options.ConnectionString) { InitialCatalog = name }.ConnectionString;
        }

        var pgServer = new NpgsqlConnectionStringBuilder(options.ConnectionString) { Database = "postgres", Pooling = false };
        await using (var pg = new NpgsqlConnection(pgServer.ConnectionString))
        {
            await pg.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{name}\"";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new NpgsqlConnectionStringBuilder(options.ConnectionString) { Database = name }.ConnectionString;
    }
}
