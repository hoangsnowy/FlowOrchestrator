using System.Data.Common;
using Dapper;
using FlowOrchestrator.StressHarness.Cli;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace FlowOrchestrator.StressHarness.Replicas;

/// <summary>
/// The execution ledger for multi-process scenarios, in the shared database (SQL Server or
/// PostgreSQL): every harness handler writes a <c>start</c> row before doing its work and an
/// <c>end</c> row after. A replica killed mid-handler leaves a <c>start</c> without an <c>end</c>,
/// which is how the coordinator tells "re-executed after a crash" (expected) from "executed twice"
/// (a bug), and how it finds steps that were claimed by a dead replica and never ran again.
/// Built-in steps (WaitForSignal) are recorded as <c>invoke</c> rows by the worker's engine decorator.
/// </summary>
/// <param name="backend">Database flavour.</param>
/// <param name="connectionString">The scenario's database.</param>
/// <param name="replica">Replica number of this process (0 for the coordinator).</param>
internal sealed class DurableLedger(Backend backend, string connectionString, int replica)
{
    private static readonly int Pid = Environment.ProcessId;

    /// <summary>Creates the ledger table (idempotent).</summary>
    /// <param name="backend">Database flavour.</param>
    /// <param name="connectionString">The scenario's database.</param>
    /// <returns>A task.</returns>
    public static async Task EnsureCreatedAsync(Backend backend, string connectionString)
    {
        await using var conn = Open(backend, connectionString);
        await conn.ExecuteAsync(backend == Backend.PostgreSql
            ? """
              CREATE TABLE IF NOT EXISTS stress_ledger (
                  id       BIGSERIAL PRIMARY KEY,
                  run_id   UUID         NOT NULL,
                  step_key VARCHAR(400) NOT NULL,
                  replica  INT          NOT NULL,
                  pid      INT          NOT NULL,
                  phase    VARCHAR(8)   NOT NULL,
                  outcome  VARCHAR(16)  NULL,
                  job_id   VARCHAR(128) NULL,
                  at       TIMESTAMP    NOT NULL DEFAULT (now() AT TIME ZONE 'utc'));
              CREATE INDEX IF NOT EXISTS ix_stress_ledger_run ON stress_ledger (run_id, step_key);
              """
            : """
              IF OBJECT_ID(N'StressLedger') IS NULL
              BEGIN
                  CREATE TABLE StressLedger (
                      Id      BIGINT IDENTITY PRIMARY KEY,
                      RunId   UNIQUEIDENTIFIER NOT NULL,
                      StepKey NVARCHAR(400)    NOT NULL,
                      Replica INT              NOT NULL,
                      Pid     INT              NOT NULL,
                      Phase   VARCHAR(8)       NOT NULL,
                      Outcome VARCHAR(16)      NULL,
                      JobId   NVARCHAR(128)    NULL,
                      At      DATETIME2(7)     NOT NULL DEFAULT SYSUTCDATETIME());
                  CREATE INDEX IX_StressLedger_Run ON StressLedger (RunId, StepKey);
              END
              """).ConfigureAwait(false);
    }

    /// <summary>Records a handler start.</summary>
    /// <param name="runId">Run.</param>
    /// <param name="stepKey">Runtime step key.</param>
    /// <param name="jobId">Runtime job / message id, when the runtime provides one.</param>
    /// <returns>How many starts (including this one) the ledger now holds for the key.</returns>
    public Task<int> StartAsync(Guid runId, string stepKey, string? jobId) => WriteAsync(runId, stepKey, "start", null, jobId);

    /// <summary>Records a built-in step invocation (no end row follows).</summary>
    /// <param name="runId">Run.</param>
    /// <param name="stepKey">Runtime step key.</param>
    /// <param name="jobId">Runtime job id.</param>
    /// <returns>Invocations recorded for the key so far.</returns>
    public Task<int> InvokeAsync(Guid runId, string stepKey, string? jobId) => WriteAsync(runId, stepKey, "invoke", null, jobId);

