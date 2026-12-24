using Microsoft.Data.SqlClient;

namespace FlowOrchestrator.SqlServer;

/// <summary>Runs a statement again when SQL Server ended it as a deadlock victim.</summary>
/// <remarks>
/// For the transactions that lock the run before its steps. Replicas of 2.0 lock a step before its run when an operator retries it, so
/// the two can deadlock during a rolling deploy. The newer side volunteers as the victim (<see cref="PriorityLow"/>) and starts over: a
/// victim is rolled back as a whole, and every one of these statements decides anew.
/// </remarks>
internal static class SqlDeadlockRetry
{
    /// <summary>First statement of a batch that would rather be the victim than end the other side.</summary>
    public const string PriorityLow = "SET DEADLOCK_PRIORITY LOW;\n";

    private const int DeadlockVictim = 1205;
    private const int Attempts = 6;

    /// <summary>Runs <paramref name="statement"/>, up to six times while it ends as a deadlock victim.</summary>
    /// <typeparam name="T">The statement's result.</typeparam>
    /// <param name="statement">Opens a connection and runs one transaction.</param>
    /// <returns>The result of the attempt that went through.</returns>
    public static async Task<T> RunAsync<T>(Func<Task<T>> statement)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await statement().ConfigureAwait(false);
            }
            catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < Attempts)
            {
                // The other side has the locks now and is about to finish.
                await Task.Delay(TimeSpan.FromMilliseconds(5 * attempt)).ConfigureAwait(false);
            }
        }
    }
}
