using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Configuration;

/// <summary>
/// Which flows finish their runs on the steps they started with, and what happens to a step this deployment cannot run. Turned on with
/// <see cref="FlowOrchestratorBuilder.UseManifestPinning"/>.
/// </summary>
/// <remarks>
/// <para>
/// Without pinning, a run that is in flight when a new version of its flow is deployed goes on with the new steps. A run of a pinned
/// flow keeps the steps, inputs, <c>RunAfter</c> and <c>When</c> clauses it started with. Only those are pinned: the handlers are whatever
/// the running process has.
/// </para>
/// <para>
/// <b>Turn it on in two deploys.</b> First <c>UseManifestPinning()</c> on every host, pinning nothing. When no host runs an older version any more,
/// deploy the version that calls <see cref="Pin{TFlow}"/>. A host that does not honour pins runs the steps of a pinned run from its own manifest.
/// </para>
/// </remarks>
public sealed class ManifestPinningOptions
{
    /// <summary>The shortest time between two tries of a parked step.</summary>
    internal static readonly TimeSpan ParkMinDelay = TimeSpan.FromSeconds(5);

    private readonly HashSet<Type> _pinned = [];
    private readonly HashSet<Type> _followLatest = [];
    private bool _pinAll;

    /// <summary>Whether this host honours pins. Set by <see cref="FlowOrchestratorBuilder.UseManifestPinning"/>.</summary>
    public bool Enabled { get; internal set; }

    /// <summary>
    /// Whether the host refuses to start when a flow it pins has a step type without a handler. Default <see langword="true"/>: every run of that flow
    /// would be parked. Turn it off on a host that starts runs and leaves their steps to other hosts; a missing handler is then a warning.
    /// </summary>
    public bool RequireStepHandlers { get; set; } = true;

    /// <summary>The longest time between two tries of a parked step; in between it is a quarter of the time since it was parked. Default 5 minutes.</summary>
    public TimeSpan ParkMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a step has to be parked before it is reported: an error in the log, an event, and the run listed as blocked. The dashboard page of
    /// the run itself shows a parked step at once. Default 15 minutes, because a short park on a host that has not been updated yet is a normal part of a rolling deploy.
    /// </summary>
    public TimeSpan ParkReportAfter { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long a step may be parked before its run is ended as timed out. Default <see langword="null"/>: until the run's own timeout, if it has one.
    /// </summary>
    public TimeSpan? ParkTimeout { get; set; }

    /// <summary>Pins the runs that <typeparamref name="TFlow"/> starts from now on.</summary>
    /// <typeparam name="TFlow">A flow registered with <c>AddFlow&lt;TFlow&gt;()</c>.</typeparam>
    /// <returns>These options.</returns>
    public ManifestPinningOptions Pin<TFlow>() where TFlow : class, IFlowDefinition
    {
        _pinned.Add(typeof(TFlow));
        _followLatest.Remove(typeof(TFlow));
        return this;
    }

    /// <summary>Pins the runs of every flow, except those named with <see cref="FollowLatest{TFlow}"/>.</summary>
    /// <returns>These options.</returns>
    public ManifestPinningOptions PinAll()
    {
        _pinAll = true;
        return this;
    }

    /// <summary>Leaves <typeparamref name="TFlow"/> out of <see cref="PinAll"/>. Runs that are pinned already stay pinned.</summary>
    /// <typeparam name="TFlow">A flow registered with <c>AddFlow&lt;TFlow&gt;()</c>.</typeparam>
    /// <returns>These options.</returns>
    public ManifestPinningOptions FollowLatest<TFlow>() where TFlow : class, IFlowDefinition
    {
        _followLatest.Add(typeof(TFlow));
        _pinned.Remove(typeof(TFlow));
        return this;
    }

    /// <summary>Whether new runs of <paramref name="flow"/> are pinned.</summary>
    /// <param name="flow">A registered flow.</param>
    internal bool IsPinned(IFlowDefinition flow)
        => Enabled && (_pinned.Contains(flow.GetType()) || (_pinAll && !_followLatest.Contains(flow.GetType())));

    /// <summary>The flows named here that are not among <paramref name="flows"/>.</summary>
    /// <param name="flows">The registered flows.</param>
    internal IEnumerable<Type> NotRegistered(IEnumerable<IFlowDefinition> flows)
        => _pinned.Concat(_followLatest).Except(flows.Select(flow => flow.GetType()));

    /// <summary>Throws when a value makes no sense.</summary>
    /// <exception cref="InvalidOperationException">A time span is out of range.</exception>
    internal void Validate()
    {
        if (ParkMaxDelay < ParkMinDelay)
        {
            throw new InvalidOperationException($"{nameof(ManifestPinningOptions)}.{nameof(ParkMaxDelay)} is {ParkMaxDelay}; it must be at least {ParkMinDelay}.");
        }

        if (ParkReportAfter < TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{nameof(ManifestPinningOptions)}.{nameof(ParkReportAfter)} is {ParkReportAfter}; it must not be negative.");
        }

        if (ParkTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{nameof(ManifestPinningOptions)}.{nameof(ParkTimeout)} is {ParkTimeout}; it must be positive, or null for none.");
        }
    }
}
