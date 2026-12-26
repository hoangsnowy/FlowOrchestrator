using System.Data.Common;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>What a database driver throws when the server cannot be reached for a moment; a queue client's exception looks much the same to the engine.</summary>
/// <param name="call">The call that failed.</param>
internal sealed class SimulatedOutage(string call) : DbException($"{call} failed: the server cannot be reached.")
{
    /// <inheritdoc/>
    public override bool IsTransient => true;
}
