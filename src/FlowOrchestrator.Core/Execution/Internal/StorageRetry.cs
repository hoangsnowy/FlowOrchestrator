using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Repeats a storage call that has failed for the moment, and tells afterwards whether the storage is away or refuses this one call, such as one with a value that always
/// takes longer than the command timeout. Only the first is a reason to run the step again: the second would run it again for ever.
/// </summary>
internal static class StorageRetry
{
    /// <summary>The key of a step output that never exists: reading it says whether the storage is there, however large the outputs are.</summary>
    public const string ProbeKey = "__probe";

    /// <summary>How long to wait before each new try, two seconds in all.</summary>
    public static readonly TimeSpan[] Pauses = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1500)];

    /// <summary>Makes the call again, up to three times, and a last time when the storage turns out to be there after that.</summary>
    /// <param name="call">The call that has just failed for the moment.</param>
    /// <param name="probe">A small read from the same storage, which succeeds when that is there.</param>
    /// <param name="pause">Waits between two tries.</param>
    /// <returns><see langword="null"/> once the call has succeeded; the last failure when the storage is away.</returns>
    /// <remarks>Throws what the call throws when that is no passing failure, or when it fails the last time as well.</remarks>
    public static async ValueTask<Exception?> RepeatAsync(Func<ValueTask> call, Func<ValueTask<object?>> probe, Func<TimeSpan, Task> pause)
    {
        Exception? last = null;
        foreach (var length in Pauses)
        {
            await pause(length).ConfigureAwait(false);
            try
            {
                await call().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (StorageOutage.IsTransient(ex))
            {
                last = ex;
            }
        }

        try
        {
            _ = await probe().ConfigureAwait(false);
        }
        catch (Exception ex) when (StorageOutage.IsTransient(ex))
        {
            return last;
        }

        await call().ConfigureAwait(false);
        return null;
    }
}
