using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Repeats a storage call that has failed for the moment, and tells afterwards whether the storage is away or refuses this one call, such as one with a value that always
/// takes longer than the command timeout. Only the first is a reason to run the step again: the second would run it again for ever.
/// </summary>
internal static class StorageRetry
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1500)];

    /// <summary>Makes the call again, up to three times.</summary>
    /// <param name="call">The call that has just failed for the moment.</param>
    /// <param name="probe">A small read, which succeeds when the storage is there.</param>
    /// <param name="pause">Waits between two tries.</param>
    /// <returns><see langword="null"/> once the call has succeeded; the last failure when the storage is away.</returns>
    /// <remarks>Throws what the call throws when that is no passing failure, or when it is one and the probe succeeds.</remarks>
    public static async ValueTask<Exception?> RepeatAsync(Func<ValueTask> call, Func<Task> probe, Func<TimeSpan, Task> pause)
    {
        for (var tries = 0; ; tries++)
        {
            await pause(Pauses[tries]).ConfigureAwait(false);
            try
            {
                await call().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (StorageOutage.IsTransient(ex) && tries < Pauses.Length - 1)
            {
                // Once more.
            }
            catch (Exception ex) when (StorageOutage.IsTransient(ex))
            {
                try
                {
                    await probe().ConfigureAwait(false);
                }
                catch (Exception away) when (StorageOutage.IsTransient(away))
                {
                    return ex;
                }

                throw;
            }
        }
    }
}
