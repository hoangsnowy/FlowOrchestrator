using System.Text.Json.Serialization;

namespace FlowOrchestrator.Core.Storage;

/// <summary>Why a step of a pinned run cannot run in this deployment.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RunBlockedReason>))]
public enum RunBlockedReason : byte
{
    /// <summary>No handler is registered for the type the step has in the run's version.</summary>
    MissingHandler = 1,

    /// <summary>The run's manifest version is not in the store.</summary>
    VersionMissing = 2,

    /// <summary>The stored manifest version does not match its hash.</summary>
    IntegrityMismatch = 3
}

/// <summary>
/// A step to put aside until this deployment can run it, with the message that was to start it. See
/// <see cref="IFlowManifestPinStore.ParkStepAsync"/>.
/// </summary>
public sealed record StepPark
{
    /// <summary>The run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Its flow.</summary>
    public required Guid FlowId { get; init; }

    /// <summary>Runtime key of the step, e.g. <c>"loop.3.child"</c>.</summary>
    public required string StepKey { get; init; }

    /// <summary>The handler type in the message.</summary>
    public required string StepType { get; init; }

    /// <summary>The inputs in the message as JSON, or <see langword="null"/> to have them built from the run's manifest again.</summary>
    public string? InputsJson { get; init; }

    /// <summary>The principal in the message.</summary>
    public string? PrincipalId { get; init; }

    /// <summary>
    /// The park the message came from, or <see langword="null"/> for one that the runtime delivered. When that park is over, the message is late, and the
    /// step is not parked again: somebody else is driving it.
    /// </summary>
    public Guid? ParkId { get; init; }

    /// <summary>Why the step cannot run.</summary>
    public required RunBlockedReason Reason { get; init; }

    /// <summary>What is missing, e.g. the handler type; at most 512 characters.</summary>
    public string? Detail { get; init; }

    /// <summary>When to try again for the first time.</summary>
    public required TimeSpan FirstDelay { get; init; }
}

/// <summary>What <see cref="IFlowManifestPinStore.ParkStepAsync"/> found; the first that holds, in this order.</summary>
public enum ParkStepResult
{
    /// <summary>The run has ended, or does not exist.</summary>
    RunEnded,

    /// <summary>The step has a terminal status.</summary>
    StepFinished,

    /// <summary>A worker holds the step's claim, and its lease, if it has one, has not expired.</summary>
    StepRunning,

    /// <summary>The park that the message came from (<see cref="StepPark.ParkId"/>) is over. The step is not parked again.</summary>
    ParkEnded,

    /// <summary>The run was cancelled or is out of time. The step is not parked: it is to be ended.</summary>
    RunTerminating,

    /// <summary>The step is parked already.</summary>
    AlreadyParked,

    /// <summary>The step is parked now.</summary>
    Parked
}

/// <summary>When parked steps are tried again and reported.</summary>
public sealed record ParkSchedule
{
    /// <summary>The shortest time between two tries. In between it is a quarter of the time since the step was parked.</summary>
    public required TimeSpan MinDelay { get; init; }

    /// <summary>The longest time between two tries.</summary>
    public required TimeSpan MaxDelay { get; init; }

    /// <summary>How long a step has to be parked before it is reported.</summary>
    public required TimeSpan ReportAfter { get; init; }
}

/// <summary>A parked step whose message is to be sent again.</summary>
public sealed record DuePark
{
    /// <summary>The park. The message carries it, so that it is known when the park is over.</summary>
    public required Guid ParkId { get; init; }

    /// <summary>The run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Its flow.</summary>
    public required Guid FlowId { get; init; }

    /// <summary>Runtime key of the step.</summary>
    public required string StepKey { get; init; }

    /// <summary>The handler type in the message.</summary>
    public required string StepType { get; init; }

    /// <summary>The inputs in the message as JSON, or <see langword="null"/>. See <see cref="StepPark.InputsJson"/>.</summary>
    public string? InputsJson { get; init; }

    /// <summary>The principal in the message.</summary>
    public string? PrincipalId { get; init; }

    /// <summary>Why the step could not run.</summary>
    public required RunBlockedReason Reason { get; init; }

    /// <summary>What was missing.</summary>
    public string? Detail { get; init; }

    /// <summary>The time since the step was parked, by the store's clock.</summary>
    public required TimeSpan ParkedFor { get; init; }

    /// <summary>Whether the caller is to report the step. <see langword="true"/> once for each park.</summary>
    public bool ReportNow { get; init; }
}

/// <summary>A step that a run is waiting for although nothing is wrong with the run itself.</summary>
public sealed record BlockedStep
{
    /// <summary>The run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Its flow.</summary>
    public required Guid FlowId { get; init; }

    /// <summary>Runtime key of the step.</summary>
    public required string StepKey { get; init; }

    /// <summary>Why the step cannot run.</summary>
    public required RunBlockedReason Reason { get; init; }

    /// <summary>What is missing.</summary>
    public string? Detail { get; init; }

    /// <summary>Since when.</summary>
    public required DateTimeOffset FirstParkedAt { get; init; }

    /// <summary>Whether it has been parked long enough to be reported.</summary>
    public required bool IsReported { get; init; }
}

/// <summary>Parked steps, the oldest first.</summary>
public sealed record BlockedRunPage
{
    /// <summary>How many there are.</summary>
    public required int TotalCount { get; init; }

    /// <summary>The first ones.</summary>
    public required IReadOnlyList<BlockedStep> Items { get; init; }
}

/// <summary>What <see cref="IFlowManifestPinStore.TryClaimParkedStepAsync"/> did.</summary>
public readonly record struct ParkedStepClaim
{
    /// <summary>Whether the caller holds the step now.</summary>
    public bool Claimed { get; init; }

    /// <summary>The lease under which it does, or <see langword="null"/> when it was claimed without one.</summary>
    public StepLease? Lease { get; init; }
}