    /// <summary>Records a handler end.</summary>
    /// <param name="runId">Run.</param>
    /// <param name="stepKey">Runtime step key.</param>
    /// <param name="outcome">What the handler returned (Succeeded / Pending / Failed).</param>
    /// <returns>A task.</returns>
    public Task EndAsync(Guid runId, string stepKey, string outcome) => WriteAsync(runId, stepKey, "end", outcome, null);

    /// <summary>Reads every row, in insertion order.</summary>
    /// <param name="backend">Database flavour.</param>
    /// <param name="connectionString">The scenario's database.</param>
    /// <returns>The rows.</returns>
    public static async Task<List<LedgerRow>> ReadAllAsync(Backend backend, string connectionString)
    {
        await using var conn = Open(backend, connectionString);
        var sql = backend == Backend.PostgreSql
            ? "SELECT id AS Id, run_id AS RunId, step_key AS StepKey, replica AS Replica, pid AS Pid, phase AS Phase, outcome AS Outcome, job_id AS JobId, at AS At FROM stress_ledger ORDER BY id"
            : "SELECT Id, RunId, StepKey, Replica, Pid, Phase, Outcome, JobId, At FROM StressLedger ORDER BY Id";
        var rows = await conn.QueryAsync<LedgerRow>(sql, commandTimeout: 300).ConfigureAwait(false);
        return rows.AsList();
    }

    /// <summary>Database server's current UTC time (kill timestamps use the same clock as ledger rows).</summary>
    /// <param name="backend">Database flavour.</param>
    /// <param name="connectionString">The scenario's database.</param>
    /// <returns>UTC now on the server.</returns>
    public static async Task<DateTime> ServerUtcNowAsync(Backend backend, string connectionString)
    {
        await using var conn = Open(backend, connectionString);
        return await conn.ExecuteScalarAsync<DateTime>(backend == Backend.PostgreSql ? "SELECT now() AT TIME ZONE 'utc'" : "SELECT SYSUTCDATETIME()").ConfigureAwait(false);
    }

    private async Task<int> WriteAsync(Guid runId, string stepKey, string phase, string? outcome, string? jobId)
    {
        await using var conn = Open(backend, connectionString);
        var p = new { runId, stepKey, replica, pid = Pid, phase, outcome, jobId };
        return backend == Backend.PostgreSql
            ? await conn.ExecuteScalarAsync<int>("""
                INSERT INTO stress_ledger (run_id, step_key, replica, pid, phase, outcome, job_id) VALUES (@runId, @stepKey, @replica, @pid, @phase, @outcome, @jobId);
                SELECT COUNT(*)::int FROM stress_ledger WHERE run_id = @runId AND step_key = @stepKey AND phase = @phase;
                """, p).ConfigureAwait(false)
            : await conn.ExecuteScalarAsync<int>("""
                INSERT INTO StressLedger (RunId, StepKey, Replica, Pid, Phase, Outcome, JobId) VALUES (@runId, @stepKey, @replica, @pid, @phase, @outcome, @jobId);
                SELECT COUNT(*) FROM StressLedger WHERE RunId = @runId AND StepKey = @stepKey AND Phase = @phase;
                """, p).ConfigureAwait(false);
    }

    private static DbConnection Open(Backend backend, string connectionString)
        => backend == Backend.PostgreSql ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
}

/// <summary>One ledger row.</summary>
internal sealed class LedgerRow
{
    /// <summary>Insertion order.</summary>
    public long Id { get; set; }

    /// <summary>Run.</summary>
    public Guid RunId { get; set; }

    /// <summary>Runtime step key.</summary>
    public string StepKey { get; set; } = string.Empty;

    /// <summary>Replica that ran the handler.</summary>
    public int Replica { get; set; }

    /// <summary>OS process id of that replica incarnation.</summary>
    public int Pid { get; set; }

    /// <summary><c>start</c>, <c>end</c> or <c>invoke</c>.</summary>
    public string Phase { get; set; } = string.Empty;

    /// <summary>End rows: handler outcome.</summary>
    public string? Outcome { get; set; }

    /// <summary>Start rows: runtime job id.</summary>
    public string? JobId { get; set; }

    /// <summary>Server UTC time of the write.</summary>
    public DateTime At { get; set; }
}
